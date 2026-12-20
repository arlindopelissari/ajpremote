using Ajp.Remote.Transport;

namespace Ajp.Remote.Transport.Tests;

[TestClass]
public sealed class PeerTransportOptionsTests
{
    [TestMethod]
    public void ForOfflineLanDoesNotConfigureExternalIceServers()
    {
        var options = PeerTransportOptions.ForOfflineLan("session-01");

        Assert.IsTrue(options.IsLanOnly);
        Assert.IsEmpty(options.IceServers);
    }
}
