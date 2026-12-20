using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Ajp.Remote.Protocol;
using SIPSorcery.Net;

namespace Ajp.Remote.Transport.WebRtc;

/// <summary>
/// <see cref="IPeerTransport"/> over SIPSorcery 10.0.17 (ADR 0001, option A).
/// Security properties enforced here, in addition to the library's own DTLS checks:
/// the SDP fingerprint must equal the authenticated signaling value, the negotiated remote
/// DTLS fingerprint must match it before Connected, offline LAN uses host-only private
/// candidates with no ICE servers, and any failure on either side ends the session.
/// </summary>
public sealed partial class SipSorceryPeerTransport : IPeerTransport
{
    internal const string ControlLabel = "control";
    internal const string PointerLabel = "pointer";
    internal const string ScreenLabel = "screen";
    internal const string ClipboardLabel = "clipboard";
    /// <summary>Data channel sub-protocol of the screen channel when the viewer decodes H.264.</summary>
    internal const string ScreenH264Protocol = "desklume-h264";
    private const int MaximumPendingRemoteCandidates = 64;
    private const ulong MaximumPointerBufferedBytes = 64 * 1024;

    private readonly object _sync = new();
    private readonly IceCandidatePolicy _candidatePolicy;
    private readonly Queue<RTCIceCandidateInit> _pendingRemoteCandidates = new();
    private RTCPeerConnection? _peer;
    private PeerTransportOptions? _options;
    private Channel<ReadOnlyMemory<byte>>? _controlQueue;
    private Channel<ReadOnlyMemory<byte>>? _pointerQueue;
    private Channel<ReadOnlyMemory<byte>>? _screenQueue;
    private Channel<ReadOnlyMemory<byte>>? _clipboardQueue;
    private RTCDataChannel? _control;
    private RTCDataChannel? _pointer;
    private RTCDataChannel? _screen;
    private RTCDataChannel? _clipboard;
    private CancellationTokenSource? _connectTimeout;
    private string? _expectedRemoteFingerprint;
    private string? _negotiatedRemoteFingerprint;
    private bool _isOfferer;
    private bool _isAnswerer;
    private bool _localDescriptionSet;
    private bool _remoteDescriptionApplied;
    private bool _dtlsVerified;
    private PeerTransportState _state = PeerTransportState.Created;
    private long _droppedScreenChunks;

    public SipSorceryPeerTransport(IceCandidatePolicy? candidatePolicy = null)
    {
        _candidatePolicy = candidatePolicy ?? new IceCandidatePolicy();
    }

    public event EventHandler<IceCandidate>? LocalIceCandidateGathered;

    public event EventHandler<PeerTransportState>? StateChanged;

    public PeerTransportState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    /// <summary>Stable reason code of the last fault, without sensitive data.</summary>
    public string? FaultCode { get; private set; }

    public string? LocalDtlsFingerprintSha256
    {
        get
        {
            var fingerprint = _peer?.DtlsCertificateFingerprint;
            return fingerprint is not null && IsSha256(fingerprint.algorithm)
                ? NormalizeFingerprint(fingerprint.value)
                : null;
        }
    }

    public string? NegotiatedRemoteDtlsFingerprintSha256
    {
        get
        {
            lock (_sync)
            {
                return _negotiatedRemoteFingerprint;
            }
        }
    }

    public ChannelReader<ReadOnlyMemory<byte>> ControlMessages =>
        (_controlQueue ?? throw new InvalidOperationException("O transporte não foi iniciado.")).Reader;

    public ChannelReader<ReadOnlyMemory<byte>> PointerMessages =>
        (_pointerQueue ?? throw new InvalidOperationException("O transporte não foi iniciado.")).Reader;

    public ChannelReader<ReadOnlyMemory<byte>> ScreenMessages =>
        (_screenQueue ?? throw new InvalidOperationException("O transporte não foi iniciado.")).Reader;

    public ChannelReader<ReadOnlyMemory<byte>> ClipboardMessages =>
        (_clipboardQueue ?? throw new InvalidOperationException("O transporte não foi iniciado.")).Reader;

    public bool PeerAcceptsH264Screen { get; private set; }

    /// <summary>Screen chunks dropped because the local reader fell behind (the frame is discarded by reassembly).</summary>
    public long DroppedScreenChunks => Interlocked.Read(ref _droppedScreenChunks);

    public ulong GetBufferedAmount(PeerChannel channel)
    {
        RTCDataChannel? target;
        lock (_sync)
        {
            target = SelectChannel(channel);
        }

        return target?.bufferedAmount ?? 0;
    }

    public ValueTask StartAsync(PeerTransportOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            RequireState(PeerTransportState.Created);
            _options = options;
            _controlQueue = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(options.ControlQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });
            _pointerQueue = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(options.PointerQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
            });
            _screenQueue = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(options.ScreenQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });

            _clipboardQueue = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(options.ClipboardQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });

            var configuration = new RTCConfiguration
            {
                iceServers = options.IceServers.Select(ToRtcIceServer).ToList(),
            };
            _peer = new RTCPeerConnection(configuration);
            _peer.onicecandidate += OnLocalIceCandidate;
            _peer.onconnectionstatechange += OnConnectionStateChange;
            _peer.ondatachannel += OnRemoteDataChannel;
        }

        Transition(PeerTransportState.Starting);
        return ValueTask.CompletedTask;
    }

    public async ValueTask<SessionDescription> CreateOfferAsync(CancellationToken cancellationToken)
    {
        RTCPeerConnection peer;
        lock (_sync)
        {
            RequireState(PeerTransportState.Starting);
            if (_isOfferer || _isAnswerer || _localDescriptionSet)
            {
                throw new PeerTransportException("invalid_negotiation", "A oferta já foi criada ou o papel é de resposta.");
            }

            _isOfferer = true;
            peer = _peer!;
        }

        var control = await peer.createDataChannel(ControlLabel, new RTCDataChannelInit { ordered = true }).ConfigureAwait(false);
        var pointer = await peer.createDataChannel(PointerLabel, new RTCDataChannelInit { ordered = false, maxRetransmits = 0 }).ConfigureAwait(false);
        var screen = await peer.createDataChannel(
            ScreenLabel,
            new RTCDataChannelInit { ordered = true, protocol = _options!.OffersH264Screen ? ScreenH264Protocol : string.Empty }).ConfigureAwait(false);
        var clipboard = await peer.createDataChannel(ClipboardLabel, new RTCDataChannelInit { ordered = true }).ConfigureAwait(false);
        lock (_sync)
        {
            _control = control;
            _pointer = pointer;
            _screen = screen;
            _clipboard = clipboard;
        }

        AttachChannel(control, PeerChannel.Control);
        AttachChannel(pointer, PeerChannel.PointerMotion);
        AttachChannel(screen, PeerChannel.ScreenFrames);
        AttachChannel(clipboard, PeerChannel.Clipboard);
        cancellationToken.ThrowIfCancellationRequested();

        var offer = peer.createOffer(null);
        await peer.setLocalDescription(offer).ConfigureAwait(false);
        lock (_sync)
        {
            _localDescriptionSet = true;
        }

        return ToDescription(offer);
    }

    public async ValueTask<SessionDescription> CreateAnswerAsync(CancellationToken cancellationToken)
    {
        RTCPeerConnection peer;
        lock (_sync)
        {
            if (!_isAnswerer || !_remoteDescriptionApplied || _localDescriptionSet || IsTerminal(_state))
            {
                throw new PeerTransportException("invalid_negotiation", "A resposta exige uma oferta remota aplicada.");
            }

            peer = _peer!;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var answer = peer.createAnswer(null);
        await peer.setLocalDescription(answer).ConfigureAwait(false);
        lock (_sync)
        {
            _localDescriptionSet = true;
        }

        return ToDescription(answer);
    }

    public ValueTask ApplyRemoteDescriptionAsync(SessionDescription description, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(description);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(description.Sdp) || description.Sdp.Length > ProtocolConstants.MaximumSessionDescriptionCharacters)
        {
            throw new PeerTransportException("invalid_sdp", "O SDP remoto é vazio ou excede o limite.");
        }

        var declared = NormalizeFingerprintOrThrow(description.DtlsFingerprintSha256);
        var inSdp = ExtractSdpFingerprint(description.Sdp);
        if (!string.Equals(declared, inSdp, StringComparison.Ordinal))
        {
            throw new PeerTransportException("fingerprint_mismatch", "A fingerprint do SDP não corresponde à sinalização autenticada.");
        }

        RTCSdpType type;
        RTCPeerConnection peer;
        PeerTransportOptions options;
        lock (_sync)
        {
            if (_state != PeerTransportState.Starting || _remoteDescriptionApplied)
            {
                throw new PeerTransportException("invalid_negotiation", "A descrição remota não é esperada neste estado.");
            }

            if (description.Type == "offer" && !_isOfferer)
            {
                type = RTCSdpType.offer;
                _isAnswerer = true;
            }
            else if (description.Type == "answer" && _isOfferer && _localDescriptionSet)
            {
                type = RTCSdpType.answer;
            }
            else
            {
                throw new PeerTransportException("invalid_negotiation", "Tipo de descrição remota inesperado para o papel local.");
            }

            peer = _peer!;
            options = _options!;
        }

        var sdp = options.IsLanOnly ? RemoveDisallowedCandidateLines(description.Sdp) : description.Sdp;
        var result = peer.setRemoteDescription(new RTCSessionDescriptionInit { type = type, sdp = sdp });
        if (result != SetDescriptionResultEnum.OK)
        {
            Fault("remote_description_rejected");
            throw new PeerTransportException("remote_description_rejected", "A descrição remota foi rejeitada pela pilha WebRTC.");
        }

        RTCIceCandidateInit[] pending;
        lock (_sync)
        {
            _expectedRemoteFingerprint = declared;
            _remoteDescriptionApplied = true;
            pending = [.. _pendingRemoteCandidates];
            _pendingRemoteCandidates.Clear();
            _connectTimeout = new CancellationTokenSource(options.ConnectTimeout);
            _connectTimeout.Token.Register(() =>
            {
                if (State != PeerTransportState.Connected)
                {
                    Fault("connect_timeout");
                }
            });
        }

        Transition(PeerTransportState.Connecting);
        foreach (var candidate in pending)
        {
            peer.addIceCandidate(candidate);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask AddRemoteIceCandidateAsync(IceCandidate candidate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        cancellationToken.ThrowIfCancellationRequested();
        RTCPeerConnection peer;
        var init = new RTCIceCandidateInit
        {
            candidate = candidate.Candidate,
            sdpMid = candidate.SdpMid,
            sdpMLineIndex = candidate.SdpMLineIndex ?? 0,
        };

        lock (_sync)
        {
            if (IsTerminal(_state) || _state == PeerTransportState.Created)
            {
                throw new PeerTransportException("invalid_state", "O transporte não aceita candidatos neste estado.");
            }

            if (_options!.IsLanOnly && !_candidatePolicy.IsAllowedForLan(candidate.Candidate))
            {
                throw new PeerTransportException("candidate_rejected", "Candidato ICE fora da política LAN offline.");
            }

            if (!_remoteDescriptionApplied)
            {
                if (_pendingRemoteCandidates.Count >= MaximumPendingRemoteCandidates)
                {
                    throw new PeerTransportException("too_many_candidates", "Limite de candidatos pendentes excedido.");
                }

                _pendingRemoteCandidates.Enqueue(init);
                return ValueTask.CompletedTask;
            }

            peer = _peer!;
        }

        peer.addIceCandidate(init);
        return ValueTask.CompletedTask;
    }

    public ValueTask SendAsync(PeerChannel channel, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RTCDataChannel? target;
        lock (_sync)
        {
            if (_state != PeerTransportState.Connected)
            {
                throw new PeerTransportException("not_connected", "O transporte não está conectado.");
            }

            if (payload.IsEmpty || payload.Length > _options!.MaximumMessageBytes)
            {
                throw new PeerTransportException("message_too_large", "Mensagem vazia ou acima do limite.");
            }

            if (channel == PeerChannel.ScreenFrames && !_isAnswerer)
            {
                // Screen frames flow only from the assisted PC (answerer) to the technician.
                throw new PeerTransportException("invalid_direction", "Somente o PC assistido envia quadros de tela.");
            }

            target = SelectChannel(channel);
        }

        if (target is null || !target.IsOpened)
        {
            throw new PeerTransportException("channel_closed", "O data channel não está aberto.");
        }

        if (channel == PeerChannel.PointerMotion && target.bufferedAmount > MaximumPointerBufferedBytes)
        {
            // Pointer movement is replaceable: drop stale events instead of queueing latency.
            return ValueTask.CompletedTask;
        }

        if (channel == PeerChannel.ScreenFrames && _peer is { } peer)
        {
            SctpSendWindow.TryTune(peer, _options.IsLanOnly ? SctpSendWindow.LanFloorBytes : SctpSendWindow.InternetFloorBytes);
        }

        var bytes = payload.ToArray();
        target.send(bytes, 0, bytes.Length);
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken cancellationToken)
    {
        Shutdown(PeerTransportState.Stopped, faultCode: null);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Shutdown(PeerTransportState.Stopped, faultCode: null);
        RTCPeerConnection? peer;
        lock (_sync)
        {
            peer = _peer;
            _peer = null;
        }

        peer?.Dispose();
        return ValueTask.CompletedTask;
    }

    internal static string ExtractSdpFingerprint(string sdp)
    {
        string? found = null;
        foreach (Match match in SdpFingerprintLine().Matches(sdp))
        {
            if (!IsSha256(match.Groups["alg"].Value))
            {
                throw new PeerTransportException("unsupported_fingerprint", "O SDP contém fingerprint que não é SHA-256.");
            }

            var value = NormalizeFingerprintOrThrow(match.Groups["value"].Value);
            if (found is not null && !string.Equals(found, value, StringComparison.Ordinal))
            {
                throw new PeerTransportException("ambiguous_fingerprint", "O SDP contém fingerprints DTLS divergentes.");
            }

            found = value;
        }

        return found ?? throw new PeerTransportException("missing_fingerprint", "O SDP não contém fingerprint DTLS SHA-256.");
    }

    internal string RemoveDisallowedCandidateLines(string sdp)
    {
        var builder = new StringBuilder(sdp.Length);
        foreach (var line in sdp.Split("\r\n"))
        {
            if (line.StartsWith("a=candidate:", StringComparison.Ordinal) && !_candidatePolicy.IsAllowedForLan(line))
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append("\r\n");
            }

            builder.Append(line);
        }

        return builder.ToString();
    }

    private void OnLocalIceCandidate(RTCIceCandidate candidate)
    {
        PeerTransportOptions? options;
        lock (_sync)
        {
            options = _options;
            if (options is null || IsTerminal(_state))
            {
                return;
            }
        }

        if (candidate is null || (options.IsLanOnly && !_candidatePolicy.IsAllowedForLan(candidate.candidate)))
        {
            return;
        }

        LocalIceCandidateGathered?.Invoke(this, new IceCandidate(candidate.candidate, candidate.sdpMid, candidate.sdpMLineIndex));
    }

    private void OnConnectionStateChange(RTCPeerConnectionState state)
    {
        switch (state)
        {
            case RTCPeerConnectionState.connected:
                VerifyNegotiatedFingerprint();
                break;
            case RTCPeerConnectionState.failed:
                Fault("peer_failed");
                break;
            case RTCPeerConnectionState.disconnected:
                // Fail closed: a lost path ends capture and input; reconnecting requires new authorization.
                Fault("peer_disconnected");
                break;
            case RTCPeerConnectionState.closed:
                Fault("peer_closed");
                break;
        }
    }

    private void VerifyNegotiatedFingerprint()
    {
        var remote = _peer?.RemotePeerDtlsFingerprint;
        string? observed = remote is not null && IsSha256(remote.algorithm) ? TryNormalizeFingerprint(remote.value) : null;
        lock (_sync)
        {
            if (IsTerminal(_state))
            {
                return;
            }

            if (observed is null || !string.Equals(observed, _expectedRemoteFingerprint, StringComparison.Ordinal))
            {
                observed = null;
            }
            else
            {
                _negotiatedRemoteFingerprint = observed;
                _dtlsVerified = true;
            }
        }

        if (observed is null)
        {
            Fault("fingerprint_mismatch");
            return;
        }

        TryPromoteToConnected();
    }

    private void OnRemoteDataChannel(RTCDataChannel channel)
    {
        if (channel is null)
        {
            return;
        }

        // Only the answerer accepts channels, and only the four expected labels, once each.
        // SIPSorcery 10.0.17 does not surface the remote DCEP reliability parameters on the
        // answerer (both report ordered/reliable), so the profile is enforced by the offerer,
        // which is the side that sends pointer motion.
        PeerChannel? kind = null;
        lock (_sync)
        {
            if (_isAnswerer && !IsTerminal(_state))
            {
                if (channel.label == ControlLabel && _control is null)
                {
                    _control = channel;
                    kind = PeerChannel.Control;
                }
                else if (channel.label == PointerLabel && _pointer is null)
                {
                    _pointer = channel;
                    kind = PeerChannel.PointerMotion;
                }
                else if (channel.label == ScreenLabel && _screen is null)
                {
                    _screen = channel;
                    kind = PeerChannel.ScreenFrames;
                    PeerAcceptsH264Screen = channel.protocol == ScreenH264Protocol;
                }
                else if (channel.label == ClipboardLabel && _clipboard is null)
                {
                    _clipboard = channel;
                    kind = PeerChannel.Clipboard;
                }
            }
        }

        if (kind is null)
        {
            channel.close();
            Fault("unexpected_channel");
            return;
        }

        AttachChannel(channel, kind.Value);
        if (channel.IsOpened)
        {
            TryPromoteToConnected();
        }
    }

    private void AttachChannel(RTCDataChannel channel, PeerChannel kind)
    {
        channel.onopen += TryPromoteToConnected;
        channel.onclose += () => Fault("channel_closed");
        channel.onmessage += (_, protocol, payload) => OnMessage(kind, protocol, payload);
    }

    private void OnMessage(PeerChannel kind, DataChannelPayloadProtocols protocol, byte[]? payload)
    {
        if (payload is null || payload.Length == 0 || protocol is not (DataChannelPayloadProtocols.WebRTC_Binary or DataChannelPayloadProtocols.WebRTC_String))
        {
            return;
        }

        Channel<ReadOnlyMemory<byte>>? queue;
        string? violation = null;
        lock (_sync)
        {
            if (!_dtlsVerified || IsTerminal(_state))
            {
                return;
            }

            queue = null;
            if (payload.Length > _options!.MaximumMessageBytes)
            {
                violation = "message_too_large";
            }
            else if (kind == PeerChannel.ScreenFrames && _isAnswerer)
            {
                // The technician must never push frames to the assisted PC.
                violation = "invalid_direction";
            }
            else
            {
                queue = kind switch
                {
                    PeerChannel.Control => _controlQueue,
                    PeerChannel.PointerMotion => _pointerQueue,
                    PeerChannel.Clipboard => _clipboardQueue,
                    _ => _screenQueue
                };
            }
        }

        if (violation is not null || queue is null)
        {
            Fault(violation ?? "unexpected_channel");
            return;
        }

        if (kind == PeerChannel.ScreenFrames)
        {
            if (!queue.Writer.TryWrite(payload))
            {
                Interlocked.Increment(ref _droppedScreenChunks);
            }

            return;
        }

        if (!queue.Writer.TryWrite(payload) && kind == PeerChannel.Control)
        {
            // Control events must never be silently lost; overflow ends the session.
            Fault("control_queue_overflow");
        }
    }

    private void TryPromoteToConnected()
    {
        lock (_sync)
        {
            if (_state != PeerTransportState.Connecting || !_dtlsVerified ||
                _control is not { IsOpened: true } || _pointer is not { IsOpened: true } || _screen is not { IsOpened: true } ||
                _clipboard is not { IsOpened: true })
            {
                return;
            }

            _connectTimeout?.Dispose();
            _connectTimeout = null;
        }

        Transition(PeerTransportState.Connected);
    }

    private void Fault(string code) => Shutdown(PeerTransportState.Faulted, code);

    private RTCDataChannel? SelectChannel(PeerChannel channel) => channel switch
    {
        PeerChannel.Control => _control,
        PeerChannel.PointerMotion => _pointer,
        PeerChannel.ScreenFrames => _screen,
        PeerChannel.Clipboard => _clipboard,
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };

    private void Shutdown(PeerTransportState terminal, string? faultCode)
    {
        RTCPeerConnection? peer;
        lock (_sync)
        {
            if (IsTerminal(_state))
            {
                return;
            }

            _state = terminal;
            FaultCode = faultCode;
            peer = _peer;
            _connectTimeout?.Dispose();
            _connectTimeout = null;
            _controlQueue?.Writer.TryComplete();
            _pointerQueue?.Writer.TryComplete();
            _screenQueue?.Writer.TryComplete();
            _clipboardQueue?.Writer.TryComplete();
        }

        StateChanged?.Invoke(this, terminal);
        try
        {
            peer?.close();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Transition(PeerTransportState next)
    {
        lock (_sync)
        {
            if (IsTerminal(_state) || _state == next)
            {
                return;
            }

            _state = next;
        }

        StateChanged?.Invoke(this, next);
    }

    private void RequireState(PeerTransportState expected)
    {
        if (_state != expected)
        {
            throw new PeerTransportException("invalid_state", $"Operação inválida no estado {_state}.");
        }
    }

    private static bool IsTerminal(PeerTransportState state) =>
        state is PeerTransportState.Stopped or PeerTransportState.Faulted;

    private static SessionDescription ToDescription(RTCSessionDescriptionInit init) =>
        new(init.type.ToString(), init.sdp, ExtractSdpFingerprint(init.sdp));

    private static RTCIceServer ToRtcIceServer(IceServer server) => new()
    {
        urls = string.Join(',', server.Urls.Select(url => url.OriginalString)),
        username = server.Username,
        credential = server.Credential,
    };

    private static bool IsSha256(string? algorithm) =>
        string.Equals(algorithm, "sha-256", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeFingerprint(string value) => value.Trim().ToUpperInvariant();

    private static string? TryNormalizeFingerprint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = NormalizeFingerprint(value);
        return Sha256Fingerprint().IsMatch(normalized) ? normalized : null;
    }

    private static string NormalizeFingerprintOrThrow(string value) =>
        TryNormalizeFingerprint(value)
        ?? throw new PeerTransportException("invalid_fingerprint", "Fingerprint DTLS SHA-256 inválida.");

    [GeneratedRegex(@"^a=fingerprint:(?<alg>\S+) (?<value>\S+)\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SdpFingerprintLine();

    [GeneratedRegex("^(?:[0-9A-F]{2}:){31}[0-9A-F]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Fingerprint();
}
