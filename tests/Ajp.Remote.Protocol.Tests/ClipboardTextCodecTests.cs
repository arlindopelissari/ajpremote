using Ajp.Remote.Protocol;

namespace Ajp.Remote.Protocol.Tests;

[TestClass]
public sealed class ClipboardTextCodecTests
{
    [TestMethod]
    public void TextSurvivesChunking()
    {
        // 3-byte characters guarantee that some character is split between two chunks.
        foreach (var text in new[] { "a", "Olá\r\nação 😀", new string('€', 20_000), new string('x', ClipboardTextCodec.MaximumTextBytes) })
        {
            var reassembler = new ClipboardTextReassembler();
            var chunks = ClipboardTextCodec.Split(text);
            Assert.IsTrue(chunks.All(chunk => chunk.Length <= 16 * 1024));
            foreach (var chunk in chunks.Take(chunks.Count - 1))
            {
                Assert.IsNull(reassembler.Accept(chunk));
            }

            Assert.AreEqual(text, reassembler.Accept(chunks[^1]));
        }
    }

    [TestMethod]
    public void UnsupportedTextIsNotEncoded()
    {
        foreach (var text in new[] { null, "", "a\0b", "\uD800", new string('x', ClipboardTextCodec.MaximumTextBytes + 1), new string('€', 100_000) })
        {
            Assert.IsFalse(ClipboardTextCodec.CanEncode(text));
        }
    }

    [TestMethod]
    public void MalformedChunksAreDiscardedAndDoNotPoisonTheNextText()
    {
        var reassembler = new ClipboardTextReassembler();
        var large = ClipboardTextCodec.Split(new string('x', 40_000));
        byte[][] invalid =
        [
            [],
            [1, 3, 0, 0, 0, 1],
            [2, 3, 0, 0, 0, 1, 0x41],
            [1, 4, 0, 0, 0, 1, 0x41],
            [1, 3, 0, 0, 0, 0, 0x41],
            [1, 3, 0xFF, 0xFF, 0xFF, 0xFF, 0x41],
            [1, 3, 0x7F, 0xFF, 0xFF, 0xFF, 0x41],
            [1, 3, 0, 0, 0, 1, 0x41, 0x42],
            [1, 3, 0, 0, 0, 2, 0x41],
            [1, 3, 0, 0, 0, 1, 0xFF],
            [1, 3, 0, 0, 0, 1, 0x00],
            large[1],
            large[^1]
        ];
        foreach (var chunk in invalid)
        {
            Assert.IsNull(reassembler.Accept(chunk), Convert.ToHexString(chunk.AsSpan(0, Math.Min(chunk.Length, 12))));
        }

        // A lost middle chunk discards that text only.
        Assert.IsNull(reassembler.Accept(large[0]));
        Assert.IsNull(reassembler.Accept(large[^1]));
        Assert.AreEqual("ok", reassembler.Accept(ClipboardTextCodec.Split("ok")[0]));
    }
}
