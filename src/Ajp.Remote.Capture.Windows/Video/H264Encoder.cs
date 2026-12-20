using System.IO;
using static Ajp.Remote.Capture.Windows.Video.MediaFoundationInterop;

namespace Ajp.Remote.Capture.Windows.Video;

/// <summary>
/// Windows' own H.264 encoder (Media Foundation), in low-latency, constant-quality mode: a still screen keeps
/// readable text instead of being squeezed into a fixed bit rate. Not thread-safe; use it from one thread.
/// </summary>
public sealed class H264Encoder : IDisposable
{
    public const int DefaultQuality = 70;
    private const long FrameDuration = 333_333;
    private const uint MainProfile = 77;
    private const uint QualityRateControl = 3;
    private readonly IntPtr _transform;
    private readonly IntPtr _codecApi;
    private readonly bool _providesSamples;
    private readonly int _outputCapacity;
    private long _lastTime = -1;
    private bool _disposed;

    /// <param name="width">Even, at least 64.</param>
    /// <param name="height">Even, at least 64.</param>
    /// <param name="quality">1 to 100; higher keeps more detail and uses more bandwidth.</param>
    public H264Encoder(int width, int height, int quality = DefaultQuality)
    {
        if (width is < 64 or > 4096 || height is < 64 or > 4096 || (width & 1) != 0 || (height & 1) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Dimensões inválidas para o vídeo.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(quality, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quality, 100);
        Width = width;
        Height = height;
        Startup();
        IntPtr output = IntPtr.Zero, input = IntPtr.Zero;
        try
        {
            EnsureComInitialized();
            _transform = CreateTransform(H264EncoderClass);
            _codecApi = QueryInterface(_transform, CodecApiInterface);
            var attributes = GetTransformAttributes(_transform);
            if (attributes != IntPtr.Zero)
            {
                SetUInt32(attributes, LowLatency, 1);
                Release(attributes);
            }

            _ = TrySetCodecBool(_codecApi, LowLatency, true);
            _ = TrySetCodecUInt32(_codecApi, RateControlMode, QualityRateControl);
            _ = TrySetCodecUInt32(_codecApi, CommonQuality, (uint)quality);

            // The encoder wants its output type before the input type.
            output = CreateVideoType(FormatH264, width, height);
            // Only a ceiling in quality mode; required by the encoder.
            SetUInt32(output, AverageBitrate, 12_000_000);
            SetUInt32(output, Mpeg2Profile, MainProfile);
            SetOutputType(_transform, output);
            input = CreateVideoType(FormatNv12, width, height);
            SetInputType(_transform, input);

            var info = GetOutputStreamInfo(_transform);
            _providesSamples = (info.Flags & (OutputProvidesSamples | OutputCanProvideSamples)) == OutputProvidesSamples;
            _outputCapacity = (int)Math.Max(info.Size, (uint)Nv12.GetLength(width, height));
            ProcessMessage(_transform, MessageBeginStreaming);
            ProcessMessage(_transform, MessageStartOfStream);
        }
        catch
        {
            ReleaseAll();
            throw;
        }
        finally
        {
            Release(output);
            Release(input);
        }
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>The next frame is encoded as a keyframe, which a new viewer can start from.</summary>
    public void RequestKeyFrame() => _ = TrySetCodecUInt32(_codecApi, ForceKeyFrame, 1);

    /// <summary>Encodes one NV12 picture; returns the access unit, or an empty array when the encoder needs more input.</summary>
    public byte[] Encode(ReadOnlySpan<byte> nv12, TimeSpan timestamp)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (nv12.Length != Nv12.GetLength(Width, Height))
        {
            throw new ArgumentException("Quadro NV12 com tamanho diferente do codificador.", nameof(nv12));
        }

        // Time must always advance, even when the clock is coarse.
        var time = Math.Max(timestamp.Ticks, _lastTime + 1);
        _lastTime = time;
        var sample = CreateSample(nv12, nv12.Length, time, FrameDuration);
        try
        {
            using var output = new MemoryStream();
            var result = ProcessInput(_transform, sample);
            if (result == NotAccepting)
            {
                Drain(output);
                result = ProcessInput(_transform, sample);
            }

            Check(result, "ProcessInput");
            Drain(output);
            return output.ToArray();
        }
        finally
        {
            Release(sample);
        }
    }

    private void Drain(MemoryStream output)
    {
        while (true)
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
                    return;
                }

                Check(result, "ProcessOutput");
                ReadSample(buffer.Sample, data =>
                {
                    output.Write(data);
                    return 0;
                });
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
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseAll();
    }

    private void ReleaseAll()
    {
        Release(_codecApi);
        Release(_transform);
        Shutdown();
    }
}
