using System.Text.Json;
using Ajp.Remote.Protocol;

namespace Ajp.Remote.Transport.Lan;

public sealed record LanIdentityClaim(
    LanPeerRole Role,
    string SubjectId,
    string DisplayName,
    string Organization,
    string CertificateFingerprint)
{
    internal void Validate(CertificateFingerprint authenticatedFingerprint, LanPeerRole requiredRole)
    {
        ArgumentNullException.ThrowIfNull(authenticatedFingerprint);
        if (Role != requiredRole ||
            string.IsNullOrWhiteSpace(SubjectId) || SubjectId.Length > 200 ||
            string.IsNullOrWhiteSpace(DisplayName) || DisplayName.Length > 100 ||
            string.IsNullOrWhiteSpace(Organization) || Organization.Length > 100 ||
            SubjectId.Any(char.IsControl) || DisplayName.Any(char.IsControl) || Organization.Any(char.IsControl))
        {
            throw new LanPairingException("A identidade LAN declarada é inválida.");
        }

        CertificateFingerprint claimed;
        try
        {
            claimed = global::Ajp.Remote.Transport.Lan.CertificateFingerprint.Parse(CertificateFingerprint);
        }
        catch (FormatException exception)
        {
            throw new LanPairingException("A fingerprint declarada é inválida.", exception);
        }

        if (!claimed.Equals(authenticatedFingerprint))
        {
            throw new LanPairingException("A identidade declarada não corresponde ao certificado TLS autenticado.");
        }
    }
}

public sealed class VerifiedLanPeerIdentity
{
    internal VerifiedLanPeerIdentity(LanIdentityClaim claim, CertificateFingerprint fingerprint)
    {
        Role = claim.Role;
        SubjectId = claim.SubjectId;
        DisplayName = claim.DisplayName;
        Organization = claim.Organization;
        Fingerprint = fingerprint;
    }

    public LanPeerRole Role { get; }

    public string SubjectId { get; }

    public string DisplayName { get; }

    public string Organization { get; }

    public CertificateFingerprint Fingerprint { get; }
}

public interface ILanPairingApproval
{
    ValueTask<bool> ConfirmPeerAsync(
        LanIdentityClaim peerClaim,
        CertificateFingerprint authenticatedFingerprint,
        CancellationToken cancellationToken);
}

public static class LanPairingHandshake
{
    private const int PairingVersion = 1;
    private const int MaximumPairingFrameBytes = 8 * 1024;
    private static readonly TimeSpan PairingTimeout = TimeSpan.FromSeconds(30);

    public static async ValueTask<VerifiedLanPeerIdentity> AcceptOperatorAsync(
        LanAuthenticatedConnection connection,
        LanIdentityClaim clientIdentity,
        ILanPairingApproval localApproval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(clientIdentity);
        ArgumentNullException.ThrowIfNull(localApproval);
        clientIdentity.Validate(connection.LocalFingerprint, LanPeerRole.Client);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(PairingTimeout);
        var pairingCancellation = timeoutSource.Token;

        var request = await LanFrameProtocol.ReadJsonAsync<PairingRequest>(
            connection.Stream,
            MaximumPairingFrameBytes,
            pairingCancellation).ConfigureAwait(false);
        if (request.Version != PairingVersion || request.Nonce == Guid.Empty)
        {
            throw new LanPairingException("Versão ou nonce de pareamento inválido.");
        }

        request.Identity.Validate(connection.PeerFingerprint, LanPeerRole.Operator);
        var accepted = await localApproval.ConfirmPeerAsync(
            request.Identity,
            connection.PeerFingerprint,
            pairingCancellation).ConfigureAwait(false);
        var response = new PairingResponse(
            PairingVersion,
            request.Nonce,
            accepted,
            accepted ? null : "pairing_rejected",
            clientIdentity);
        await LanFrameProtocol.WriteJsonAsync(
            connection.Stream,
            response,
            MaximumPairingFrameBytes,
            pairingCancellation).ConfigureAwait(false);
        if (!accepted)
        {
            throw new LanPairingRejectedException("O pareamento foi rejeitado localmente.");
        }

        return new VerifiedLanPeerIdentity(request.Identity, connection.PeerFingerprint);
    }

    public static async ValueTask<VerifiedLanPeerIdentity> PairWithClientAsync(
        LanAuthenticatedConnection connection,
        LanIdentityClaim operatorIdentity,
        ILanPairingApproval localApproval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(operatorIdentity);
        ArgumentNullException.ThrowIfNull(localApproval);
        operatorIdentity.Validate(connection.LocalFingerprint, LanPeerRole.Operator);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(PairingTimeout);
        var pairingCancellation = timeoutSource.Token;

        var nonce = Guid.NewGuid();
        await LanFrameProtocol.WriteJsonAsync(
            connection.Stream,
            new PairingRequest(PairingVersion, nonce, operatorIdentity),
            MaximumPairingFrameBytes,
            pairingCancellation).ConfigureAwait(false);
        var response = await LanFrameProtocol.ReadJsonAsync<PairingResponse>(
            connection.Stream,
            MaximumPairingFrameBytes,
            pairingCancellation).ConfigureAwait(false);
        if (response.Version != PairingVersion || response.Nonce != nonce || !response.Accepted)
        {
            throw new LanPairingRejectedException("O cliente rejeitou ou não confirmou o pareamento.");
        }

        response.Identity.Validate(connection.PeerFingerprint, LanPeerRole.Client);
        if (!await localApproval.ConfirmPeerAsync(
                response.Identity,
                connection.PeerFingerprint,
                pairingCancellation).ConfigureAwait(false))
        {
            throw new LanPairingRejectedException("A identidade do cliente foi rejeitada localmente.");
        }

        return new VerifiedLanPeerIdentity(response.Identity, connection.PeerFingerprint);
    }

    private sealed record PairingRequest(int Version, Guid Nonce, LanIdentityClaim Identity);

    private sealed record PairingResponse(
        int Version,
        Guid Nonce,
        bool Accepted,
        string? ReasonCode,
        LanIdentityClaim Identity);
}

public class LanPairingException : Exception
{
    public LanPairingException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class LanPairingRejectedException : LanPairingException
{
    public LanPairingRejectedException(string message)
        : base(message)
    {
    }
}

internal static class LanFrameProtocol
{
    public static async ValueTask<T> ReadJsonAsync<T>(
        Stream stream,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 || length > maximumBytes)
        {
            throw new InvalidDataException("O tamanho do frame LAN é inválido.");
        }

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<T>(payload, ProtocolJson.Options)
                ?? throw new InvalidDataException("O frame LAN não contém um objeto válido.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("O frame LAN contém JSON inválido.", exception);
        }
    }

    public static async ValueTask WriteJsonAsync<T>(
        Stream stream,
        T value,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, ProtocolJson.Options);
        if (payload.Length is <= 0 || payload.Length > maximumBytes)
        {
            throw new InvalidDataException("O frame LAN excede o limite permitido.");
        }

        var header = new byte[sizeof(int)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
