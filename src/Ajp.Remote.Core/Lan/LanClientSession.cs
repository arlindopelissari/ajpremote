using System.Runtime.CompilerServices;
using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Core.Lan;

public sealed record ConsentDecision
{
    private ConsentDecision(bool accepted, AccessScope grantedScope, TimeSpan duration)
    {
        Accepted = accepted;
        GrantedScope = grantedScope;
        Duration = duration;
    }

    public bool Accepted { get; }

    public AccessScope GrantedScope { get; }

    public TimeSpan Duration { get; }

    public static ConsentDecision Reject() => new(false, AccessScope.None, TimeSpan.Zero);

    public static ConsentDecision Accept(AccessScope grantedScope, TimeSpan duration) => new(true, grantedScope, duration);
}

/// <summary>Local, visible consent dialog. Implementations must show the verified technician identity and scope.</summary>
public interface IConsentPrompt
{
    ValueTask<ConsentDecision> RequestConsentAsync(ConsentRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Client (assisted PC) side of one LAN session. WebRTC is started only after explicit local
/// consent; <see cref="SessionStateMachine.MarkConnected"/> only after the transport verified the
/// DTLS identity; input is delivered only while the state machine authorizes control. Revocation,
/// expiry, transport loss or any protocol violation ends the session on both sides.
/// </summary>
public sealed class LanClientSession : LanSessionBase
{
    public static readonly TimeSpan DefaultConsentTimeout = TimeSpan.FromMinutes(2);

    private readonly VerifiedLanPeerIdentity _operator;
    private readonly SessionStateMachine _machine;
    private readonly IConsentPrompt _consentPrompt;
    private readonly TimeSpan _consentTimeout;
    private readonly IScreenFrameSource? _screenSource;
    private readonly ScreenStreamOptions _screenOptions;
    private long _droppedUnauthorizedMessages;
    private long _screenFramesSent;
    private int _screenStarted;
    private bool _requestReceived;
    private bool _offerReceived;

    public LanClientSession(
        LanAuthenticatedConnection connection,
        VerifiedLanPeerIdentity verifiedOperator,
        SessionStateMachine machine,
        IConsentPrompt consentPrompt,
        Func<IPeerTransport>? transportFactory = null,
        TimeSpan? consentTimeout = null,
        IScreenFrameSource? screenSource = null,
        ScreenStreamOptions? screenOptions = null)
        : base(LanSignalingChannel.CreateForIncomingSession(connection, verifiedOperator), transportFactory)
    {
        _screenSource = screenSource;
        _screenOptions = screenOptions ?? ScreenStreamOptions.Default;
        _operator = verifiedOperator;
        _machine = machine ?? throw new ArgumentNullException(nameof(machine));
        _consentPrompt = consentPrompt ?? throw new ArgumentNullException(nameof(consentPrompt));
        _consentTimeout = consentTimeout ?? DefaultConsentTimeout;
        if (_machine.Snapshot.State is SessionState.Requested or SessionState.Accepted or SessionState.Negotiating or SessionState.Connected)
        {
            throw new InvalidOperationException("A máquina de estados já possui uma sessão ativa.");
        }

        _machine.Changed += OnMachineChanged;
    }

    /// <summary>Messages received while control was not authorized; they are discarded, never applied.</summary>
    public long DroppedUnauthorizedMessages => Interlocked.Read(ref _droppedUnauthorizedMessages);

    public override bool CanShareClipboard => _machine.CanShareClipboard;

    protected override void OnUnauthorizedClipboard() => Interlocked.Increment(ref _droppedUnauthorizedMessages);

    /// <summary>Screen frames sent to the technician in this session.</summary>
    public long ScreenFramesSent => Interlocked.Read(ref _screenFramesSent);

    /// <summary>Completes when screen streaming stops (consent ended, session ended or capture failure).</summary>
    public Task ScreenStreamCompletion { get; private set; } = Task.CompletedTask;

    /// <summary>Runs until the session terminates.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await RunReceiveLoopAsync(cancellationToken).ConfigureAwait(false);
        await Completion.ConfigureAwait(false);
    }

    /// <summary>"Encerrar" button: always available, immediately ends capture/input and notifies the technician.</summary>
    public ValueTask EndByUserAsync() => TerminateAsync(SignalingMessageType.Revoke, "client_ended");

    /// <summary>
    /// Input messages from the technician, yielded only while the session is Connected with active
    /// control consent. Anything else is counted and dropped.
    /// </summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAuthorizedInputAsync(
        PeerChannel channel,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IPeerTransport transport;
        try
        {
            transport = await TransportReady.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            yield break;
        }

        var reader = channel == PeerChannel.Control ? transport.ControlMessages : transport.PointerMessages;
        await foreach (var message in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_machine.CanControl)
            {
                yield return message;
            }
            else
            {
                Interlocked.Increment(ref _droppedUnauthorizedMessages);
            }
        }
    }

    protected override async ValueTask HandleAsync(SignalingEnvelope envelope)
    {
        switch (envelope.Type)
        {
            case SignalingMessageType.Request when !_requestReceived:
                _requestReceived = true;
                var request = new ConsentRequest(
                    envelope.SessionId,
                    TechnicianIdentity.FromVerifiedLanPeer(_operator),
                    ReadPayload<AccessRequestPayload>(envelope).RequestedScope);
                _machine.Request(request);
                _ = AskConsentAsync(request);
                break;

            case SignalingMessageType.Offer when !_offerReceived && _machine.Snapshot.State == SessionState.Negotiating:
                _offerReceived = true;
                var transport = await StartTransportAsync().ConfigureAwait(false);
                await transport.ApplyRemoteDescriptionAsync(ToDescription(envelope), SessionToken).ConfigureAwait(false);
                var answer = await transport.CreateAnswerAsync(SessionToken).ConfigureAwait(false);
                await SendAsync(SignalingMessageType.Answer, ToPayload(answer)).ConfigureAwait(false);
                EnableIceSending();
                break;

            case SignalingMessageType.Ice when _offerReceived:
                await AddRemoteCandidateAsync(envelope).ConfigureAwait(false);
                break;

            case SignalingMessageType.Heartbeat:
                break;

            case SignalingMessageType.End:
            case SignalingMessageType.Revoke:
                await TerminateAsync(notifyType: null, "operator_ended").ConfigureAwait(false);
                break;

            case SignalingMessageType.Error:
                await TerminateAsync(notifyType: null, "peer_error").ConfigureAwait(false);
                break;

            default:
                // Offer before consent, duplicate request, answer from the operator, etc.
                await FailAsync("unexpected_message").ConfigureAwait(false);
                break;
        }
    }

    protected override void OnTransportConnected()
    {
        try
        {
            _machine.MarkConnected();
        }
        catch (InvalidOperationException)
        {
            // Consent expired or was revoked while negotiating: never mark connected.
            _ = TerminateAsync(SignalingMessageType.Revoke, "consent_inactive").AsTask();
            return;
        }

        StartScreenStreaming();
    }

    private void StartScreenStreaming()
    {
        if (_screenSource is null || Transport is not { } transport || Interlocked.Exchange(ref _screenStarted, 1) == 1)
        {
            return;
        }

        SessionAuthorization authorization;
        try
        {
            // Capability tied to the consent: revocation, expiry or End cancels it immediately.
            authorization = _machine.GetAuthorization(AccessScope.ViewScreen);
        }
        catch (Exception exception) when (exception is InvalidOperationException or UnauthorizedAccessException)
        {
            return;
        }

        ScreenStreamCompletion = RunScreenStreamingAsync(authorization, transport);
    }

    private async Task RunScreenStreamingAsync(SessionAuthorization authorization, IPeerTransport transport)
    {
        var failure = await ScreenStreamer.RunAsync(
            _screenSource!,
            authorization,
            transport,
            _screenOptions,
            () => Interlocked.Increment(ref _screenFramesSent),
            SessionToken).ConfigureAwait(false);
        if (failure is not null)
        {
            await TerminateAsync(SignalingMessageType.Error, failure).ConfigureAwait(false);
        }
    }

    protected override void OnTerminated(string reason)
    {
        _machine.Changed -= OnMachineChanged;
        if (_machine.Snapshot.State is SessionState.Requested or SessionState.Accepted or SessionState.Negotiating or SessionState.Connected)
        {
            _machine.End();
        }
    }

    private async Task AskConsentAsync(ConsentRequest request)
    {
        ConsentDecision decision;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(SessionToken);
        timeout.CancelAfter(_consentTimeout);
        try
        {
            decision = await _consentPrompt.RequestConsentAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            decision = ConsentDecision.Reject();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The prompt itself failed (for example, its window could not be built): refuse instead of waiting forever.
            decision = ConsentDecision.Reject();
        }

        if (IsTerminated)
        {
            return;
        }

        try
        {
            if (decision.Accepted)
            {
                _machine.Accept(decision.GrantedScope, decision.Duration);
                // Enter Negotiating before the technician can react to the acceptance with an offer.
                _machine.BeginNegotiation();
                await SendAsync(SignalingMessageType.Accept, new AccessDecisionPayload(decision.GrantedScope)).ConfigureAwait(false);
            }
            else
            {
                _machine.Reject();
                await SendAsync(SignalingMessageType.Reject, new AccessDecisionPayload(AccessScope.None, "consent_rejected")).ConfigureAwait(false);
                await TerminateAsync(notifyType: null, "consent_rejected").ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            await TerminateAsync(SignalingMessageType.Reject, "consent_invalid").ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            await TerminateAsync(notifyType: null, "connection_lost").ConfigureAwait(false);
        }
    }

    private void OnMachineChanged(object? sender, SessionSnapshot snapshot)
    {
        switch (snapshot.State)
        {
            case SessionState.Expired:
                _ = TerminateAsync(SignalingMessageType.Revoke, "consent_expired").AsTask();
                break;
            case SessionState.Ended:
                _ = TerminateAsync(SignalingMessageType.Revoke, "consent_revoked").AsTask();
                break;
        }
    }
}
