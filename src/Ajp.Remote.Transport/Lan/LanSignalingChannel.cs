using Ajp.Remote.Protocol;

namespace Ajp.Remote.Transport.Lan;

public sealed class LanSignalingChannel : IAsyncDisposable
{
    private const int MaximumMessagesPerSession = 65_536;
    private readonly Stream _stream;
    private Guid _sessionId;
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly HashSet<Guid> _recentMessageIds = [];

    private LanSignalingChannel(LanAuthenticatedConnection connection, Guid sessionId)
    {
        _stream = connection.Stream;
        IsInternet = connection.IsInternet;
        _sessionId = sessionId;
    }

    /// <summary>Whether this session may use public ICE servers.</summary>
    public bool IsInternet { get; }

    /// <summary>Session bound to this channel; empty until the first request is received.</summary>
    public Guid SessionId => _sessionId;

    public static LanSignalingChannel CreateAfterPairing(
        LanAuthenticatedConnection connection,
        VerifiedLanPeerIdentity verifiedPeer,
        Guid sessionId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(verifiedPeer);
        if (!verifiedPeer.Fingerprint.Equals(connection.PeerFingerprint))
        {
            throw new LanPairingException("A identidade aprovada não pertence a esta conexão TLS.");
        }

        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("A sessão LAN deve possuir UUID não vazio.", nameof(sessionId));
        }

        return new LanSignalingChannel(connection, sessionId);
    }

    /// <summary>
    /// Client side: the session identifier is chosen by the operator and bound from the first
    /// received envelope, which must be a <see cref="SignalingMessageType.Request"/>.
    /// </summary>
    public static LanSignalingChannel CreateForIncomingSession(
        LanAuthenticatedConnection connection,
        VerifiedLanPeerIdentity verifiedPeer)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(verifiedPeer);
        if (!verifiedPeer.Fingerprint.Equals(connection.PeerFingerprint))
        {
            throw new LanPairingException("A identidade aprovada não pertence a esta conexão TLS.");
        }

        return new LanSignalingChannel(connection, Guid.Empty);
    }

    public async ValueTask SendAsync(SignalingEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (_sessionId == Guid.Empty || envelope.SessionId != _sessionId)
        {
            throw new ProtocolValidationException("session_mismatch", "A mensagem não pertence à sessão TLS autenticada.");
        }

        SignalingEnvelopeValidator.Validate(envelope);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LanFrameProtocol.WriteJsonAsync(
                _stream,
                envelope,
                ProtocolConstants.MaximumEnvelopeBytes,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask<SignalingEnvelope> ReceiveAsync(CancellationToken cancellationToken)
    {
        await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var envelope = await LanFrameProtocol.ReadJsonAsync<SignalingEnvelope>(
                _stream,
                ProtocolConstants.MaximumEnvelopeBytes,
                cancellationToken).ConfigureAwait(false);
            SignalingEnvelopeValidator.Validate(envelope);
            if (_sessionId == Guid.Empty)
            {
                if (envelope.Type != SignalingMessageType.Request)
                {
                    throw new ProtocolValidationException("unexpected_message", "A primeira mensagem da sessão deve ser um pedido.");
                }

                _sessionId = envelope.SessionId;
            }

            if (envelope.SessionId != _sessionId)
            {
                throw new ProtocolValidationException("session_mismatch", "A mensagem não pertence à sessão TLS autenticada.");
            }

            if (_recentMessageIds.Count >= MaximumMessagesPerSession)
            {
                throw new ProtocolValidationException("session_message_limit", "A sessão excedeu o limite de mensagens.");
            }

            if (!_recentMessageIds.Add(envelope.MessageId))
            {
                throw new ProtocolValidationException("replayed_message", "A mensagem já foi recebida nesta sessão.");
            }

            return envelope;
        }
        finally
        {
            _readGate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        _readGate.Dispose();
        _writeGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
