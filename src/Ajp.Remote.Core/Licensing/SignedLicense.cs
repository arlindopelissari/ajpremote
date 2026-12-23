using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ajp.Remote.Core.Licensing;

/// <summary>License as the server sent it: the JSON content and its ECDSA P-256 signature, both in base64url.</summary>
public sealed record SignedLicense(string Payload, string Signature);

public enum LicenseStatus
{
    /// <summary>The account has no subscription.</summary>
    Free,
    /// <summary>Paid, and this PC holds one of the seats.</summary>
    Active,
    /// <summary>The subscription ended.</summary>
    Expired,
    /// <summary>Paid, but every seat is taken by other PCs.</summary>
    DeviceLimit,
}

/// <summary>Content of a license whose signature was checked.</summary>
public sealed record LicenseContent(
    string DeviceId,
    LicenseStatus Status,
    string? Plan,
    int DeviceLimit,
    int DevicesInUse,
    DateTimeOffset LicenseExpiresAt,
    DateTimeOffset IssuedAt,
    TimeSpan RefreshAfter,
    DateTimeOffset GraceUntil)
{
    /// <summary>
    /// Paid use is allowed only while the subscription lasts and the last answer of the server is recent enough.
    /// <paramref name="effectiveNow"/> comes from <see cref="LicenseClock"/>, so setting the clock back does not help.
    /// </summary>
    public bool IsPaidAt(DateTimeOffset effectiveNow) =>
        Status == LicenseStatus.Active && effectiveNow < LicenseExpiresAt && effectiveNow < GraceUntil;

    /// <summary>Time to ask the server again. An old answer is still used while the server is not reachable.</summary>
    public bool NeedsRefreshAt(DateTimeOffset effectiveNow) => effectiveNow >= IssuedAt + RefreshAfter;
}

/// <summary>
/// Checks licenses with the public key built into the app. The server decides the license; this only confirms that
/// the server signed it, for this PC.
/// </summary>
public sealed class LicenseVerifier : IDisposable
{
    private const int MaximumPayloadBytes = 2_048;
    private readonly ECDsa _key;

    /// <param name="publicKey">The server's P-256 public key (SubjectPublicKeyInfo).</param>
    public LicenseVerifier(ReadOnlySpan<byte> publicKey)
    {
        _key = ECDsa.Create();
        try
        {
            _key.ImportSubjectPublicKeyInfo(publicKey, out _);
            if (_key.KeySize != 256)
            {
                throw new ArgumentException("A chave de licença deve ser P-256.", nameof(publicKey));
            }
        }
        catch
        {
            _key.Dispose();
            throw;
        }
    }

    /// <summary>Returns null unless the signature is valid, the content is well formed and it was issued to <paramref name="deviceId"/>.</summary>
    public LicenseContent? Read(SignedLicense? license, string? deviceId)
    {
        if (license is null || deviceId is null ||
            !TryDecode(license.Payload, out var payload) || payload.Length > MaximumPayloadBytes ||
            !TryDecode(license.Signature, out var signature) || signature.Length != 64 ||
            !_key.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
        {
            return null;
        }

        var content = Parse(payload);
        return content?.DeviceId == deviceId ? content : null;
    }

    public void Dispose() => _key.Dispose();

    private static LicenseContent? Parse(byte[] payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() != 1 ||
                Text(root, "kind") != "desklume-license" ||
                Text(root, "deviceId") is not { Length: 12 } deviceId || !deviceId.All(char.IsAsciiDigit))
            {
                return null;
            }

            LicenseStatus? status = Text(root, "status") switch
            {
                "free" => LicenseStatus.Free,
                "active" => LicenseStatus.Active,
                "expired" => LicenseStatus.Expired,
                "device_limit" => LicenseStatus.DeviceLimit,
                _ => null,
            };
            var plan = root.TryGetProperty("plan", out var planValue) && planValue.ValueKind == JsonValueKind.String ? planValue.GetString() : null;
            var refresh = Number(root, "refreshAfterSeconds");
            if (status is null || refresh is < 60 or > 7 * 86_400)
            {
                return null;
            }

            return new LicenseContent(
                deviceId,
                status.Value,
                plan,
                (int)Math.Clamp(Number(root, "deviceLimit"), 0, 10_000),
                (int)Math.Clamp(Number(root, "devicesInUse"), 0, 10_000),
                Moment(root, "licenseExpiresAt"),
                Moment(root, "issuedAt"),
                TimeSpan.FromSeconds(refresh),
                Moment(root, "graceUntil"));
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException or ArgumentOutOfRangeException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long Number(JsonElement root, string name) => root.GetProperty(name).GetInt64();

    /// <summary>A moment between years 2000 and 2200, or 0 (no subscription); anything else makes the license invalid.</summary>
    private static DateTimeOffset Moment(JsonElement root, string name) => Number(root, name) is var value && (value == 0 || value is >= 946_684_800 and <= 7_258_118_400)
        ? DateTimeOffset.FromUnixTimeSeconds(value)
        : throw new FormatException("Data fora do intervalo.");

    private static bool TryDecode(string? text, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(text) || text.Length > 4_096 || !text.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            return false;
        }

        var padded = new StringBuilder(text.Replace('-', '+').Replace('_', '/'));
        padded.Append('=', (4 - (padded.Length % 4)) % 4);
        try
        {
            bytes = Convert.FromBase64String(padded.ToString());
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>
/// The time used to judge a license: the latest moment already seen, so setting the Windows clock back does not extend
/// a license. A fresh answer of the server corrects a clock that ran ahead.
/// </summary>
public static class LicenseClock
{
    private static readonly TimeSpan TrustedDrift = TimeSpan.FromDays(1);

    public static DateTimeOffset Effective(DateTimeOffset localNow, DateTimeOffset highestSeen) =>
        localNow > highestSeen ? localNow : highestSeen;

    /// <summary>The new highest time after the server answered at <paramref name="issuedAt"/>.</summary>
    public static DateTimeOffset AfterServerAnswer(DateTimeOffset localNow, DateTimeOffset issuedAt) =>
        localNow > issuedAt && localNow - issuedAt < TrustedDrift ? localNow : issuedAt;
}
