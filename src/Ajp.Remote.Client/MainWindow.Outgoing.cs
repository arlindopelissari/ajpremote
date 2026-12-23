using System.IO;
using System.Net.Sockets;
using System.Windows;
using Ajp.Remote.Capture.Windows.Video;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport.Lan;
using Ajp.Remote.Transport.Wan;

namespace Ajp.Remote.Client;

public partial class MainWindow
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    // Checked once, off the UI thread: Windows N editions without the Media Feature Pack have no H.264 decoder.
    private static readonly Lazy<Task<bool>> CanDecodeH264 = new(() => Task.Run(H264Decoder.IsAvailable));
    private CancellationTokenSource? _outgoingCancellation;
    private LanOperatorSession? _outgoingSession;
    private Task? _outgoingTask;
    private ViewerWindow? _viewer;

    private void OnConnectClick(object sender, RoutedEventArgs e)
    {
        var text = RemoteAddressTextBox.Text.Trim();
        if (text.Length == 0)
        {
            SetStatus("Digite o ID, o endereço ou cole o código de acesso.", isError: true);
            return;
        }

        if (text.StartsWith(LanAccessCode.Scheme + ":", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryReadCode(text, out var code))
            {
                return;
            }

            UpdateProfile(_profile.WithContact(code, grantIncoming: false));
            RemoteAddressTextBox.Text = code.Host;
            Connect(_profile.Contacts[0]);
            return;
        }

        if (RemoteId.TryParse(text, out var id))
        {
            if (id == _remoteId)
            {
                SetStatus("Esse é o ID deste PC. Digite o do outro.", isError: true);
                return;
            }

            // Empty fingerprint: first contact, remembered after the connection is verified.
            Connect(_profile.Contacts.FirstOrDefault(item => item.Host == id)
                ?? new LanContact(RemoteId.Format(id), id, _profile.Port, string.Empty, MayRequestAccess: false));
            return;
        }

        var contact = _profile.Contacts.FirstOrDefault(item =>
            item.Host.Equals(text, StringComparison.OrdinalIgnoreCase) || item.Name.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (contact is null)
        {
            SetStatus("Primeira conexão com esse PC: peça o código de acesso dele e cole aqui.", isError: true);
            return;
        }

        Connect(contact);
    }

    private void Connect(LanContact contact)
    {
        if (_outgoingTask is not null)
        {
            SetStatus("Encerre a sessão atual antes de abrir outra.", isError: true);
            return;
        }

        _outgoingCancellation = new CancellationTokenSource();
        ConnectButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        SetStatus($"Conectando a {contact.Name}…", isBusy: true);
        _outgoingTask = RunOutgoingAsync(contact, _outgoingCancellation.Token);
    }

    private async Task RunOutgoingAsync(LanContact contact, CancellationToken cancellationToken)
    {
        // Never complete synchronously: the caller stores this task first.
        await Task.Yield();
        // The license of whoever connects counts. A slow or absent server never blocks the connection: the stored one is used.
        await RefreshLicenseIfDueAsync(LicenseCheckBeforeConnect);
        string outcome;
        var isError = true;
        LanAuthenticatedConnection? connection = null;
        try
        {
            connection = contact.IsInternet
                ? await CallByIdAsync(contact, cancellationToken)
                : await new LanTlsConnector().ConnectAsync(contact.Host, contact.Port, _identity, contact.ParseFingerprint(), ConnectTimeout, cancellationToken);
            var pin = connection.PeerFingerprint;
            var claim = new LanIdentityClaim(
                LanPeerRole.Operator,
                contact.IsInternet ? "internet" : $"{Environment.UserName}@{Environment.MachineName}",
                _profile.DisplayName,
                _profile.Organization,
                _identity.Fingerprint.ToString());
            var verified = await LanPairingHandshake.PairWithClientAsync(connection, claim, new PinnedPeerApproval(pin), cancellationToken);
            if (contact.IsInternet)
            {
                UpdateProfile(_profile.WithRemoteContact(contact.Host, pin));
            }

            var offersH264Screen = await CanDecodeH264.Value.ConfigureAwait(true);
            await using var session = new LanOperatorSession(connection, verified, offersH264Screen: offersH264Screen);
            session.StateChanged += OnOutgoingStateChanged;
            _outgoingSession = session;
            try
            {
                await session.RunAsync(AccessScope.ViewScreen | AccessScope.ControlInput | AccessScope.ShareClipboard, cancellationToken);
            }
            finally
            {
                session.StateChanged -= OnOutgoingStateChanged;
                _outgoingSession = null;
                _viewer?.CloseForEndedSession();
                _viewer = null;
            }

            // "operator_ended" is this side's own action; the shared text is written for the accessed PC.
            outcome = session.TerminationReason == "operator_ended"
                ? "Você encerrou a sessão."
                : LanSessionMessages.DescribeTermination(session.TerminationReason);
            isError = session.TerminationReason is not ("operator_ended" or "client_ended" or "consent_expired");
        }
        catch (LanConnectionException exception)
        {
            outcome = exception.Failure == LanConnectionFailure.TlsAuthenticationFailed
                ? $"{contact.Name} ainda não autorizou este PC, ou a identidade dele mudou. Envie o seu código de acesso e confira o código dele."
                : LanSessionMessages.DescribeConnectionFailure(exception.Failure);
        }
        catch (WanRelayException exception)
        {
            outcome = exception.Failure == WanFailure.IdentityRejected && contact.Fingerprint.Length > 0
                ? $"A identidade de {contact.Name} mudou desde a última vez. A conexão foi bloqueada; confirme com a pessoa antes de remover o contato."
                : DescribeInternetFailure(exception.Failure);
        }
        catch (LanPairingException)
        {
            outcome = "O outro PC não confirmou a identidade.";
        }
        catch (ArgumentException)
        {
            outcome = "Endereço inválido.";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException or SocketException)
        {
            outcome = $"{contact.Name} recusou a conexão. Confirme se ele autorizou o seu código e não está em outra sessão.";
        }
        catch (OperationCanceledException)
        {
            isError = !cancellationToken.IsCancellationRequested;
            outcome = isError ? "O outro PC não respondeu a tempo." : "Conexão cancelada.";
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }
        }

        _outgoingCancellation?.Dispose();
        _outgoingCancellation = null;
        _outgoingTask = null;
        ConnectButton.IsEnabled = true;
        CancelButton.Visibility = Visibility.Collapsed;
        SetStatus(outcome, isError);
    }

    private void OnOutgoingStateChanged(object? sender, LanOperatorSessionState state) => Dispatcher.InvokeAsync(() =>
    {
        if (sender is not LanOperatorSession session || !ReferenceEquals(session, _outgoingSession))
        {
            return;
        }

        switch (state)
        {
            case LanOperatorSessionState.Requesting:
                SetStatus("Pedido enviado. Aguardando a pessoa aceitar…", isBusy: true);
                break;
            case LanOperatorSessionState.Negotiating:
                SetStatus("Pedido aceito. Abrindo a conexão segura…", isBusy: true);
                break;
            case LanOperatorSessionState.Connected when _viewer is null:
                SetStatus("Conectado.");
                _viewer = new ViewerWindow(session, session.PeerName, ShowClipboardRefused, _profile.EffectivePreferences, CreateFreeGate());
                _viewer.Closed += (_, _) => _viewer = null;
                _viewer.Show();
                break;
        }
    });

    private async void OnCancelClick(object sender, RoutedEventArgs e) => await StopOutgoingAsync();

    private async Task StopOutgoingAsync()
    {
        if (_outgoingTask is not { } task)
        {
            return;
        }

        if (_outgoingSession is { } session)
        {
            await session.EndAsync();
        }

        if (_outgoingCancellation is { } cancellation)
        {
            await cancellation.CancelAsync();
        }

        try
        {
            await task.WaitAsync(ShutdownTimeout);
        }
        catch (TimeoutException)
        {
        }
    }
}
