using System.Text;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Core.Tests;

[TestClass]
public sealed class LanAccessCodeTests
{
    private static readonly string Hex = string.Concat(Enumerable.Repeat("AB", 32));
    private static readonly string OtherHex = string.Concat(Enumerable.Repeat("CD", 32));

    [TestMethod]
    [DataRow("192.168.0.20")]
    [DataRow("pc-financeiro")]
    [DataRow("fd00::20")]
    public void CodeSurvivesCopyAndPaste(string host)
    {
        var code = new LanAccessCode("PC & Cia ç", host, 47950, CertificateFingerprint.Parse(Hex));

        Assert.IsTrue(LanAccessCode.TryParse($"  {code.ToString().Insert(30, "\r\n")} ", out var parsed));

        Assert.AreEqual(code, parsed);
    }

    [TestMethod]
    public void InvalidCodesAreRejected()
    {
        string?[] invalid =
        [
            null,
            "",
            "192.168.0.20",
            $"https://192.168.0.20:47950/{Hex}?name=PC",
            $"ajpremote://192.168.0.20/{Hex}?name=PC",
            $"ajpremote://192.168.0.20:80/{Hex}?name=PC",
            $"ajpremote://192.168.0.20:47950/{Hex[2..]}?name=PC",
            $"ajpremote://192.168.0.20:47950/{Hex}",
            $"ajpremote://192.168.0.20:47950/{Hex}?name=",
            $"ajpremote://192.168.0.20:47950/{Hex}?name=a%0Ab",
            $"ajpremote://user@192.168.0.20:47950/{Hex}?name=PC",
            $"ajpremote://192.168.0.20:47950/{Hex}?name={new string('a', 2000)}"
        ];
        foreach (var value in invalid)
        {
            Assert.IsFalse(LanAccessCode.TryParse(value, out var code), value);
            Assert.IsNull(code);
        }
    }

    [TestMethod]
    public void ConnectingToAPcNeverGrantsItIncomingAccess()
    {
        var code = Code("PC", Hex);
        var profile = Profile().WithContact(code, grantIncoming: false);
        Assert.IsFalse(profile.Contacts.Single().MayRequestAccess);

        profile = profile.WithContact(code, grantIncoming: true);
        // Connecting again keeps an authorization the user granted before, and does not duplicate.
        profile = profile.WithContact(code with { Host = "192.168.0.99" }, grantIncoming: false);
        Assert.IsTrue(profile.Contacts.Single().MayRequestAccess);
        Assert.AreEqual("192.168.0.99", profile.Contacts.Single().Host);

        // Same name and address with another key is another contact, without permission.
        profile = profile.WithContact(Code("PC", OtherHex), grantIncoming: false);
        Assert.HasCount(2, profile.Contacts);
        Assert.IsFalse(profile.Contacts[0].MayRequestAccess);
    }

    [TestMethod]
    public void ProfileKeepsIdentityAndRejectsInvalidContent()
    {
        var profile = Profile().WithContact(Code("PC", Hex), grantIncoming: true);
        var restored = LocalProfile.Deserialize(profile.Serialize());

        Assert.IsNotNull(restored);
        Assert.AreEqual(profile.Contacts.Single(), restored.Contacts.Single());
        using var before = LanLocalIdentity.CreateFromPrivateKey("before", profile.PrivateKey);
        using var after = LanLocalIdentity.CreateFromPrivateKey("after", restored.PrivateKey);
        Assert.AreEqual(before.Fingerprint, after.Fingerprint);

        Assert.IsNull(LocalProfile.Deserialize("{}"u8));
        Assert.IsNull(LocalProfile.Deserialize("não é json"u8));
        var tampered = Encoding.UTF8.GetString(profile.Serialize()).Replace("AB:AB", "ZZ:AB", StringComparison.Ordinal);
        Assert.IsNull(LocalProfile.Deserialize(Encoding.UTF8.GetBytes(tampered)));
    }

    [TestMethod]
    public void PreferencesSurviveSaveAndOlderProfilesGetDefaults()
    {
        var chosen = new AppPreferences(ViewerScaling.Original, StartViewerFullScreen: true, SoundOnRequest: false, IdleMinutes: 15, LockOnSessionEnd: true);
        var restored = LocalProfile.Deserialize((Profile() with { Preferences = chosen }).Serialize());
        Assert.AreEqual(chosen, restored!.EffectivePreferences);

        // A profile written before preferences existed.
        var older = System.Text.Json.Nodes.JsonNode.Parse(Profile().Serialize())!.AsObject();
        Assert.IsTrue(older.Remove("Preferences"));
        Assert.AreEqual(AppPreferences.Default, LocalProfile.Deserialize(Encoding.UTF8.GetBytes(older.ToJsonString()))!.EffectivePreferences);

        // Out-of-range stored values never reach the app.
        var invalid = Profile() with { Preferences = new AppPreferences(IdleMinutes: 7) };
        Assert.AreEqual(AppPreferences.Default, LocalProfile.Deserialize(invalid.Serialize())!.EffectivePreferences);
        Assert.AreEqual(AppPreferences.Default, (Profile() with { Preferences = new AppPreferences((ViewerScaling)9) }).EffectivePreferences);
    }

    private static LanAccessCode Code(string name, string hex) => new(name, "192.168.0.20", 47950, CertificateFingerprint.Parse(hex));

    private static LocalProfile Profile() => new(LanLocalIdentity.GeneratePrivateKey(), "Ana", "AJP", 47950, []);
}
