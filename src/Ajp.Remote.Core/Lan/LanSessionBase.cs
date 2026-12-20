using System.Runtime.CompilerServices;
using System.Text.Json;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;
using Ajp.Remote.Transport.Lan;
using Ajp.Remote.Transport.WebRtc;

namespace Ajp.Remote.Core.Lan;

/// <summary>
/// Shared plumbing for one LAN session over an authenticated, paired TLS connection:
/// a single receive loop, WebRTC signaling relay, buffered ICE and idempotent, fail-closed termination.
/// </summary>
public abstract class LanSessionBase : IAsyncDisposable
{
    private const int MaximumBufferedLocalCandidates = 64;
    private static readonly TimeSpan NotifyTimeout = TimeSpan.FromSeconds(2);

    private readonly Func<IPeerTransport> _transportFactory;
    private readonly CancellationTokenSource _sessionCancellation = new();
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<IPeerTransport> _transportReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _iceSync = new();
    private readonly List<IceCandidate> _bufferedLocalCandidates = [];
    private readonly SemaphoreSlim _clipboardSend = new(1, 1);
    private bool _canSendIce;
    private int _terminated;

    protected LanSessionBase(LanSignalingChannel channel, Func<IPeerTransport>? transportFactory)
    {
        Channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _transportFactory = transportFactory ?? (() => new SipSorceryPeerTransport());
    }

    /// <summary>Stable reason code of the termination, without sensitive data.</summary>
    public string? TerminationReason { get; private set; }

    public bool IsTerminated => Volatile.Read(ref _terminated) == 1;

    /// <summary>Completes when the session has terminated for any reason.</summary>
    public Task Completion => _completed.Task;

    internal IPeerTransport? Transport { get; private set; }

    protected LanSignalingChannel Channel { get; }

    protected CancellationToken SessionToken => _sessionCancellation.Token;

    protected Task<IPeerTransport> TransportReady => _transportReady.Task;

    public async ValueTask DisposeAsync()
    {
        await TerminateAsync(SignalingMessageType.End, "session_disposed").ConfigureAwait(false);
        await Channel.DisposeAsync().ConfigureAwait(false);
        _sessionCancellation.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>True only while the session is Connected and the assisted user granted clipboard sharing.</summary>
    public abstract bool CanShareClipboard { get; }

    /// <summary>Sends plain text; permission is checked again before every chunk.</summary>
    public async Task SendClipboardTextAsync(string text, CancellationToken cancellationToken)
    {
        EnsureClipboardAllowed();
        var chunks = ClipboardTextCodec.Split(text);
        // One text at a time: interleaved chunks would be discarded by the other side.
        await _clipboardSend.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var chunk in chunks)
            {
                EnsureClipboardAllowed();
                await Transport!.SendAsync(PeerChannel.Clipboard, chunk, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _clipboardSend.Release();
        }
    }

    /// <summary>Complete texts from the other side. Anything received without permission is discarded.</summary>
    public async IAsyncEnumerable<string> ReadClipboardTextAsync([EnumeratorCancellation] CancellationToken cancellationToken)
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

        var reassembler = new ClipboardTextReassembler();
        await foreach (var chunk in transport.ClipboardMessages.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!CanShareClipboard)
            {
                OnUnauthorizedClipboard();
                continue;
            }

            if (reassembler.Accept(chunk.Span) is { } text)
            {
                yield return text;
            }
        }
    }

    protected virtual void OnUnauthorizedClipboard()
    {
    }

    private void EnsureClipboardAllowed()
    {
        if (!CanShareClipboard)
        {
            throw new UnauthorizedAccessException("O compartilhamento da área de transferência não foi autorizado nesta sessão.");
        }
    }

    protected abstract ValueTask HandleAsync(SignalingEnvelope envelope);

    /// <summary>Called once, synchronously, when the session terminates.</summary>
    protected abstract void OnTerminated(string reason);

    protected virtual void OnTransportConnected()
    {
    }

    protected async Task RunReceiveLoopAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, SessionToken);
        try
        {
            while (!IsTerminated)
            {
                var envelope = await Channel.ReceiveAsync(linked.Token).ConfigureAwait(false);
                await HandleAsync(envelope).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (IsTerminated || cancellationToken.IsCancellationRequested)
        {
            await TerminateAsync(SignalingMessageType.End, "session_cancelled").ConfigureAwait(false);
        }
        catch (ProtocolValidationException exception)
        {
            await FailAsync(exception.Code).ConfigureAwait(false);
        }
        catch (PeerTransportException exception)
        {
            await FailAsync(exception.Code).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException)
        {
            await TerminateAsync(notifyType: null, "connection_lost").ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Invalid request content or a transition the state machine refuses.
            await FailAsync("invalid_request").ConfigureAwait(false);
        }
    }

    /// <summary>Protocol violation: notify the peer with a non-retryable error and end.</summary>
    protected ValueTask FailAsync(string code) => TerminateAsync(SignalingMessageType.Error, code);

    protected async ValueTask<IPeerTransport> StartTransportAsync()
    {
        var transport = _transportFactory();
        transport.LocalIceCandidateGathered += OnLocalIceCandidate;
        transport.StateChanged += OnTransportStateChanged;
        Transport = transport;
        var sessionId = Channel.SessionId.ToString("D");
        var options = (Channel.IsInternet ? PeerTransportOptions.ForInternet(sessionId) : PeerTransportOptions.ForOfflineLan(sessionId))
            with { OffersH264Screen = OffersH264Screen };
        await transport.StartAsync(options, SessionToken).ConfigureAwait(false);
        _transportReady.TrySetResult(transport);
        if (IsTerminated)
        {
            await transport.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return transport;
    }

    /// <summary>Local candidates are held until our description has been sent, then flushed.</summary>
    protected void EnableIceSending()
    {
        IceCandidate[] pending;
        lock (_iceSync)
        {
            _canSendIce = true;
            pending = [.. _bufferedLocalCandidates];
            _bufferedLocalCandidates.Clear();
        }

        foreach (var candidate in pending)
        {
            SendCandidate(candidate);
        }
    }

    protected ValueTask SendAsync<T>(SignalingMessageType type, T payload) =>
        Channel.SendAsync(
            new SignalingEnvelope(
                ProtocolConstants.CurrentVersion,
                type,
                Channel.SessionId,
                Guid.NewGuid(),
                JsonSerializer.SerializeToElement(payload, ProtocolJson.Options)),
            SessionToken);

    protected static T ReadPayload<T>(SignalingEnvelope envelope) =>
        envelope.Payload.Deserialize<T>(ProtocolJson.Options)
        ?? throw new ProtocolValidationException("invalid_payload", "Payload ausente.");

    protected static SessionDescription ToDescription(SignalingEnvelope envelope)
    {
        var payload = ReadPayload<SessionDescriptionPayload>(envelope);
        return new SessionDescription(
            envelope.Type == SignalingMessageType.Offer ? "offer" : "answer",
            payload.Sdp,
            payload.DtlsFingerprintSha256);
    }

    protected static SessionDescriptionPayload ToPayload(SessionDescription description) =>
        new(description.Sdp, description.DtlsFingerprintSha256);

    protected async ValueTask AddRemoteCandidateAsync(SignalingEnvelope envelope)
    {
        var transport = Transport ?? throw new ProtocolValidationException("unexpected_message", "Candidato ICE antes da negociação.");
        var payload = ReadPayload<IceCandidatePayload>(envelope);
        try
        {
            await transport.AddRemoteIceCandidateAsync(
                new IceCandidate(payload.Candidate, payload.SdpMid, (ushort?)payload.SdpMLineIndex),
                SessionToken).ConfigureAwait(false);
        }
        catch (PeerTransportException exception) when (exception.Code == "candidate_rejected")
        {
            // Outside the offline LAN policy: ignore the candidate, never widen the policy.
        }
    }

    protected async ValueTask TerminateAsync(SignalingMessageType? notifyType, string reason)
    {
        if (Interlocked.Exchange(ref _terminated, 1) == 1)
        {
            return;
        }

        TerminationReason = reason;
        OnTerminated(reason);
        if (notifyType is { } type && Channel.SessionId != Guid.Empty)
        {
            using var notifyTimeout = new CancellationTokenSource(NotifyTimeout);
            try
            {
                var envelope = new SignalingEnvelope(
                    ProtocolConstants.CurrentVersion,
                    type,
                    Channel.SessionId,
                    Guid.NewGuid(),
                    type == SignalingMessageType.Error
                        ? JsonSerializer.SerializeToElement(new ErrorPayload(reason, "Sessão encerrada por violação de protocolo.", false), ProtocolJson.Options)
                        : JsonSerializer.SerializeToElement(new SessionTerminationPayload(reason), ProtocolJson.Options));
                await Channel.SendAsync(envelope, notifyTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or ProtocolValidationException)
            {
                // Best effort: the local side is already closed regardless of the peer.
            }
        }

        await _sessionCancellation.CancelAsync().ConfigureAwait(false);
        if (Transport is { } transport)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }

        _transportReady.TrySetCanceled();
        _completed.TrySetResult();
    }

    private void OnLocalIceCandidate(object? sender, IceCandidate candidate)
    {
        lock (_iceSync)
        {
            if (!_canSendIce)
            {
                if (_bufferedLocalCandidates.Count < MaximumBufferedLocalCandidates)
                {
                    _bufferedLocalCandidates.Add(candidate);
                }

                return;
            }
        }

        SendCandidate(candidate);
    }

    private void SendCandidate(IceCandidate candidate) =>
        _ = SendBestEffortAsync(SignalingMessageType.Ice, new IceCandidatePayload(candidate.Candidate, candidate.SdpMid, candidate.SdpMLineIndex));

    private async Task SendBestEffortAsync<T>(SignalingMessageType type, T payload)
    {
        try
        {
            await SendAsync(type, payload).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            await TerminateAsync(notifyType: null, "connection_lost").ConfigureAwait(false);
        }
        catch (ProtocolValidationException exception)
        {
            await FailAsync(exception.Code).ConfigureAwait(false);
        }
    }

    private void OnTransportStateChanged(object? sender, PeerTransportState state)
    {
        switch (state)
        {
            case PeerTransportState.Connected:
                OnTransportConnected();
                break;
            case PeerTransportState.Faulted:
            case PeerTransportState.Stopped:
                _ = EndAfterTransportLossAsync();
                break;
        }
    }

    /// <summary>
    /// Time to wait for the reason sent by the other side. The assisted PC must keep zero: there, losing the transport
    /// ends the authorization immediately.
    /// </summary>
    protected virtual TimeSpan TransportLossGrace => TimeSpan.Zero;

    /// <summary>Viewer side: this PC can decode H.264 screen frames.</summary>
    protected virtual bool OffersH264Screen => false;

    private async Task EndAfterTransportLossAsync()
    {
        if (TransportLossGrace > TimeSpan.Zero)
        {
            await Task.WhenAny(Completion, Task.Delay(TransportLossGrace)).ConfigureAwait(false);
        }

        await TerminateAsync(SignalingMessageType.End, "transport_lost").ConfigureAwait(false);
    }
}
