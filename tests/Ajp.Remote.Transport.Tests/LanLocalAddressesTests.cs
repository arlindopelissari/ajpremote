using System.Net;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Transport.Tests;

[TestClass]
public sealed class LanLocalAddressesTests
{
    [TestMethod]
    public void SelectKeepsOnlyPrivateAddressesAndAppendsLoopback()
    {
        var candidates = new[]
        {
            IPAddress.Parse("8.8.8.8"),
            IPAddress.Parse("fd00::10"),
            IPAddress.Parse("192.168.3.2"),
            IPAddress.Parse("192.168.3.2"),
            IPAddress.Parse("fe80::1"),
            IPAddress.Any,
            IPAddress.IPv6Any,
            IPAddress.Loopback,
            IPAddress.Parse("10.0.0.5"),
            IPAddress.Parse("2001:4860::1")
        };

        var selected = LanLocalAddresses.Select(candidates, new PrivateLanAddressAuthorizer());

        CollectionAssert.AreEqual(
            new[]
            {
                IPAddress.Parse("192.168.3.2"),
                IPAddress.Parse("10.0.0.5"),
                IPAddress.Parse("fd00::10"),
                IPAddress.Loopback
            },
            selected.ToArray());
    }

    [TestMethod]
    public void SelectIsCappedAndAcceptedByListenerValidation()
    {
        var candidates = Enumerable.Range(1, 40).Select(index => IPAddress.Parse($"10.0.0.{index}"));

        var selected = LanLocalAddresses.Select(candidates, new PrivateLanAddressAuthorizer());

        Assert.HasCount(LanLocalAddresses.MaximumBindAddresses, selected);
        new LanListenerOptions(selected).Validate(new PrivateLanAddressAuthorizer());
    }

    [TestMethod]
    public void BindableAddressesFromThisMachinePassListenerValidation()
    {
        var addresses = LanLocalAddresses.GetBindableAddresses();

        Assert.IsTrue(addresses.Contains(IPAddress.Loopback));
        new LanListenerOptions(addresses).Validate(new PrivateLanAddressAuthorizer());
    }

    [TestMethod]
    public async Task PinnedApprovalAcceptsOnlyTheEnteredFingerprint()
    {
        using var expected = LanLocalIdentity.CreateTemporary("expected");
        using var other = LanLocalIdentity.CreateTemporary("other");
        var approval = new PinnedPeerApproval(expected.Fingerprint);
        var claim = new LanIdentityClaim(LanPeerRole.Operator, "op", "Op", "Org", expected.Fingerprint.ToString());

        Assert.IsTrue(await approval.ConfirmPeerAsync(claim, expected.Fingerprint, CancellationToken.None));
        Assert.IsFalse(await approval.ConfirmPeerAsync(claim, other.Fingerprint, CancellationToken.None));
    }
}
