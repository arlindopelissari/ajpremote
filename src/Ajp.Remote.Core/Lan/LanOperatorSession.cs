using System.Runtime.CompilerServices;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Core.Lan;

public enum LanOperatorSessionState
{
    Created,
    Requesting,
    Negotiating,
    Connected,
    Rejected,
    Ended
}

/// <summary>
/// Technician side of one LAN session: requests a scope, negotiates WebRTC only after the client
/// accepted, and sends input only within the scope the client actually granted.
/// </summary>
public sealed class LanOperatorSession : LanSessionBase
{
    private readonly object _sync = new();
    private AccessScope _requestedScope;
    private LanOperatorSessionState _state = LanOperatorSessionState.Created;
    private bool _offerSent;
    private bool _answerReceived;

    public LanOperatorSession(
        LanAuthenticatedConnection connection,
        VerifiedLanPeerIdentity verifiedClient,
        Func<IPeerTransport>? transportFactory = null,
        Guid? sessionId = null,
        bool offersH264Screen = false)
        : base(CreateChannel(connection, verifiedClient, sessionId), transportFactory)
    {
        PeerName = verifiedClient.DisplayName;
        _offersH264Screen = offersH264Screen;
    }

    private readonly bool _offersH264Screen;

    protected override bool OffersH264Screen => _offersH264Screen;

    public event EventHandler<LanOperatorSessionState>? StateChanged;

    /// <summary>PC name declared by the peer whose key was verified.</summary>
    public string PeerName { get; }

    public Guid SessionId => Channel.SessionId;

    public AccessScope GrantedScope { get; private set; }

    public LanOperatorSessionState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    /// <summary>Through the relay, "ended by the user" usually arrives just after the direct connection closes.</summary>
    protected override TimeSpan TransportLossGrace => Channel.IsInternet ? TimeSpan.FromSeconds(2) : TimeSpan.Zero;

    public override bool CanShareClipboard
    {
        get
        {
            lock (_sync)
            {
                return _state == LanOperatorSessionState.Connected && GrantedScope.HasFlag(AccessScope.ShareClipboard);
            }
        }
    }

    /// <summary>Sends the access request and runs until the session terminates.</summary>
    public async Task RunAsync(AccessScope requestedScope, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_state != LanOperatorSessionState.Created)
            {
                throw new InvalidOperationException("A sessão já foi iniciada.");
            }

            _requestedScope = requestedScope;
        }

        await SendAsync(SignalingMessageType.Request, new AccessRequestPayload(requestedScope)).ConfigureAwait(false);
        Transition(LanOperatorSessionState.Requesting);
        await RunReceiveLoopAsync(cancellationToken).ConfigureAwait(false);
        await Completion.ConfigureAwait(false);
    }

    public ValueTask EndAsync() => TerminateAsync(SignalingMessageType.End, "operator_ended");

    /// <summary>Sends input only when Connected and the client granted control.</summary>
    public ValueTask SendInputAsync(PeerChannel channel, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_state != LanOperatorSessionState.Connected || !GrantedScope.HasFlag(AccessScope.ControlInput))
            {
                throw new UnauthorizedAccessException("O cliente não concedeu controle para esta sessão.");
            }
        }

        return Transport!.SendAsync(channel, payload, cancellationToken);
    }

    /// <summary>
    /// Complete screen frames from the client. Incomplete or malformed chunks are discarded by
    /// <see cref="ScreenFrameReassembler"/>; no partial frame is ever yielded.
    /// </summary>
    public async IAsyncEnumerable<ScreenFrame> ReadScreenFramesAsync(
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

        var reassembler = new ScreenFrameReassembler();
        await foreach (var chunk in transport.ScreenMessages.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reassembler.Accept(chunk.Span) is { } frame)
            {
                yield return frame;
            }
        }
    }

    protected override async ValueTask HandleAsync(SignalingEnvelope envelope)
    {
        switch (envelope.Type)
        {
            case SignalingMessageType.Accept when State == LanOperatorSessionState.Requesting:
                var granted = ReadPayload<AccessDecisionPayload>(envelope).GrantedScope;
                if (granted is AccessScope.None || (granted & ~_requestedScope) != AccessScope.None)
                {
                    await FailAsync("invalid_scope").ConfigureAwait(false);
                    return;
                }

                GrantedScope = granted;
                Transition(LanOperatorSessionState.Negotiating);
                var transport = await StartTransportAsync().ConfigureAwait(false);
                var offer = await transport.CreateOfferAsync(SessionToken).ConfigureAwait(false);
                await SendAsync(SignalingMessageType.Offer, ToPayload(offer)).ConfigureAwait(false);
                _offerSent = true;
                EnableIceSending();
                break;

            case SignalingMessageType.Reject when State == LanOperatorSessionState.Requesting:
                Transition(LanOperatorSessionState.Rejected);
                await TerminateAsync(notifyType: null, "consent_rejected").ConfigureAwait(false);
                break;

            case SignalingMessageType.Answer when _offerSent && !_answerReceived:
                _answerReceived = true;
                await Transport!.ApplyRemoteDescriptionAsync(ToDescription(envelope), SessionToken).ConfigureAwait(false);
                break;

            case SignalingMessageType.Ice when _offerSent:
                await AddRemoteCandidateAsync(envelope).ConfigureAwait(false);
                break;

            case SignalingMessageType.Heartbeat:
                break;

            case SignalingMessageType.Revoke:
            case SignalingMessageType.End:
                await TerminateAsync(notifyType: null, "client_ended").ConfigureAwait(false);
                break;

            case SignalingMessageType.Error:
                await TerminateAsync(notifyType: null, "peer_error").ConfigureAwait(false);
                break;

            default:
                await FailAsync("unexpected_message").ConfigureAwait(false);
                break;
        }
    }

    protected override void OnTransportConnected()
    {
        if (State == LanOperatorSessionState.Negotiating)
        {
            Transition(LanOperatorSessionState.Connected);
        }
    }

    protected override void OnTerminated(string reason)
    {
        if (State != LanOperatorSessionState.Rejected)
        {
            Transition(LanOperatorSessionState.Ended);
        }

        GrantedScope = AccessScope.None;
    }

    private void Transition(LanOperatorSessionState next)
    {
        lock (_sync)
        {
            if (_state == next || _state is LanOperatorSessionState.Ended ||
                (_state is LanOperatorSessionState.Rejected && next != LanOperatorSessionState.Ended))
            {
                return;
            }

            _state = next;
        }

        StateChanged?.Invoke(this, next);
    }

    private static LanSignalingChannel CreateChannel(
        LanAuthenticatedConnection connection,
        VerifiedLanPeerIdentity verifiedClient,
        Guid? sessionId)
    {
        ArgumentNullException.ThrowIfNull(verifiedClient);
        if (verifiedClient.Role != LanPeerRole.Client)
        {
            throw new InvalidOperationException("A identidade LAN autenticada não pertence a um cliente.");
        }

        return LanSignalingChannel.CreateAfterPairing(connection, verifiedClient, sessionId ?? Guid.NewGuid());
    }
}
