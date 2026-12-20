using System.Net;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Transport.Tests;

[TestClass]
public sealed class LanEndpointAndIdentityTests
{
    [TestMethod]
    [DataRow("127.0.0.1")]
    [DataRow("::1")]
    [DataRow("localhost")]
    public async Task ResolverUsesOperatingSystemForAuthorizedLocalAddresses(string host)
    {
        var resolver = new SystemLanEndpointResolver();

        var endpoints = await resolver.ResolveAsync(host, 47950, CancellationToken.None);

        Assert.IsNotEmpty(endpoints);
        Assert.IsTrue(endpoints.All(endpoint => IPAddress.IsLoopback(endpoint.Address)));
        Assert.IsTrue(endpoints.All(endpoint => endpoint.Port == 47950));
    }

    [TestMethod]
    public async Task ResolverRejectsPublicAddress()
    {
        var resolver = new SystemLanEndpointResolver();

        var exception = await Assert.ThrowsExactlyAsync<LanConnectionException>(async () =>
            await resolver.ResolveAsync("8.8.8.8", 47950, CancellationToken.None));

        Assert.AreEqual(LanConnectionFailure.AddressNotAuthorized, exception.Failure);
    }

    [TestMethod]
    public void ListenerRejectsWildcardBindings()
    {
        var authorizer = new PrivateLanAddressAuthorizer();

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new LanListenerOptions([IPAddress.Any]).Validate(authorizer));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new LanListenerOptions([IPAddress.IPv6Any]).Validate(authorizer));
    }

    [TestMethod]
    public void TemporaryIdentityProducesComparableSha256SpkiFingerprint()
    {
        using var identity = LanLocalIdentity.CreateTemporary("client-test");

        var parsed = CertificateFingerprint.Parse(identity.Fingerprint.ToString());

        Assert.AreEqual(identity.Fingerprint, parsed);
        Assert.AreEqual(95, identity.Fingerprint.ToString().Length);
        Assert.IsTrue(identity.Certificate.HasPrivateKey);
    }

    [TestMethod]
    public void OneTimePinIsConsumedAndRevocationRemovesPersistentPin()
    {
        using var identity = LanLocalIdentity.CreateTemporary("operator-test");
        var pins = new ProcessCertificatePinAuthorizer();

        pins.AuthorizeOnce(LanPeerRole.Operator, identity.Fingerprint);
        Assert.IsTrue(pins.TryAuthorize(LanPeerRole.Operator, identity.Fingerprint));
        Assert.IsFalse(pins.TryAuthorize(LanPeerRole.Operator, identity.Fingerprint));

        pins.TrustForProcessLifetime(LanPeerRole.Operator, identity.Fingerprint);
        Assert.IsTrue(pins.TryAuthorize(LanPeerRole.Operator, identity.Fingerprint));
        pins.Revoke(LanPeerRole.Operator, identity.Fingerprint);
        Assert.IsFalse(pins.TryAuthorize(LanPeerRole.Operator, identity.Fingerprint));
    }

    [TestMethod]
    public void ChangedCertificateDoesNotMatchPinnedIdentity()
    {
        using var original = LanLocalIdentity.CreateTemporary("operator-test");
        using var changed = LanLocalIdentity.CreateTemporary("operator-test");

        Assert.AreNotEqual(original.Fingerprint, changed.Fingerprint);
    }
}
