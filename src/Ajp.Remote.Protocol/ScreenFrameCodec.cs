using System.Buffers.Binary;

namespace Ajp.Remote.Protocol;

public enum ScreenFrameFormat : byte
{
    Jpeg = 1,
    /// <summary>
    /// One H.264 access unit (Annex B). Sent only to a viewer that announced support: older viewers discard it.
    /// Frames depend on the previous ones, so the channel must stay ordered and reliable.
    /// </summary>
    H264 = 2,
}

/// <summary>A complete encoded screen frame (client → technician).</summary>
public sealed record ScreenFrame(uint FrameId, ScreenFrameFormat Format, int Width, int Height, ReadOnlyMemory<byte> Data);

/// <summary>
/// Splits encoded frames into data-channel-sized chunks with a fixed binary header:
/// version(1) format(1) reserved(2) frameId(4) chunkIndex(2) chunkCount(2) width(2) height(2) totalLength(4).
/// All limits are enforced on both split and reassembly.
/// </summary>
public static class ScreenFrameCodec
{
    public const byte Version = 1;
    public const int HeaderLength = 20;
    public const int MaximumChunkBytes = 16 * 1024;
    public const int MaximumChunkPayload = MaximumChunkBytes - HeaderLength;
    public const int MaximumFrameBytes = 8 * 1024 * 1024;
    public const int MaximumDimension = 8192;
    public const int MaximumChunks = (MaximumFrameBytes + MaximumChunkPayload - 1) / MaximumChunkPayload;

    public static IReadOnlyList<ReadOnlyMemory<byte>> Split(ScreenFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ValidateFrame(frame.Format, frame.Width, frame.Height, frame.Data.Length);
        var chunkCount = (frame.Data.Length + MaximumChunkPayload - 1) / MaximumChunkPayload;
        var chunks = new List<ReadOnlyMemory<byte>>(chunkCount);
        for (var index = 0; index < chunkCount; index++)
        {
            var offset = index * MaximumChunkPayload;
            var length = Math.Min(MaximumChunkPayload, frame.Data.Length - offset);
            var chunk = new byte[HeaderLength + length];
            var header = chunk.AsSpan(0, HeaderLength);
            header[0] = Version;
            header[1] = (byte)frame.Format;
            BinaryPrimitives.WriteUInt32BigEndian(header[4..], frame.FrameId);
            BinaryPrimitives.WriteUInt16BigEndian(header[8..], (ushort)index);
            BinaryPrimitives.WriteUInt16BigEndian(header[10..], (ushort)chunkCount);
            BinaryPrimitives.WriteUInt16BigEndian(header[12..], (ushort)frame.Width);
            BinaryPrimitives.WriteUInt16BigEndian(header[14..], (ushort)frame.Height);
            BinaryPrimitives.WriteUInt32BigEndian(header[16..], (uint)frame.Data.Length);
            frame.Data.Span.Slice(offset, length).CopyTo(chunk.AsSpan(HeaderLength));
            chunks.Add(chunk);
        }

        return chunks;
    }

    internal static void ValidateFrame(ScreenFrameFormat format, int width, int height, int length)
    {
        if (format is not (ScreenFrameFormat.Jpeg or ScreenFrameFormat.H264))
        {
            throw new ProtocolValidationException("invalid_frame", "Formato de quadro não suportado.");
        }

        if (width is < 1 or > MaximumDimension || height is < 1 or > MaximumDimension)
        {
            throw new ProtocolValidationException("invalid_frame", "Dimensões de quadro fora do limite.");
        }

        if (length is < 1 or > MaximumFrameBytes)
        {
            throw new ProtocolValidationException("invalid_frame", "Tamanho de quadro fora do limite.");
        }
    }
}

/// <summary>
/// Reassembles chunks of one frame at a time from an ordered channel. Any inconsistency discards
/// the frame in progress (never partial output); malformed chunks are rejected and counted.
/// </summary>
public sealed class ScreenFrameReassembler
{
    private byte[]? _buffer;
    private uint _frameId;
    private int _expectedIndex;
    private int _chunkCount;
    private int _width;
    private int _height;
    private int _totalLength;
    private int _written;
    private ScreenFrameFormat _format;

    public long DiscardedChunks { get; private set; }

    /// <summary>Returns a frame when <paramref name="chunk"/> completes one; otherwise null.</summary>
    public ScreenFrame? Accept(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length <= ScreenFrameCodec.HeaderLength || chunk.Length > ScreenFrameCodec.MaximumChunkBytes ||
            chunk[0] != ScreenFrameCodec.Version || chunk[2] != 0 || chunk[3] != 0)
        {
            return Discard();
        }

        var format = (ScreenFrameFormat)chunk[1];
        var frameId = BinaryPrimitives.ReadUInt32BigEndian(chunk[4..]);
        var index = BinaryPrimitives.ReadUInt16BigEndian(chunk[8..]);
        var count = BinaryPrimitives.ReadUInt16BigEndian(chunk[10..]);
        var width = BinaryPrimitives.ReadUInt16BigEndian(chunk[12..]);
        var height = BinaryPrimitives.ReadUInt16BigEndian(chunk[14..]);
        var total = BinaryPrimitives.ReadUInt32BigEndian(chunk[16..]);
        var payload = chunk[ScreenFrameCodec.HeaderLength..];

        if (index == 0)
        {
            try
            {
                ScreenFrameCodec.ValidateFrame(format, width, height, total > int.MaxValue ? -1 : (int)total);
            }
            catch (ProtocolValidationException)
            {
                return Discard();
            }

            var expectedCount = ((int)total + ScreenFrameCodec.MaximumChunkPayload - 1) / ScreenFrameCodec.MaximumChunkPayload;
            if (count != expectedCount)
            {
                return Discard();
            }

            // A new frame always replaces any incomplete one.
            _buffer = new byte[total];
            _frameId = frameId;
            _expectedIndex = 0;
            _chunkCount = count;
            _width = width;
            _height = height;
            _totalLength = (int)total;
            _written = 0;
            _format = format;
        }
        else if (_buffer is null || frameId != _frameId || index != _expectedIndex || count != _chunkCount ||
                 width != _width || height != _height || total != (uint)_totalLength || format != _format)
        {
            return Discard();
        }

        var expectedLength = index == _chunkCount - 1
            ? _totalLength - _written
            : ScreenFrameCodec.MaximumChunkPayload;
        if (payload.Length != expectedLength)
        {
            return Discard();
        }

        payload.CopyTo(_buffer.AsSpan(_written));
        _written += payload.Length;
        _expectedIndex++;
        if (_expectedIndex < _chunkCount)
        {
            return null;
        }

        var frame = new ScreenFrame(_frameId, _format, _width, _height, _buffer);
        _buffer = null;
        return frame;
    }

    private ScreenFrame? Discard()
    {
        DiscardedChunks++;
        _buffer = null;
        return null;
    }
}
