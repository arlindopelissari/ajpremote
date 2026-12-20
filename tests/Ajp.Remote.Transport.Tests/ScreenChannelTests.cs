using Ajp.Remote.Protocol;

namespace Ajp.Remote.Transport.Tests;

public sealed partial class SipSorceryPeerTransportTests
{
    [TestMethod]
    [Timeout(60_000)]
    public async Task ScreenFramesFlowOnlyFromAssistedPcToTechnician()
    {
        await using var pair = await ConnectedPair.CreateAsync();
        var data = new byte[100_000];
        Random.Shared.NextBytes(data);
        var chunks = ScreenFrameCodec.Split(new ScreenFrame(7, ScreenFrameFormat.Jpeg, 1920, 1080, data));

        foreach (var chunk in chunks)
        {
            await pair.Client.SendAsync(PeerChannel.ScreenFrames, chunk, CancellationToken.None);
        }

        var reassembler = new ScreenFrameReassembler();
        ScreenFrame? frame = null;
        using var timeout = new CancellationTokenSource(Wait);
        while (frame is null)
        {
            frame = reassembler.Accept((await pair.Operator.ScreenMessages.ReadAsync(timeout.Token)).Span);
        }

        Assert.AreEqual(7u, frame.FrameId);
        CollectionAssert.AreEqual(data, frame.Data.ToArray());

        var exception = await Assert.ThrowsExactlyAsync<PeerTransportException>(async () =>
            await pair.Operator.SendAsync(PeerChannel.ScreenFrames, new byte[] { 1 }, CancellationToken.None));
        Assert.AreEqual("invalid_direction", exception.Code);
        Assert.AreEqual(PeerTransportState.Connected, pair.Operator.State);
        Assert.IsFalse(pair.Client.PeerAcceptsH264Screen);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AssistedPcLearnsWhetherTheViewerDecodesH264(bool offers)
    {
        await using var pair = await ConnectedPair.CreateAsync(offersH264Screen: offers);

        Assert.AreEqual(offers, pair.Client.PeerAcceptsH264Screen);
        Assert.IsFalse(pair.Operator.PeerAcceptsH264Screen);
    }
}
