using System.Net;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Transport.WebRtc;

/// <summary>
/// Offline-LAN candidate filter: only UDP host candidates with an IP literal authorized by the
/// LAN address policy. mDNS (.local) names, server-reflexive and relay candidates are rejected,
/// so no name resolution or external endpoint is ever needed.
/// </summary>
public sealed class IceCandidatePolicy
{
    private readonly ILanAddressAuthorizer _addressAuthorizer;

    public IceCandidatePolicy(ILanAddressAuthorizer? addressAuthorizer = null)
    {
        _addressAuthorizer = addressAuthorizer ?? new PrivateLanAddressAuthorizer();
    }

    public bool IsAllowedForLan(string? candidate)
    {
        if (!TryParse(candidate, out var parsed))
        {
            return false;
        }

        return parsed.Protocol.Equals("udp", StringComparison.OrdinalIgnoreCase) &&
            parsed.Type.Equals("host", StringComparison.OrdinalIgnoreCase) &&
            IPAddress.TryParse(parsed.Address, out var address) &&
            !address.Equals(IPAddress.Any) &&
            !address.Equals(IPAddress.IPv6Any) &&
            _addressAuthorizer.IsAllowed(address);
    }

    internal static bool TryParse(string? candidate, out ParsedCandidate parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > Protocol.ProtocolConstants.MaximumIceCandidateCharacters)
        {
            return false;
        }

        var value = candidate.Trim();
        if (value.StartsWith("a=", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        if (value.StartsWith("candidate:", StringComparison.OrdinalIgnoreCase))
        {
            value = value["candidate:".Length..];
        }

        // foundation component transport priority address port "typ" type ...
        var tokens = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 8 ||
            !tokens[6].Equals("typ", StringComparison.OrdinalIgnoreCase) ||
            !ushort.TryParse(tokens[5], out var port) || port == 0)
        {
            return false;
        }

        parsed = new ParsedCandidate(tokens[2], tokens[4], port, tokens[7]);
        return true;
    }

    internal readonly record struct ParsedCandidate(string Protocol, string Address, ushort Port, string Type);
}
