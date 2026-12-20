using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Net.Sockets;
using System.Threading.Channels;
using System.Windows;
using Ajp.Remote.Capture.Windows;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Input.Windows;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Client;

public partial class MainWindow : IConsentPrompt
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);
    private readonly ProcessCertificatePinAuthorizer _pins = new();
    private readonly object _sync = new();
    private CancellationTokenSource? _listenerCancellation;
    private Task? _listenerTask;
    private LanClientSession? _incomingSession;
    private CertificateFingerprint? _incomingPeer;
    private IncomingSessionWindow? _incomingWindow;
    private ClipboardSync? _incomingClipboard;
    private bool _incomingBusy;
    private bool _incomingIsInternet;
    private string? _incomingRemoteId;
    private SendInputSink? _incomingSink;
    // Set by the assisted user during the session; only ever removes control.
    private volatile bool _incomingControlPaused;
    // Stopwatch timestamp of the last command received from the person in control.
    private long _incomingLastInput;

    private bool IsListening => _listenerTask is not null;

    private async void OnAllowAccessChanged(object sender, RoutedEventArgs e)
    {
        // Checked/Unchecked instead of Click: assistive technologies toggle without clicking.
        var allow = AllowAccessCheckBox.IsChecked == true;
        if (allow == IsListening)
        {
            return;
        }

        if (!allow)
        {
            AllowAccessCheckBox.IsEnabled = false;
            await StopListeningAsync();
            AllowAccessCheckBox.IsEnabled = true;
            return;
        }

        LanTlsListener listener;
        try
        {
            listener = new LanTlsListener(
                new LanListenerOptions(LanLocalAddresses.GetBindableAddresses(), _profile.Port, MaximumConcurrentConnections: 2),
                _identity,
                _pins);
        }
        catch (InvalidOperationException)
        {
            AllowAccessCheckBox.IsChecked = false;
            SetStatus("Não há rede local disponível para receber acesso.", isError: true);
            return;
        }

        RenderRemoteId(ComputerNameText.Text);
        ListenerText.Text = "Ligado. Somente os PCs que você autorizou podem pedir acesso.";
        _listenerCancellation = new CancellationTokenSource();
        _listenerTask = RunListenerAsync(listener, _listenerCancellation.Token);
    }

    private async Task RunListenerAsync(LanTlsListener listener, CancellationToken cancellationToken)
    {
        await Task.Yield();
        string? failure = null;
        try
        {
            await listener.RunAsync(HandleIncomingAsync, cancellationToken);
        }
        catch (SocketException exception)
        {
            failure = exception.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? "A porta já está em uso. Escolha outra nas configurações."
                : "O Windows não permitiu receber conexões na rede local.";
        }
        catch (OperationCanceledException)
        {
        }

        _listenerTask = null;
        _listenerCancellation?.Dispose();
        _listenerCancellation = null;
        AllowAccessCheckBox.IsChecked = false;
        ListenerText.Text = "Desligado. Ninguém na rede local consegue pedir acesso.";
        if (failure is not null)
        {
            SetStatus(failure, isError: true);
        }
    }

    private ValueTask HandleIncomingAsync(LanAuthenticatedConnection connection, CancellationToken cancellationToken) => HandleIncomingAsync(
        connection,
        new LanIdentityClaim(
            LanPeerRole.Client,
            Environment.MachineName,
            Environment.MachineName,
            string.IsNullOrWhiteSpace(_profile.Organization) ? Environment.MachineName : _profile.Organization,
            _identity.Fingerprint.ToString()),
        new TrustedPeerApproval(_pins, LanPeerRole.Operator),
        callerId: null,
        cancellationToken);

    private async ValueTask HandleIncomingAsync(
        LanAuthenticatedConnection connection,
        LanIdentityClaim claim,
        ILanPairingApproval approval,
        string? callerId,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_incomingBusy)
            {
                // One assisted session at a time: the extra connection is closed without pairing.
                return;
            }

            _incomingBusy = true;
        }

        var outcome = "O pedido de acesso foi interrompido.";
        var preferences = _profile.EffectivePreferences;
        var connected = new StrongBox<bool>();
        var endedByIdle = new StrongBox<bool>();
        try
        {
            var peer = await LanPairingHandshake.AcceptOperatorAsync(connection, claim, approval, cancellationToken);

            using var machine = new SessionStateMachine();
            // Neither capture nor input does anything before Connected with active consent.
            await using var screen = new GdiScreenFrameSource();
            await using var session = new LanClientSession(connection, peer, machine, this, screenSource: screen);
            machine.Changed += OnIncomingChanged;
            machine.Changed += (_, snapshot) =>
            {
                if (snapshot.State == SessionState.Connected && !Volatile.Read(ref connected.Value))
                {
                    // Idle time counts from the moment the connection opens.
                    Volatile.Write(ref _incomingLastInput, Stopwatch.GetTimestamp());
                    Volatile.Write(ref connected.Value, true);
                }
            };
            lock (_sync)
            {
                _incomingSession = session;
                _incomingPeer = peer.Fingerprint;
                _incomingIsInternet = connection.IsInternet;
                _incomingRemoteId = callerId;
            }

            using var readers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var sink = new SendInputSink();
            _incomingControlPaused = false;
            Volatile.Write(ref _incomingLastInput, Stopwatch.GetTimestamp());
            lock (_sync)
            {
                _incomingSink = sink;
            }

            var control = ApplyInputAsync(session, machine, sink, PeerChannel.Control, readers.Token);
            var pointer = ApplyInputAsync(session, machine, sink, PeerChannel.PointerMotion, readers.Token);
            var idle = EndWhenIdleAsync(session, machine, preferences.IdleMinutes, endedByIdle, readers.Token);
            try
            {
                await session.RunAsync(cancellationToken);
            }
            finally
            {
                machine.Changed -= OnIncomingChanged;
                // Release first: a stuck key must not wait for anything else.
                sink.ReleaseAll();
                await readers.CancelAsync();
                await Task.WhenAll(control, pointer, idle);
            }

            outcome = Volatile.Read(ref endedByIdle.Value)
                ? "Acesso encerrado: o mouse e o teclado ficaram sem uso pelo tempo escolhido nas Configurações."
                : LanSessionMessages.DescribeTermination(session.TerminationReason);
        }
        catch (Exception exception) when (exception is LanPairingException or IOException or InvalidDataException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            lock (_sync)
            {
                _incomingSession = null;
                _incomingPeer = null;
                _incomingSink = null;
                _incomingBusy = false;
            }

            if (preferences.LockOnSessionEnd && Volatile.Read(ref connected.Value) && !ClientNativeMethods.LockThisComputer())
            {
                outcome += " Não foi possível bloquear o PC.";
            }

            await Dispatcher.InvokeAsync(() =>
            {
                _incomingClipboard?.Dispose();
                _incomingClipboard = null;
                _incomingWindow?.CloseForEndedSession();
                _incomingWindow = null;
                SetStatus(outcome);
            });
        }
    }

    private async Task ApplyInputAsync(
        LanClientSession session,
        SessionStateMachine machine,
        SendInputSink sink,
        PeerChannel channel,
        CancellationToken cancellationToken)
    {
        SessionAuthorization? authorization = null;
        try
        {
            await foreach (var message in session.ReadAuthorizedInputAsync(channel, cancellationToken))
            {
                Volatile.Write(ref _incomingLastInput, Stopwatch.GetTimestamp());
                if (_incomingControlPaused)
                {
                    continue;
                }

                // Movement and commands are only valid on their own channel; anything else is ignored.
                if (!RemoteInputCodec.TryDecode(message.Span, out var input) || input is null ||
                    (input is PointerMove) != (channel == PeerChannel.PointerMotion))
                {
                    continue;
                }

                authorization ??= machine.GetAuthorization(AccessScope.ViewScreen | AccessScope.ControlInput);
                if (!sink.Apply(authorization, input))
                {
                    _ = Dispatcher.InvokeAsync(() => _incomingWindow?.ShowInputBlocked());
                }

                if (_incomingControlPaused)
                {
                    // Paused while this command was being applied: undo anything it left pressed.
                    sink.ReleaseAll();
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException or PeerTransportException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            // Consent or session ended: nothing else is applied.
        }
        finally
        {
            sink.ReleaseAll();
        }
    }

    async ValueTask<ConsentDecision> IConsentPrompt.RequestConsentAsync(ConsentRequest request, CancellationToken cancellationToken)
    {
        var decision = await Dispatcher.InvokeAsync(() =>
        {
            CertificateFingerprint? fingerprint;
            LanClientSession? session;
            string? callerId;
            lock (_sync)
            {
                session = _incomingSession;
                fingerprint = _incomingPeer;
                callerId = _incomingRemoteId;
            }

            var contact = _profile.Contacts.FirstOrDefault(item => item.Fingerprint == fingerprint?.ToString());
            _incomingWindow = new IncomingSessionWindow(
                request,
                contact?.Name,
                fingerprint?.ToString(),
                callerId,
                () => session?.EndByUserAsync() ?? ValueTask.CompletedTask,
                OnIncomingControlAllowedChanged);
            _incomingWindow.Show();
            _incomingWindow.Activate();
            if (_profile.EffectivePreferences.SoundOnRequest)
            {
                ClientNativeMethods.PlayRequestSound();
            }
            return _incomingWindow.Decision;
        });
        return await decision.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Ends the session after the chosen minutes without any command from the person in control. Counting starts at
    /// Connected; view-only sessions are bounded by the duration chosen on acceptance instead.
    /// </summary>
    private async Task EndWhenIdleAsync(
        LanClientSession session,
        SessionStateMachine machine,
        int minutes,
        StrongBox<bool> endedByIdle,
        CancellationToken cancellationToken)
    {
        if (minutes <= 0)
        {
            return;
        }

        var limit = TimeSpan.FromMinutes(minutes);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var snapshot = machine.Snapshot;
                if (snapshot.State != SessionState.Connected || !snapshot.GrantedPermissions.HasFlag(AccessScope.ControlInput))
                {
                    Volatile.Write(ref _incomingLastInput, Stopwatch.GetTimestamp());
                    continue;
                }

                if (Stopwatch.GetElapsedTime(Volatile.Read(ref _incomingLastInput)) >= limit)
                {
                    Volatile.Write(ref endedByIdle.Value, true);
                    await session.EndByUserAsync();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnIncomingControlAllowedChanged(bool allowed)
    {
        _incomingControlPaused = !allowed;
        if (!allowed)
        {
            SendInputSink? sink;
            lock (_sync)
            {
                sink = _incomingSink;
            }

            // A key or button held at that moment must not stay pressed.
            sink?.ReleaseAll();
        }
    }

    private void OnIncomingChanged(object? sender, SessionSnapshot snapshot) =>
        Dispatcher.InvokeAsync(() =>
        {
            _incomingWindow?.Render(snapshot);
            LanClientSession? session;
            lock (_sync)
            {
                session = _incomingSession;
            }

            if (session is { CanShareClipboard: true })
            {
                _incomingClipboard ??= new ClipboardSync(session, new WindowsClipboard(), () => true, ShowClipboardRefused);
            }
            else
            {
                _incomingClipboard?.Dispose();
                _incomingClipboard = null;
            }
        });

    private void ShowClipboardRefused() =>
        SetStatus("O texto copiado não foi enviado: é grande demais ou inválido. O limite é 256 KB.", isError: true);

    private void RevokeIncoming(LanContact contact)
    {
        var fingerprint = contact.ParseFingerprint();
        _pins.Revoke(LanPeerRole.Operator, fingerprint);
        LanClientSession? session;
        lock (_sync)
        {
            session = fingerprint.Equals(_incomingPeer) ? _incomingSession : null;
        }

        if (session is not null)
        {
            _ = session.EndByUserAsync().AsTask();
        }
    }

    private async Task StopListeningAsync()
    {
        LanClientSession? session;
        lock (_sync)
        {
            session = _incomingIsInternet ? null : _incomingSession;
        }

        if (session is not null)
        {
            await session.EndByUserAsync();
        }

        if (_listenerCancellation is { } cancellation && _listenerTask is { } task)
        {
            await cancellation.CancelAsync();
            try
            {
                await task.WaitAsync(ShutdownTimeout);
            }
            catch (TimeoutException)
            {
            }
        }
    }
}
