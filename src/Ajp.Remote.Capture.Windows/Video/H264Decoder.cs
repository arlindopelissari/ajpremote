using static Ajp.Remote.Capture.Windows.Video.MediaFoundationInterop;

namespace Ajp.Remote.Capture.Windows.Video;

/// <summary>A decoded picture in BGRA, 4 bytes per pixel, rows packed without padding.</summary>
public sealed record DecodedPicture(int Width, int Height, byte[] Bgra);

/// <summary>
/// Windows' own H.264 decoder (Media Foundation), in low-latency mode so each access unit comes out at once.
/// The input comes from the other PC: sizes are checked against the authenticated frame header and anything the
/// decoder rejects is dropped. Not thread-safe; use it from one thread.
/// </summary>
public sealed class H264Decoder : IDisposable
{
    private const int MaximumDimension = 8192;
    private readonly IntPtr _transform;
    private bool _providesSamples;
    private int _outputCapacity;
    private int _stride;
    private int _planeHeight;
    private long _time;
    private bool _disposed;

    public H264Decoder()
    {
        Startup();
        IntPtr input = IntPtr.Zero;
        try
        {
            EnsureComInitialized();
            _transform = CreateTransform(H264DecoderClass);
            var attributes = GetTransformAttributes(_transform);
            if (attributes != IntPtr.Zero)
            {
                SetUInt32(attributes, LowLatency, 1);
                Release(attributes);
            }

            var codecApi = QueryInterface(_transform, CodecApiInterface);
            _ = TrySetCodecBool(codecApi, LowLatency, true);
            Release(codecApi);
            input = CreateVideoType(FormatH264, 0, 0);
            SetInputType(_transform, input);
            SelectNv12Output();
            ProcessMessage(_transform, MessageBeginStreaming);
            ProcessMessage(_transform, MessageStartOfStream);
        }
        catch
        {
            Release(_transform);
            Shutdown();
            throw;
        }
        finally
        {
            Release(input);
        }
    }

    /// <summary>False on Windows editions without media components (N editions without the Media Feature Pack).</summary>
    public static bool IsAvailable()
    {
        try
        {
            using var decoder = new H264Decoder();
            return true;
        }
        catch (Exception exception) when (exception is MediaFoundationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Decodes one access unit. Returns the picture it completes, cropped to the size announced by the sender, or
    /// null when the decoder needs more data or produced a different size.
    /// </summary>
    public DecodedPicture? Decode(ReadOnlySpan<byte> accessUnit, int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (accessUnit.IsEmpty || width is < 2 or > MaximumDimension || height is < 2 or > MaximumDimension)
        {
            return null;
        }

        var sample = CreateSample(accessUnit, accessUnit.Length, _time++, 1);
        try
        {
            var result = ProcessInput(_transform, sample);
            DecodedPicture? picture = null;
            if (result == NotAccepting)
            {
                picture = Drain(width, height);
                result = ProcessInput(_transform, sample);
            }

            if (result < 0)
            {
                // Corrupt or unsupported data: keep showing the last good picture.
                return picture;
            }

            return Drain(width, height) ?? picture;
        }
        finally
        {
            Release(sample);
        }
    }

    private DecodedPicture? Drain(int width, int height)
    {
        DecodedPicture? last = null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var buffer = new OutputDataBuffer
            {
                Sample = _providesSamples ? IntPtr.Zero : CreateSample([], _outputCapacity, 0, 0),
            };
            var allocated = buffer.Sample;
            try
            {
                var result = ProcessOutput(_transform, ref buffer);
                if (result == NeedMoreInput)
                {
                    return last;
                }

                if (result == StreamChange)
                {
                    // The first keyframe reveals the real size: pick NV12 again with it.
                    SelectNv12Output();
                    continue;
                }

                if (result < 0)
                {
                    return last;
                }

                last = ReadSample(buffer.Sample, data => Convert(data, width, height)) ?? last;
            }
            finally
            {
                Release(buffer.Events);
                if (buffer.Sample != allocated)
                {
                    Release(buffer.Sample);
                }

                Release(allocated);
            }
        }

        return last;
    }

    private DecodedPicture? Convert(ReadOnlySpan<byte> nv12, int width, int height)
    {
        // The decoder pads to whole macroblocks; the sender's header says what is visible.
        if (width > _stride || height > _planeHeight || (width & 1) != 0 || (height & 1) != 0 ||
            nv12.Length < _stride * _planeHeight * 3 / 2)
        {
            return null;
        }

        var bgra = new byte[width * height * 4];
        Nv12.ToBgra(nv12, _stride, _planeHeight, width, height, bgra);
        return new DecodedPicture(width, height, bgra);
    }

    private void SelectNv12Output()
    {
        for (uint index = 0; ; index++)
        {
            if (GetOutputAvailableType(_transform, index, out var type) < 0)
            {
                throw new MediaFoundationException("GetOutputAvailableType (NV12)", NotAccepting);
            }

            try
            {
                if (GetGuid(type, Subtype, out var subtype) >= 0 && subtype == FormatNv12)
                {
                    SetOutputType(_transform, type);
                    break;
                }
            }
            finally
            {
                Release(type);
            }
        }

        var current = GetOutputCurrentType(_transform);
        try
        {
            _ = GetUInt64(current, FrameSize, out var size);
            var codedWidth = (int)Math.Min(size >> 32, MaximumDimension);
            _planeHeight = (int)Math.Min(size & uint.MaxValue, MaximumDimension);
            _stride = GetUInt32(current, DefaultStride, out var stride) >= 0 && (int)stride >= codedWidth
                ? (int)Math.Min(stride, MaximumDimension)
                : codedWidth;
        }
        finally
        {
            Release(current);
        }

        var info = GetOutputStreamInfo(_transform);
        _providesSamples = (info.Flags & (OutputProvidesSamples | OutputCanProvideSamples)) == OutputProvidesSamples;
        _outputCapacity = (int)Math.Max(info.Size, (uint)Math.Max(_stride * _planeHeight * 3 / 2, 64));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Release(_transform);
        Shutdown();
    }
}
