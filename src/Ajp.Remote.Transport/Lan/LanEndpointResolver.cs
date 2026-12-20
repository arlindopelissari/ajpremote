using System.Net;
using System.Net.Sockets;

namespace Ajp.Remote.Transport.Lan;

public interface ILanAddressAuthorizer
{
    bool IsAllowed(IPAddress address);
}

/// <summary>Safe default that denies publicly routable destinations.</summary>
public sealed class PrivateLanAddressAuthorizer : ILanAddressAuthorizer
{
    public bool IsAllowed(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 10 ||
                (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                (bytes[0] == 192 && bytes[1] == 168) ||
                (bytes[0] == 169 && bytes[1] == 254);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return address.IsIPv6LinkLocal || (bytes[0] & 0xFE) == 0xFC;
        }

        return false;
    }
}

public sealed class SystemLanEndpointResolver
{
    private const int MaximumHostLength = 253;
    private readonly ILanAddressAuthorizer _addressAuthorizer;

    public SystemLanEndpointResolver(ILanAddressAuthorizer? addressAuthorizer = null)
    {
        _addressAuthorizer = addressAuthorizer ?? new PrivateLanAddressAuthorizer();
    }

    public async ValueTask<IReadOnlyList<IPEndPoint>> ResolveAsync(
        string hostOrAddress,
        int port,
        CancellationToken cancellationToken)
    {
        ValidateHost(hostOrAddress);
        ValidatePort(port);

        IPAddress[] addresses = IPAddress.TryParse(hostOrAddress, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(hostOrAddress, cancellationToken).ConfigureAwait(false);

        var endpoints = addresses
            .Where(IsUsableAddress)
            .Distinct()
            .Select(address => new IPEndPoint(address, port))
            .ToArray();

        if (endpoints.Length == 0)
        {
            throw new LanConnectionException(
                LanConnectionFailure.AddressNotAuthorized,
                "O nome não resolveu para um endereço autorizado pela política LAN.");
        }

        return endpoints;
    }

    private bool IsUsableAddress(IPAddress address) =>
        !address.Equals(IPAddress.Any) &&
        !address.Equals(IPAddress.IPv6Any) &&
        !address.IsIPv6Multicast &&
        _addressAuthorizer.IsAllowed(address);

    private static void ValidateHost(string hostOrAddress)
    {
        if (string.IsNullOrWhiteSpace(hostOrAddress) ||
            hostOrAddress.Length > MaximumHostLength ||
            hostOrAddress.Any(char.IsWhiteSpace) ||
            (!IPAddress.TryParse(hostOrAddress, out _) && Uri.CheckHostName(hostOrAddress) == UriHostNameType.Unknown))
        {
            throw new ArgumentException("Informe um IPv4, IPv6 ou hostname válido.", nameof(hostOrAddress));
        }
    }

    internal static void ValidatePort(int port)
    {
        if (port is < IPEndPoint.MinPort or > IPEndPoint.MaxPort)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }
    }
}

public enum LanConnectionFailure
{
    AddressNotAuthorized,
    HostNotFound,
    ConnectionRefused,
    TimedOut,
    FirewallOrNetworkUnavailable,
    TlsAuthenticationFailed
}

public sealed class LanConnectionException : Exception
{
    public LanConnectionException(LanConnectionFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public LanConnectionFailure Failure { get; }
}
