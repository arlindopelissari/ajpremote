namespace Ajp.Remote.Protocol.Tests;

[TestClass]
public sealed class RemoteInputCodecTests
{
    [TestMethod]
    public void EveryEventSurvivesTheRoundTrip()
    {
        RemoteInputEvent[] events =
        [
            new PointerMove(uint.MaxValue, 0, ushort.MaxValue),
            new PointerButton(PointerButtonKind.Forward, true, 1, 2),
            new PointerWheel(-240, true),
            new KeyboardKey(0x41, false)
        ];
        foreach (var input in events)
        {
            Assert.IsTrue(RemoteInputCodec.TryDecode(RemoteInputCodec.Encode(input), out var decoded));
            Assert.AreEqual(input, decoded);
        }
    }

    [TestMethod]
    public void MalformedMessagesAreRejected()
    {
        var key = RemoteInputCodec.Encode(new KeyboardKey(0x41, true));
        byte[][] invalid =
        [
            [],
            [1],
            "test:1"u8.ToArray(),
            [2, .. key[1..]],
            [.. key, 0],
            key[..^1],
            [1, 9, 0, 0, 0],
            [1, 4, 0, 0x41, 2],
            [1, 4, 0x01, 0x41, 1],
            [1, 4, 0, 0, 1],
            [1, 2, 6, 1, 0, 0, 0, 0],
            [1, 3, 0x7F, 0xFF, 0],
            [1, 3, 0, 0, 0]
        ];
        foreach (var message in invalid)
        {
            Assert.IsFalse(RemoteInputCodec.TryDecode(message, out var input), Convert.ToHexString(message));
            Assert.IsNull(input);
        }
    }
}
