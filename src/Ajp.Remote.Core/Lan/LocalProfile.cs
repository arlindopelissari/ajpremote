using System.Text.Json;
using Ajp.Remote.Transport.Lan;
using Ajp.Remote.Transport.Wan;

namespace Ajp.Remote.Core.Lan;

/// <summary>A PC whose key the user already verified. Incoming requests need a separate permission.</summary>
public sealed record LanContact(string Name, string Host, int Port, string Fingerprint, bool MayRequestAccess)
{
    public bool IsInternet => RemoteId.IsValid(Host);

    public CertificateFingerprint ParseFingerprint() => CertificateFingerprint.Parse(Fingerprint);
}

/// <summary>How the remote screen fits the viewer window.</summary>
public enum ViewerScaling
{
    /// <summary>Whole screen visible, proportions kept.</summary>
    Fit,
    /// <summary>One remote pixel per local pixel, with scroll bars when larger.</summary>
    Original,
    /// <summary>Fills the window, proportions not kept.</summary>
    Stretch,
}

/// <summary>User choices that do not affect identity or security of the connection.</summary>
public sealed record AppPreferences(
    ViewerScaling Scaling = ViewerScaling.Fit,
    bool StartViewerFullScreen = false,
    bool SoundOnRequest = true,
    int IdleMinutes = 0,
    bool LockOnSessionEnd = false)
{
    public static readonly AppPreferences Default = new();

    /// <summary>Choices offered for ending an incoming session without commands; 0 means never.</summary>
    public static IReadOnlyList<int> IdleChoices { get; } = [0, 5, 10, 15, 30, 60];

    public bool IsValid => Enum.IsDefined(Scaling) && IdleChoices.Contains(IdleMinutes);
}

/// <summary>
/// Sign-in of this PC to a DeskLume account. The token only works together with this PC's key; the license is kept
/// signed, as the server sent it, and is checked again every time it is read.
/// </summary>
public sealed record AccountLink(string Email, string DeviceId, string Token, string LicensePayload, string LicenseSignature, long HighestSeenUnixSeconds)
{
    public bool IsValid =>
        Email is { Length: >= 3 and <= 254 } && Email.Contains('@', StringComparison.Ordinal) && !Email.Any(char.IsControl) &&
        RemoteId.IsValid(DeviceId) &&
        Token is { Length: 64 } && Token.All(char.IsAsciiHexDigitLower) &&
        LicensePayload is { Length: > 0 and <= 4_096 } && LicenseSignature is { Length: > 0 and <= 200 } &&
        HighestSeenUnixSeconds >= 0;
}

/// <summary>
/// Local identity and contacts. It contains a private key: it must stay in memory, or be stored
/// only when the user opts in and only encrypted for the current Windows user.
/// </summary>
public sealed record LocalProfile(
    byte[] PrivateKey,
    string DisplayName,
    string Organization,
    int Port,
    IReadOnlyList<LanContact> Contacts,
    bool UseInternet = true,
    AppPreferences? Preferences = null,
    AccountLink? Account = null)
{
    /// <summary>Older profiles have no preferences; invalid stored values fall back to the defaults.</summary>
    public AppPreferences EffectivePreferences => Preferences is { IsValid: true } preferences ? preferences : AppPreferences.Default;

    public const int MaximumContacts = 200;

    public byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(this);

    /// <summary>Returns null when the content is not a valid profile.</summary>
    public static LocalProfile? Deserialize(ReadOnlySpan<byte> data)
    {
        try
        {
            var profile = JsonSerializer.Deserialize<LocalProfile>(data);
            if (profile is not { PrivateKey.Length: > 0, DisplayName: not null, Organization: not null, Contacts: not null } ||
                profile.Port is < 1024 or > 65535 || profile.Contacts.Count > MaximumContacts ||
                profile.Contacts.Any(contact => contact is not { Name.Length: > 0, Host.Length: > 0, Port: >= 1024 and <= 65535, Fingerprint: not null }))
            {
                return null;
            }

            foreach (var contact in profile.Contacts)
            {
                contact.ParseFingerprint();
            }

            // A damaged sign-in only signs this PC out; the identity and contacts stay.
            return profile.Account is { IsValid: false } ? profile with { Account = null } : profile;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Adds or updates by key. Connecting to a PC never grants it permission to request access here.</summary>
    public LocalProfile WithContact(LanAccessCode code, bool grantIncoming)
    {
        ArgumentNullException.ThrowIfNull(code);
        return WithContact(code.Name, code.Host, code.Port, code.Fingerprint, grantIncoming);
    }

    /// <summary>Remembers the key behind an internet ID, so a different key for the same ID is refused later.</summary>
    public LocalProfile WithRemoteContact(string id, CertificateFingerprint key) =>
        WithContact(Contacts.FirstOrDefault(contact => contact.Host == id)?.Name ?? RemoteId.Format(id), id, Port, key, grantIncoming: false);

    private LocalProfile WithContact(string name, string host, int port, CertificateFingerprint key, bool grantIncoming)
    {
        var fingerprint = key.ToString();
        var existing = Contacts.FirstOrDefault(contact => contact.Fingerprint == fingerprint);
        var updated = new LanContact(name, host, port, fingerprint, grantIncoming || existing?.MayRequestAccess == true);
        return this with
        {
            Contacts = [updated, .. Contacts.Where(contact => contact.Fingerprint != fingerprint).Take(MaximumContacts - 1)]
        };
    }
}
