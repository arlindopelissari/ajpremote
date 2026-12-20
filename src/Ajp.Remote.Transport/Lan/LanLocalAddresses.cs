using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Ajp.Remote.Transport.Lan;

/// <summary>
/// Explicit bind addresses for the opt-in LAN listener: only local unicast addresses of active
/// interfaces that the LAN policy allows. Never returns wildcard (Any) addresses.
/// </summary>
public static class LanLocalAddresses
{
    public const int MaximumBindAddresses = 16;

    public static IReadOnlyList<IPAddress> GetBindableAddresses(ILanAddressAuthorizer? addressAuthorizer = null)
    {
        var candidates = new List<IPAddress>();
        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.OperationalStatus != OperationalStatus.Up ||
                networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            candidates.AddRange(networkInterface.GetIPProperties().UnicastAddresses.Select(unicast => unicast.Address));
        }

        return Select(candidates, addressAuthorizer ?? new PrivateLanAddressAuthorizer());
    }

    /// <summary>
    /// Address to show and share: prefers an interface with an IPv4 default gateway (the real LAN, not
    /// Hyper-V, WSL or VPN adapters). Null when no LAN address is available.
    /// </summary>
    public static IPAddress? GetPreferredAddress(ILanAddressAuthorizer? addressAuthorizer = null)
    {
        var authorizer = addressAuthorizer ?? new PrivateLanAddressAuthorizer();
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.OperationalStatus == OperationalStatus.Up && item.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(item => item.GetIPProperties())
            .OrderByDescending(properties => properties.GatewayAddresses.Any(gateway =>
                gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any)))
            .SelectMany(properties => properties.UnicastAddresses.Select(unicast => unicast.Address))
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && authorizer.IsAllowed(address));
    }

    /// <summary>
    /// Filters candidates to policy-allowed, non-wildcard, non-link-local-IPv6 addresses, IPv4 first,
    /// and always appends IPv4 loopback (local tests on the same PC).
    /// </summary>
    internal static IReadOnlyList<IPAddress> Select(IEnumerable<IPAddress> candidates, ILanAddressAuthorizer addressAuthorizer)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(addressAuthorizer);
        var selected = candidates
            .Where(address =>
                !IPAddress.IsLoopback(address) &&
                !address.Equals(IPAddress.Any) &&
                !address.Equals(IPAddress.IPv6Any) &&
                !address.IsIPv6Multicast &&
                // Link-local IPv6 needs a scope id per interface; not offered in this version.
                !address.IsIPv6LinkLocal &&
                address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 &&
                addressAuthorizer.IsAllowed(address))
            .Distinct()
            .OrderBy(address => address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .Take(MaximumBindAddresses - 1)
            .ToList();
        selected.Add(IPAddress.Loopback);
        return selected;
    }
}

/// <summary>
/// Pairing approval for a fingerprint that the local user already entered after comparing it over
/// a trusted channel: approves only that exact authenticated key.
/// </summary>
public sealed class PinnedPeerApproval : ILanPairingApproval
{
    private readonly CertificateFingerprint _expected;

    public PinnedPeerApproval(CertificateFingerprint expected)
    {
        _expected = expected ?? throw new ArgumentNullException(nameof(expected));
    }

    public ValueTask<bool> ConfirmPeerAsync(
        LanIdentityClaim peerClaim,
        CertificateFingerprint authenticatedFingerprint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peerClaim);
        ArgumentNullException.ThrowIfNull(authenticatedFingerprint);
        return ValueTask.FromResult(authenticatedFingerprint.Equals(_expected));
    }
}

/// <summary>Pairing approval for several trusted keys: approves only keys still trusted by the local user.</summary>
public sealed class TrustedPeerApproval : ILanPairingApproval
{
    private readonly ProcessCertificatePinAuthorizer _pins;
    private readonly LanPeerRole _role;

    public TrustedPeerApproval(ProcessCertificatePinAuthorizer pins, LanPeerRole role)
    {
        _pins = pins ?? throw new ArgumentNullException(nameof(pins));
        _role = role;
    }

    public ValueTask<bool> ConfirmPeerAsync(
        LanIdentityClaim peerClaim,
        CertificateFingerprint authenticatedFingerprint,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(_pins.TryAuthorize(_role, authenticatedFingerprint));
}
