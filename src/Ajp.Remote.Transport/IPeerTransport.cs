using System.Threading.Channels;

namespace Ajp.Remote.Transport;

/// <summary>
/// Abstraction boundary for an authenticated WebRTC peer connection.
/// Signaling (offer, answer, ICE) travels over an already authenticated channel;
/// this boundary never authorizes capture or input by itself.
/// </summary>
public interface IPeerTransport : IAsyncDisposable
{
    PeerTransportState State { get; }

    /// <summary>SHA-256 fingerprint (AB:CD:...) of the local DTLS certificate, available after start.</summary>
    string? LocalDtlsFingerprintSha256 { get; }

    /// <summary>
    /// Fingerprint observed from the negotiated remote DTLS certificate. It must
    /// match the authenticated signaling value before a session becomes Connected.
    /// </summary>
    string? NegotiatedRemoteDtlsFingerprintSha256 { get; }

    /// <summary>Raised for each local ICE candidate allowed by the transport policy.</summary>
    event EventHandler<IceCandidate>? LocalIceCandidateGathered;

    event EventHandler<PeerTransportState>? StateChanged;

    /// <summary>Reliable, ordered messages (keys, buttons, control).</summary>
    ChannelReader<ReadOnlyMemory<byte>> ControlMessages { get; }

    /// <summary>Unordered, no-retransmit messages (pointer movement); oldest are dropped under pressure.</summary>
    ChannelReader<ReadOnlyMemory<byte>> PointerMessages { get; }

    /// <summary>
    /// Reliable, ordered screen-frame chunks, received only by the offerer (technician).
    /// The answerer (assisted PC) is the only side allowed to send on this channel.
    /// </summary>
    ChannelReader<ReadOnlyMemory<byte>> ScreenMessages { get; }

    /// <summary>Reliable, ordered clipboard chunks in both directions; chunks beyond the queue are dropped.</summary>
    ChannelReader<ReadOnlyMemory<byte>> ClipboardMessages { get; }

    /// <summary>Answerer only: the viewer announced that it decodes H.264 screen frames.</summary>
    bool PeerAcceptsH264Screen => false;

    /// <summary>Bytes queued locally and not yet sent on <paramref name="channel"/>; used for backpressure.</summary>
    ulong GetBufferedAmount(PeerChannel channel);

    ValueTask StartAsync(PeerTransportOptions options, CancellationToken cancellationToken);

    /// <summary>Offerer side: creates the data channels and the local offer.</summary>
    ValueTask<SessionDescription> CreateOfferAsync(CancellationToken cancellationToken);

    /// <summary>Answerer side: valid only after a remote offer was applied.</summary>
    ValueTask<SessionDescription> CreateAnswerAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Applies a remote description received over authenticated signaling. The SDP fingerprint
    /// must equal <see cref="SessionDescription.DtlsFingerprintSha256"/>.
    /// </summary>
    ValueTask ApplyRemoteDescriptionAsync(
        SessionDescription description,
        CancellationToken cancellationToken);

    ValueTask AddRemoteIceCandidateAsync(
        IceCandidate candidate,
        CancellationToken cancellationToken);

    ValueTask SendAsync(PeerChannel channel, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);

    ValueTask StopAsync(CancellationToken cancellationToken);
}

public enum PeerTransportState
{
    Created,
    Starting,
    Connecting,
    Connected,
    Stopped,
    Faulted
}

public enum PeerChannel
{
    Control,
    PointerMotion,
    ScreenFrames,
    Clipboard
}

public sealed record PeerTransportOptions(
    string SessionId,
    bool IsLanOnly,
    IReadOnlyList<IceServer> IceServers)
{
    public const int DefaultMaximumMessageBytes = 16 * 1024;
    public const int DefaultControlQueueCapacity = 256;
    public const int DefaultPointerQueueCapacity = 64;
    public const int DefaultScreenQueueCapacity = 1024;
    public const int DefaultClipboardQueueCapacity = 64;

    public int MaximumMessageBytes { get; init; } = DefaultMaximumMessageBytes;

    public int ControlQueueCapacity { get; init; } = DefaultControlQueueCapacity;

    public int PointerQueueCapacity { get; init; } = DefaultPointerQueueCapacity;

    public int ScreenQueueCapacity { get; init; } = DefaultScreenQueueCapacity;

    public int ClipboardQueueCapacity { get; init; } = DefaultClipboardQueueCapacity;

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Offerer (viewer) only: announces on the screen channel that H.264 frames can be decoded here. Versions that
    /// predate it ignore the announcement and keep sending JPEG.
    /// </summary>
    public bool OffersH264Screen { get; init; }

    public static PeerTransportOptions ForOfflineLan(string sessionId) =>
        new(sessionId, IsLanOnly: true, Array.Empty<IceServer>());

    /// <summary>Direct connection through NAT. STUN only reveals each side its own public address.</summary>
    public static PeerTransportOptions ForInternet(string sessionId) =>
        new(sessionId, IsLanOnly: false, [new IceServer([new Uri("stun:stun.cloudflare.com:3478")], null, null)]);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(SessionId) || SessionId.Length > 64)
        {
            throw new ArgumentException("A sessão do transporte é inválida.", nameof(SessionId));
        }

        ArgumentNullException.ThrowIfNull(IceServers);
        if (IsLanOnly && IceServers.Count != 0)
        {
            throw new ArgumentException("O modo LAN não pode configurar STUN/TURN.", nameof(IceServers));
        }

        if (MaximumMessageBytes is < 1 or > 64 * 1024 ||
            ControlQueueCapacity is < 1 or > 4096 ||
            PointerQueueCapacity is < 1 or > 4096 ||
            ScreenQueueCapacity is < 1 or > 4096 ||
            ClipboardQueueCapacity is < 1 or > 4096)
        {
            throw new ArgumentException("Limites de mensagem ou fila fora do intervalo permitido.");
        }

        if (ConnectTimeout < TimeSpan.FromSeconds(1) || ConnectTimeout > TimeSpan.FromMinutes(2))
        {
            throw new ArgumentException("O timeout de conexão deve estar entre 1 segundo e 2 minutos.", nameof(ConnectTimeout));
        }
    }
}

public sealed record IceServer(IReadOnlyList<Uri> Urls, string? Username, string? Credential);

public sealed record SessionDescription(string Type, string Sdp, string DtlsFingerprintSha256);

public sealed record IceCandidate(string Candidate, string? SdpMid, ushort? SdpMLineIndex);

public sealed class PeerTransportException : Exception
{
    public PeerTransportException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; }
}
