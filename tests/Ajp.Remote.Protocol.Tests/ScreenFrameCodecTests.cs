using System.Buffers.Binary;
using Ajp.Remote.Protocol;

namespace Ajp.Remote.Protocol.Tests;

[TestClass]
public sealed class ScreenFrameCodecTests
{
    [TestMethod]
    [DataRow(ScreenFrameFormat.Jpeg)]
    [DataRow(ScreenFrameFormat.H264)]
    public void SplitAndReassembleRoundTripsExactBytes(ScreenFrameFormat format)
    {
        var data = RandomBytes((ScreenFrameCodec.MaximumChunkPayload * 3) + 123);
        var chunks = ScreenFrameCodec.Split(new ScreenFrame(42, format, 1280, 720, data));
        var reassembler = new ScreenFrameReassembler();

        Assert.HasCount(4, chunks);
        Assert.IsTrue(chunks.All(chunk => chunk.Length <= ScreenFrameCodec.MaximumChunkBytes));
        for (var index = 0; index < chunks.Count - 1; index++)
        {
            Assert.IsNull(reassembler.Accept(chunks[index].Span));
        }

        var frame = reassembler.Accept(chunks[^1].Span);
        Assert.IsNotNull(frame);
        Assert.AreEqual(42u, frame.FrameId);
        Assert.AreEqual(format, frame.Format);
        Assert.AreEqual(1280, frame.Width);
        Assert.AreEqual(720, frame.Height);
        CollectionAssert.AreEqual(data, frame.Data.ToArray());
        Assert.AreEqual(0, reassembler.DiscardedChunks);
    }

    [TestMethod]
    public void MissingChunkDiscardsFrameAndNextFrameStillWorks()
    {
        var first = ScreenFrameCodec.Split(new ScreenFrame(1, ScreenFrameFormat.Jpeg, 10, 10, RandomBytes(ScreenFrameCodec.MaximumChunkPayload * 2)));
        var second = ScreenFrameCodec.Split(new ScreenFrame(2, ScreenFrameFormat.Jpeg, 10, 10, RandomBytes(100)));
        var reassembler = new ScreenFrameReassembler();

        Assert.IsNull(reassembler.Accept(first[1].Span), "Chunk sem início não pode ser aceito.");
        Assert.IsNull(reassembler.Accept(first[0].Span));
        var frame = reassembler.Accept(second[0].Span);

        Assert.IsNotNull(frame);
        Assert.AreEqual(2u, frame.FrameId);
        Assert.AreEqual(1, reassembler.DiscardedChunks);
    }

    [TestMethod]
    public void ChunkFromAnotherFrameMidwayDiscardsTheIncompleteFrame()
    {
        var first = ScreenFrameCodec.Split(new ScreenFrame(1, ScreenFrameFormat.Jpeg, 10, 10, RandomBytes(ScreenFrameCodec.MaximumChunkPayload * 2)));
        var other = ScreenFrameCodec.Split(new ScreenFrame(9, ScreenFrameFormat.Jpeg, 10, 10, RandomBytes(ScreenFrameCodec.MaximumChunkPayload * 2)));
        var reassembler = new ScreenFrameReassembler();

        Assert.IsNull(reassembler.Accept(first[0].Span));
        Assert.IsNull(reassembler.Accept(other[1].Span));
        Assert.IsNull(reassembler.Accept(first[1].Span), "Após descarte, o restante do quadro não pode completar.");
        Assert.AreEqual(2, reassembler.DiscardedChunks);
    }

    [TestMethod]
    public void HeaderClaimingOversizedFrameIsRejectedWithoutAllocation()
    {
        var chunk = ScreenFrameCodec.Split(new ScreenFrame(1, ScreenFrameFormat.Jpeg, 10, 10, RandomBytes(100)))[0].ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(16), uint.MaxValue);
        var reassembler = new ScreenFrameReassembler();

        Assert.IsNull(reassembler.Accept(chunk));
        Assert.AreEqual(1, reassembler.DiscardedChunks);
    }

    [TestMethod]
    [DataRow(0, 10)]
    [DataRow(10, 0)]
    [DataRow(ScreenFrameCodec.MaximumDimension + 1, 10)]
    public void InvalidDimensionsAreRejected(int width, int height)
    {
        Assert.ThrowsExactly<ProtocolValidationException>(() =>
            ScreenFrameCodec.Split(new ScreenFrame(1, ScreenFrameFormat.Jpeg, width, height, RandomBytes(10))));
    }

    [TestMethod]
    public void TamperedVersionFormatOrTruncatedChunkIsRejected()
    {
        var valid = ScreenFrameCodec.Split(new ScreenFrame(1, ScreenFrameFormat.Jpeg, 10, 10, RandomBytes(100)))[0].ToArray();
        var reassembler = new ScreenFrameReassembler();

        var badVersion = (byte[])valid.Clone();
        badVersion[0] = 2;
        var badFormat = (byte[])valid.Clone();
        badFormat[1] = 9;
        var truncated = valid.AsSpan(0, valid.Length - 1).ToArray();

        Assert.IsNull(reassembler.Accept(badVersion));
        Assert.IsNull(reassembler.Accept(badFormat));
        Assert.IsNull(reassembler.Accept(truncated));
        Assert.IsNull(reassembler.Accept(valid.AsSpan(0, ScreenFrameCodec.HeaderLength)));
        Assert.AreEqual(4, reassembler.DiscardedChunks);
        Assert.IsNotNull(reassembler.Accept(valid));
    }

    [TestMethod]
    public void FrameAboveLimitCannotBeSplit()
    {
        Assert.ThrowsExactly<ProtocolValidationException>(() =>
            ScreenFrameCodec.Split(new ScreenFrame(1, ScreenFrameFormat.Jpeg, 10, 10, new byte[ScreenFrameCodec.MaximumFrameBytes + 1])));
    }

    private static byte[] RandomBytes(int length)
    {
        var data = new byte[length];
        Random.Shared.NextBytes(data);
        return data;
    }
}
