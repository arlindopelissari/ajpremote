using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Core.Licensing;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Core.Tests;

[TestClass]
public sealed class LicensingTests
{
    private const string DeviceId = "123456789012";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_766_318_400);

    /// <summary>Signed by the Worker's own code (licenses.ts) with the test key: the two sides read the same format.</summary>
    [TestMethod]
    public void ReadsALicenseSignedByTheServer()
    {
        using var verifier = new LicenseVerifier(Convert.FromBase64String(
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAENmKSmymjwgNohDc0BE16Jj5MUv+8uSqF1Zsf69jQLLvrT3auBiy8/g7K7oTe7Tup/0hgudhTFooGrirneZd6DQ=="));
        var license = new SignedLicense(
            "eyJ2IjoxLCJraW5kIjoiZGVza2x1bWUtbGljZW5zZSIsImN1c3RvbWVySWQiOiJjLTEiLCJkZXZpY2VJZCI6IjEyMzQ1Njc4OTAxMiIsInN0YXR1cyI6ImFjdGl2ZSIsInBsYW4iOiJhbm51YWwiLCJkZXZpY2VMaW1pdCI6MywiZGV2aWNlc0luVXNlIjoxLCJsaWNlbnNlRXhwaXJlc0F0IjoxODkzNDU2MDAwLCJpc3N1ZWRBdCI6MTc2NjMxODQwMCwicmVmcmVzaEFmdGVyU2Vjb25kcyI6MjE2MDAsImdyYWNlVW50aWwiOjE3NjY5MjMyMDB9",
            "4jj6Q8NUmgBbxWqwggdEAtdCUFM5P0g6WSDfNemih3ihN7_dNmfjqu0sknFspPWbcIuJRi9g6XSiLo-ZxxFhMw");

        var content = verifier.Read(license, DeviceId);

        Assert.IsNotNull(content);
        Assert.AreEqual(LicenseStatus.Active, content.Status);
        Assert.AreEqual("annual", content.Plan);
        Assert.AreEqual(3, content.DeviceLimit);
        Assert.AreEqual(1, content.DevicesInUse);
        Assert.AreEqual(Now, content.IssuedAt);
        Assert.AreEqual(TimeSpan.FromHours(6), content.RefreshAfter);
        Assert.IsTrue(content.IsPaidAt(Now));
        Assert.IsNull(verifier.Read(license, "210987654321"), "A license is valid only on the PC it was issued to.");
    }

    [TestMethod]
    public void RefusesChangedContentOrAnotherKey()
    {
        using var server = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var verifier = new LicenseVerifier(server.ExportSubjectPublicKeyInfo());
        var genuine = Sign(server, Payload());
        Assert.IsNotNull(verifier.Read(genuine, DeviceId));

        // Same signature over content changed to claim more PCs.
        var tampered = genuine with { Payload = Encode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Payload(deviceLimit: 99)))) };
        Assert.IsNull(verifier.Read(tampered, DeviceId));
        Assert.IsNull(verifier.Read(Sign(other, Payload()), DeviceId));
        Assert.IsNull(verifier.Read(genuine with { Signature = "x" }, DeviceId));
        Assert.IsNull(verifier.Read(genuine with { Payload = "not base64 !" }, DeviceId));
        Assert.IsNull(verifier.Read(null, DeviceId));
    }

    [TestMethod]
    public void RefusesWellSignedButMalformedContent()
    {
        using var server = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var verifier = new LicenseVerifier(server.ExportSubjectPublicKeyInfo());
        Assert.IsNull(verifier.Read(Sign(server, Payload(status: "lifetime")), DeviceId));
        Assert.IsNull(verifier.Read(Sign(server, Payload(kind: "other")), DeviceId));
        Assert.IsNull(verifier.Read(Sign(server, Payload(version: 2)), DeviceId));
        Assert.IsNull(verifier.Read(Sign(server, Payload(graceUntil: 99_999_999_999)), DeviceId));
        Assert.IsNull(verifier.Read(new SignedLicense(Encode("[]"u8.ToArray()), Encode(server.SignData("[]"u8.ToArray(), HashAlgorithmName.SHA256))), DeviceId));
    }

    [TestMethod]
    public void OnlyAnActiveLicenseInsideItsDatesIsPaid()
    {
        using var server = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var verifier = new LicenseVerifier(server.ExportSubjectPublicKeyInfo());
        var active = verifier.Read(Sign(server, Payload()), DeviceId)!;
        Assert.IsTrue(active.IsPaidAt(Now));
        Assert.IsFalse(active.NeedsRefreshAt(Now.AddHours(5)));
        Assert.IsTrue(active.NeedsRefreshAt(Now.AddHours(6)));
        Assert.IsTrue(active.IsPaidAt(Now.AddDays(6)), "Offline, the last answer counts for a few days.");
        Assert.IsFalse(active.IsPaidAt(Now.AddDays(7)), "After the grace period without the server, the PC is Free.");

        var ending = verifier.Read(Sign(server, Payload(licenseExpiresAt: Now.AddDays(1).ToUnixTimeSeconds())), DeviceId)!;
        Assert.IsFalse(ending.IsPaidAt(Now.AddDays(1)));
        foreach (var status in new[] { "free", "expired", "device_limit" })
        {
            Assert.IsFalse(verifier.Read(Sign(server, Payload(status: status)), DeviceId)!.IsPaidAt(Now));
        }
    }

    [TestMethod]
    public void SettingTheClockBackDoesNotExtendALicense()
    {
        var highest = Now.AddDays(10);
        Assert.AreEqual(highest, LicenseClock.Effective(Now, highest));
        Assert.AreEqual(Now.AddDays(11), LicenseClock.Effective(Now.AddDays(11), highest));

        // A fresh answer of the server corrects a clock that ran far ahead, and keeps a small difference.
        Assert.AreEqual(Now, LicenseClock.AfterServerAnswer(Now.AddDays(400), Now));
        Assert.AreEqual(Now.AddMinutes(5), LicenseClock.AfterServerAnswer(Now.AddMinutes(5), Now));
        Assert.AreEqual(Now, LicenseClock.AfterServerAnswer(Now.AddMinutes(-5), Now));
    }

    [TestMethod]
    public void FreePausesGrowAndStartOverAfterADayWithoutUse()
    {
        var policy = FreePolicy.Default;
        var counter = new FreePauseCounter();
        var lengths = Enumerable.Range(0, 8).Select(index => policy.PauseLength(counter.Next(Now.AddMinutes(index * 5), policy)).TotalSeconds).ToArray();
        CollectionAssert.AreEqual(new double[] { 10, 20, 30, 50, 180, 360, 360, 360 }, lengths);
        Assert.AreEqual(1, counter.Next(Now.AddDays(2), policy));

        counter.Confirm(4);
        Assert.AreEqual(5, counter.Next(Now.AddDays(2).AddMinutes(5), policy), "The server's count replaces the local one.");
        Assert.IsFalse((policy with { PauseSeconds = [] }).IsValid);
        Assert.IsFalse((policy with { IntervalSeconds = 5 }).IsValid);
    }

    [TestMethod]
    public void PausesComeAfterEachIntervalOfUse()
    {
        var meter = new FreeSessionMeter(FreePolicy.Default);
        Assert.IsFalse(meter.Add(TimeSpan.FromSeconds(299)));
        Assert.IsTrue(meter.Add(TimeSpan.FromSeconds(1)));
        Assert.IsFalse(meter.Add(TimeSpan.FromSeconds(200)), "The count starts again after a pause.");
        Assert.IsFalse(meter.Add(TimeSpan.FromSeconds(-50)));
        Assert.IsTrue(meter.Add(TimeSpan.FromSeconds(100)));
    }

    [TestMethod]
    public void AdsAreShortPlainTextWithAnHttpsButtonToAnAllowedSite()
    {
        string[] hosts = ["ajptech.com.br"];
        Assert.IsTrue(Campaign.Default.IsAcceptable(hosts));
        Assert.AreEqual("remote.ajptech.com.br", Campaign.Default.TryGetTarget(hosts)!.Host);
        Assert.IsTrue((Campaign.Default with { ButtonText = null, TargetUrl = null }).IsAcceptable(hosts));

        Assert.IsFalse((Campaign.Default with { TargetUrl = "http://remote.ajptech.com.br/conta" }).IsAcceptable(hosts));
        Assert.IsFalse((Campaign.Default with { TargetUrl = "https://ajptech.com.br.example.com/" }).IsAcceptable(hosts));
        Assert.IsFalse((Campaign.Default with { TargetUrl = "https://evil.example/" }).IsAcceptable(hosts));
        Assert.IsFalse((Campaign.Default with { TargetUrl = "https://user@remote.ajptech.com.br/" }).IsAcceptable(hosts));
        Assert.IsFalse((Campaign.Default with { TargetUrl = "javascript:alert(1)" }).IsAcceptable(hosts));
        Assert.IsFalse((Campaign.Default with { TargetUrl = null }).IsAcceptable(hosts), "A button needs an address.");
        Assert.IsFalse((Campaign.Default with { Title = new string('a', 81) }).IsAcceptable(hosts));
        Assert.IsFalse((Campaign.Default with { Body = " " }).IsAcceptable(hosts));
        Assert.IsFalse((Campaign.Default with { Title = "a\u0007" }).IsAcceptable(hosts));
    }

    [TestMethod]
    public void ProfileKeepsTheSignInAndDropsOnlyADamagedOne()
    {
        var link = new AccountLink("ana@exemplo.com.br", DeviceId, new string('a', 64), "payload", "signature", Now.ToUnixTimeSeconds());
        var profile = new LocalProfile(LanLocalIdentity.GeneratePrivateKey(), "Ana", "AJP", 47950, [], Account: link);

        Assert.AreEqual(link, LocalProfile.Deserialize(profile.Serialize())!.Account);
        var damaged = LocalProfile.Deserialize((profile with { Account = link with { Token = "short" } }).Serialize());
        Assert.IsNotNull(damaged, "The identity and contacts stay.");
        Assert.IsNull(damaged.Account);
        Assert.IsNull(LocalProfile.Deserialize((profile with { Account = null }).Serialize())!.Account);
    }

    private static Dictionary<string, object?> Payload(
        string status = "active", string kind = "desklume-license", int version = 1, int deviceLimit = 2,
        long? licenseExpiresAt = null, long? graceUntil = null) => new()
    {
        ["v"] = version,
        ["kind"] = kind,
        ["customerId"] = "c-1",
        ["deviceId"] = DeviceId,
        ["status"] = status,
        ["plan"] = "monthly",
        ["deviceLimit"] = deviceLimit,
        ["devicesInUse"] = 1,
        ["licenseExpiresAt"] = licenseExpiresAt ?? Now.AddDays(30).ToUnixTimeSeconds(),
        ["issuedAt"] = Now.ToUnixTimeSeconds(),
        ["refreshAfterSeconds"] = 21_600,
        ["graceUntil"] = graceUntil ?? Now.AddDays(7).ToUnixTimeSeconds(),
    };

    private static SignedLicense Sign(ECDsa key, Dictionary<string, object?> payload)
    {
        var data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        return new SignedLicense(Encode(data), Encode(key.SignData(data, HashAlgorithmName.SHA256)));
    }

    private static string Encode(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
