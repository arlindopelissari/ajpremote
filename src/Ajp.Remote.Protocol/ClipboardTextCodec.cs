using System.Buffers.Binary;
using System.Text;

namespace Ajp.Remote.Protocol;

/// <summary>
/// Clipboard text split over a reliable, ordered channel.
/// Chunk: version(1) flags(1: 1=first, 2=last) totalBytes(4) UTF-8 data. Plain text is the only supported format.
/// </summary>
public static class ClipboardTextCodec
{
    public const byte Version = 1;
    public const int HeaderBytes = 6;
    public const int MaximumTextBytes = 256 * 1024;
    internal const byte FirstFlag = 1;
    internal const byte LastFlag = 2;
    private const int ChunkDataBytes = (16 * 1024) - HeaderBytes;

    internal static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>False for empty text, text above the limit, embedded NUL or unpaired surrogates.</summary>
    public static bool CanEncode(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaximumTextBytes || text.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            return StrictUtf8.GetByteCount(text) <= MaximumTextBytes;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    public static IReadOnlyList<byte[]> Split(string text)
    {
        if (!CanEncode(text))
        {
            throw new ArgumentException("Clipboard text is empty, too large or not valid Unicode.", nameof(text));
        }

        var data = StrictUtf8.GetBytes(text);
        var chunks = new List<byte[]>((data.Length / ChunkDataBytes) + 1);
        for (var offset = 0; offset < data.Length; offset += ChunkDataBytes)
        {
            var length = Math.Min(ChunkDataBytes, data.Length - offset);
            var chunk = new byte[HeaderBytes + length];
            chunk[0] = Version;
            chunk[1] = (byte)((offset == 0 ? FirstFlag : 0) | (offset + length == data.Length ? LastFlag : 0));
            BinaryPrimitives.WriteInt32BigEndian(chunk.AsSpan(2), data.Length);
            data.AsSpan(offset, length).CopyTo(chunk.AsSpan(HeaderBytes));
            chunks.Add(chunk);
        }

        return chunks;
    }
}

/// <summary>Rebuilds one text at a time with bounded memory. Malformed input is discarded and never throws.</summary>
public sealed class ClipboardTextReassembler
{
    private byte[]? _buffer;
    private int _received;

    /// <summary>Returns the complete text when <paramref name="chunk"/> finishes a valid transfer.</summary>
    public string? Accept(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length <= ClipboardTextCodec.HeaderBytes || chunk[0] != ClipboardTextCodec.Version || chunk[1] > 3)
        {
            return Reset();
        }

        var total = BinaryPrimitives.ReadInt32BigEndian(chunk[2..]);
        var data = chunk[ClipboardTextCodec.HeaderBytes..];
        if (total is < 1 or > ClipboardTextCodec.MaximumTextBytes)
        {
            return Reset();
        }

        if ((chunk[1] & ClipboardTextCodec.FirstFlag) != 0)
        {
            _buffer = new byte[total];
            _received = 0;
        }

        if (_buffer is null || _buffer.Length != total || data.Length > total - _received)
        {
            return Reset();
        }

        data.CopyTo(_buffer.AsSpan(_received));
        _received += data.Length;
        var isLast = (chunk[1] & ClipboardTextCodec.LastFlag) != 0;
        if (!isLast)
        {
            return null;
        }

        var complete = _received == total ? _buffer : null;
        Reset();
        if (complete is null)
        {
            return null;
        }

        try
        {
            var text = ClipboardTextCodec.StrictUtf8.GetString(complete);
            return text.Contains('\0', StringComparison.Ordinal) ? null : text;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private string? Reset()
    {
        _buffer = null;
        _received = 0;
        return null;
    }
}
