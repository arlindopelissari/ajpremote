using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Ajp.Remote.Transport.Lan;

public enum LanPeerRole
{
    Client,
    Operator
}

/// <summary>SHA-256 fingerprint of SubjectPublicKeyInfo.</summary>
public sealed class CertificateFingerprint : IEquatable<CertificateFingerprint>
{
    public const int Sha256Length = 32;
    private readonly byte[] _value;

    private CertificateFingerprint(ReadOnlySpan<byte> value)
    {
        _value = value.ToArray();
    }

    public static CertificateFingerprint FromCertificate(X509Certificate certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        using var loaded = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using AsymmetricAlgorithm? publicKey = loaded.GetECDsaPublicKey() ?? (AsymmetricAlgorithm?)loaded.GetRSAPublicKey();
        if (publicKey is null)
        {
            throw new CryptographicException("O algoritmo da chave do certificado não é suportado.");
        }

        return new CertificateFingerprint(SHA256.HashData(publicKey.ExportSubjectPublicKeyInfo()));
    }

    public static CertificateFingerprint Parse(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var compact = value.Replace(":", string.Empty, StringComparison.Ordinal);
        if (compact.Length != Sha256Length * 2)
        {
            throw new FormatException("A fingerprint SHA-256 deve possuir 32 bytes.");
        }

        var bytes = new byte[Sha256Length];
        for (var index = 0; index < bytes.Length; index++)
        {
            if (!byte.TryParse(
                    compact.AsSpan(index * 2, 2),
                    NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture,
                    out bytes[index]))
            {
                throw new FormatException("A fingerprint SHA-256 contém caracteres inválidos.");
            }
        }

        return new CertificateFingerprint(bytes);
    }

    public bool Equals(CertificateFingerprint? other) =>
        other is not null && CryptographicOperations.FixedTimeEquals(_value, other._value);

    public override bool Equals(object? obj) => Equals(obj as CertificateFingerprint);

    public override int GetHashCode() => BitConverter.ToInt32(_value, 0);

    public override string ToString() => string.Join(
        ':',
        _value.Select(value => value.ToString("X2", CultureInfo.InvariantCulture)));
}

public interface ICertificatePinAuthorizer
{
    bool TryAuthorize(LanPeerRole role, CertificateFingerprint fingerprint);
}

/// <summary>
/// Process-local pins. Calling code must stage a fingerprint only after comparison
/// over a trusted channel. Persistent storage is intentionally outside this type.
/// </summary>
public sealed class ProcessCertificatePinAuthorizer : ICertificatePinAuthorizer
{
    private readonly ConcurrentDictionary<(LanPeerRole Role, string Fingerprint), byte> _trusted = new();
    private readonly ConcurrentDictionary<(LanPeerRole Role, string Fingerprint), byte> _oneTime = new();

    public void AuthorizeOnce(LanPeerRole role, CertificateFingerprint fingerprint)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        _oneTime.TryAdd((role, fingerprint.ToString()), 0);
    }

    public void TrustForProcessLifetime(LanPeerRole role, CertificateFingerprint fingerprint)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        _trusted.TryAdd((role, fingerprint.ToString()), 0);
    }

    public void Revoke(LanPeerRole role, CertificateFingerprint fingerprint)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        var key = (role, fingerprint.ToString());
        _trusted.TryRemove(key, out _);
        _oneTime.TryRemove(key, out _);
    }

    public bool TryAuthorize(LanPeerRole role, CertificateFingerprint fingerprint)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        var key = (role, fingerprint.ToString());
        return _trusted.ContainsKey(key) || _oneTime.TryRemove(key, out _);
    }
}

public sealed class LanLocalIdentity : IDisposable
{
    private LanLocalIdentity(X509Certificate2 certificate)
    {
        Certificate = certificate;
        Fingerprint = CertificateFingerprint.FromCertificate(certificate);
    }

    public X509Certificate2 Certificate { get; }

    public CertificateFingerprint Fingerprint { get; }

    public static LanLocalIdentity CreateTemporary(string identityLabel, TimeProvider? timeProvider = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Create(identityLabel, key, timeProvider);
    }

    /// <summary>New P-256 private key (PKCS#8). The caller owns and protects these bytes.</summary>
    public static byte[] GeneratePrivateKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportPkcs8PrivateKey();
    }

    /// <summary>Same key, same fingerprint: only the short-lived certificate is new.</summary>
    public static LanLocalIdentity CreateFromPrivateKey(string identityLabel, ReadOnlySpan<byte> pkcs8PrivateKey, TimeProvider? timeProvider = null)
    {
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8PrivateKey, out _);
        if (key.KeySize != 256)
        {
            throw new CryptographicException("A chave de identidade deve ser P-256.");
        }

        return Create(identityLabel, key, timeProvider);
    }

    private static LanLocalIdentity Create(string identityLabel, ECDsa key, TimeProvider? timeProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identityLabel);
        if (identityLabel.Length > 100 || identityLabel.Any(character => char.IsControl(character) || character is ',' or '='))
        {
            throw new ArgumentException("O rótulo da identidade é inválido.", nameof(identityLabel));
        }

        var clock = timeProvider ?? TimeProvider.System;
        var request = new CertificateRequest($"CN={identityLabel}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")],
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var now = clock.GetUtcNow();
        using var generated = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(12));
        var pkcs12 = generated.Export(X509ContentType.Pkcs12);
        // Schannel (Windows) cannot use ephemeral keys for TLS server/client authentication.
        // UserKeySet without PersistKeySet keeps the key in the user profile only until Dispose.
        var storageFlags = OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.UserKeySet
            : X509KeyStorageFlags.EphemeralKeySet;
        var certificate = X509CertificateLoader.LoadPkcs12(
            pkcs12,
            password: null,
            storageFlags);
        CryptographicOperations.ZeroMemory(pkcs12);
        return new LanLocalIdentity(certificate);
    }

    public void Dispose() => Certificate.Dispose();
}
