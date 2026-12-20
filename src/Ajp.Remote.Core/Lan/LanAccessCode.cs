using System.Net;
using System.Net.Sockets;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Core.Lan;

/// <summary>
/// Copyable code with everything needed to reach and verify a PC:
/// ajpremote://host:port/sha256?name=PC. It is an address plus a public key fingerprint, not a
/// credential, but it must be received over a trusted channel because it defines who is trusted.
/// </summary>
public sealed record LanAccessCode(string Name, string Host, int Port, CertificateFingerprint Fingerprint)
{
    public const string Scheme = "ajpremote";
    private const int MaximumLength = 1024;

    public override string ToString()
    {
        var host = IPAddress.TryParse(Host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{Host}]"
            : Host;
        var fingerprint = Fingerprint.ToString().Replace(":", string.Empty, StringComparison.Ordinal);
        return $"{Scheme}://{host}:{Port}/{fingerprint}?name={Uri.EscapeDataString(Name)}";
    }

    public static bool TryParse(string? value, out LanAccessCode? code)
    {
        code = null;
        // Messaging apps may wrap the code: whitespace is never part of it.
        var compact = value is null ? string.Empty : string.Concat(value.Where(character => !char.IsWhiteSpace(character)));
        if (compact.Length is 0 or > MaximumLength ||
            !Uri.TryCreate(compact, UriKind.Absolute, out var uri) ||
            uri.Scheme != Scheme || uri.Port is < 1024 or > 65535 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
        {
            return false;
        }

        const string namePrefix = "?name=";
        if (!uri.Query.StartsWith(namePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var name = Uri.UnescapeDataString(uri.Query[namePrefix.Length..]).Trim();
        var host = uri.Host.Trim('[', ']');
        if (name.Length is 0 or > 100 || name.Any(char.IsControl) || host.Length == 0)
        {
            return false;
        }

        try
        {
            code = new LanAccessCode(name, host, uri.Port, CertificateFingerprint.Parse(uri.AbsolutePath.Trim('/')));
            return true;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return false;
        }
    }
}
