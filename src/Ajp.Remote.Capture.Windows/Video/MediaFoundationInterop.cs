using System.Runtime.InteropServices;

namespace Ajp.Remote.Capture.Windows.Video;

/// <summary>
/// Minimal Media Foundation access through COM virtual tables, without a wrapper package. Slot numbers and GUIDs
/// were checked against the Windows SDK 10.0.26100 headers (mfobjects.h, mftransform.h, mfapi.h, mfidl.h,
/// codecapi.h, strmif.h). Every pointer returned here is owned by the caller and must be released.
/// </summary>
internal static unsafe partial class MediaFoundationInterop
{
    public const int NeedMoreInput = unchecked((int)0xC00D6D72);
    public const int StreamChange = unchecked((int)0xC00D6D61);
    public const int NotAccepting = unchecked((int)0xC00D36B5);
    public const uint OutputProvidesSamples = 0x100;
    public const uint OutputCanProvideSamples = 0x200;
    public const uint MessageBeginStreaming = 0x10000000;
    public const uint MessageStartOfStream = 0x10000003;
    public const uint InterlaceProgressive = 2;

    public static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid PixelAspectRatio = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid InterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid AverageBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid Mpeg2Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    public static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    /// <summary>MF_LOW_LATENCY, which is also CODECAPI_AVLowLatencyMode.</summary>
    public static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    public static readonly Guid FormatH264 = new("34363248-0000-0010-8000-00aa00389b71");
    public static readonly Guid FormatNv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    public static readonly Guid H264EncoderClass = new("6ca50344-051a-4ded-9779-a43305165e35");
    public static readonly Guid H264DecoderClass = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");
    public static readonly Guid TransformInterface = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    public static readonly Guid CodecApiInterface = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    public static readonly Guid RateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid CommonQuality = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
    public static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    private const uint Version = 0x00020070;
    private const uint StartupLite = 1;
    private const uint InprocServer = 1;
    private const ushort VariantUInt32 = 19;
    private const ushort VariantBool = 11;
    private static readonly Lock StartupSync = new();
    private static int _startups;

    [StructLayout(LayoutKind.Sequential)]
    public struct OutputStreamInfo
    {
        public uint Flags;
        public uint Size;
        public uint Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct OutputDataBuffer
    {
        public uint StreamId;
        public IntPtr Sample;
        public uint Status;
        public IntPtr Events;
    }

    /// <summary>VARIANT as laid out on x64: type, three reserved words, then the value.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint UInt32;
        [FieldOffset(8)] public short Bool;
    }

    public static void Startup()
    {
        lock (StartupSync)
        {
            if (_startups == 0)
            {
                Check(MFStartup(Version, StartupLite), "MFStartup");
            }

            _startups++;
        }
    }

    public static void Shutdown()
    {
        lock (StartupSync)
        {
            if (_startups > 0 && --_startups == 0)
            {
                _ = MFShutdown();
            }
        }
    }

    /// <summary>Initializes COM on a thread that owns no apartment yet; harmless when it already has one.</summary>
    public static void EnsureComInitialized() => _ = CoInitializeEx(IntPtr.Zero, 0);

    public static void Check(int result, string operation)
    {
        if (result < 0)
        {
            throw new MediaFoundationException(operation, result);
        }
    }

    public static IntPtr CreateTransform(Guid classId)
    {
        var iid = TransformInterface;
        Check(CoCreateInstance(&classId, IntPtr.Zero, InprocServer, &iid, out var transform), "CoCreateInstance");
        return transform;
    }

    public static IntPtr QueryInterface(IntPtr unknown, Guid iid)
    {
        IntPtr result;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(unknown, 0))(unknown, &iid, &result);
        return hr < 0 ? IntPtr.Zero : result;
    }

    public static void Release(IntPtr unknown)
    {
        if (unknown != IntPtr.Zero)
        {
            _ = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(unknown, 2))(unknown);
        }
    }

    // IMFAttributes (also the base of IMFMediaType and IMFSample).
    public static int GetUInt32(IntPtr attributes, Guid key, out uint value)
    {
        uint result;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint*, int>)Slot(attributes, 7))(attributes, &key, &result);
        value = result;
        return hr;
    }

    public static int GetUInt64(IntPtr attributes, Guid key, out ulong value)
    {
        ulong result;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong*, int>)Slot(attributes, 8))(attributes, &key, &result);
        value = result;
        return hr;
    }

    public static int GetGuid(IntPtr attributes, Guid key, out Guid value)
    {
        Guid result;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Slot(attributes, 10))(attributes, &key, &result);
        value = result;
        return hr;
    }

    public static void SetUInt32(IntPtr attributes, Guid key, uint value) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, int>)Slot(attributes, 21))(attributes, &key, value), "SetUINT32");

    public static void SetUInt64(IntPtr attributes, Guid key, ulong value) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong, int>)Slot(attributes, 22))(attributes, &key, value), "SetUINT64");

    public static void SetGuid(IntPtr attributes, Guid key, Guid value) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Slot(attributes, 24))(attributes, &key, &value), "SetGUID");

    public static void SetPair(IntPtr attributes, Guid key, uint high, uint low) => SetUInt64(attributes, key, ((ulong)high << 32) | low);

    public static IntPtr CreateVideoType(Guid subtype, int width, int height)
    {
        Check(MFCreateMediaType(out var type), "MFCreateMediaType");
        try
        {
            SetGuid(type, MajorType, MediaTypeVideo);
            SetGuid(type, Subtype, subtype);
            if (width > 0 && height > 0)
            {
                SetPair(type, FrameSize, (uint)width, (uint)height);
            }

            SetPair(type, FrameRate, 30, 1);
            SetPair(type, PixelAspectRatio, 1, 1);
            SetUInt32(type, InterlaceMode, InterlaceProgressive);
            return type;
        }
        catch
        {
            Release(type);
            throw;
        }
    }

    // IMFTransform.
    public static IntPtr GetTransformAttributes(IntPtr transform)
    {
        IntPtr attributes;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(transform, 8))(transform, &attributes);
        return hr < 0 ? IntPtr.Zero : attributes;
    }

    public static OutputStreamInfo GetOutputStreamInfo(IntPtr transform)
    {
        OutputStreamInfo info;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, OutputStreamInfo*, int>)Slot(transform, 7))(transform, 0, &info), "GetOutputStreamInfo");
        return info;
    }

    public static int GetOutputAvailableType(IntPtr transform, uint index, out IntPtr type)
    {
        IntPtr result;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, int>)Slot(transform, 14))(transform, 0, index, &result);
        type = hr < 0 ? IntPtr.Zero : result;
        return hr;
    }

    public static void SetInputType(IntPtr transform, IntPtr type) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Slot(transform, 15))(transform, 0, type, 0), "SetInputType");

    public static void SetOutputType(IntPtr transform, IntPtr type) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Slot(transform, 16))(transform, 0, type, 0), "SetOutputType");

    public static IntPtr GetOutputCurrentType(IntPtr transform)
    {
        IntPtr type;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(transform, 18))(transform, 0, &type), "GetOutputCurrentType");
        return type;
    }

    public static void ProcessMessage(IntPtr transform, uint message) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, nuint, int>)Slot(transform, 23))(transform, message, 0), "ProcessMessage");

    public static int ProcessInput(IntPtr transform, IntPtr sample) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Slot(transform, 24))(transform, 0, sample, 0);

    public static int ProcessOutput(IntPtr transform, ref OutputDataBuffer buffer)
    {
        uint status;
        fixed (OutputDataBuffer* pointer = &buffer)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, OutputDataBuffer*, uint*, int>)Slot(transform, 25))(transform, 0, 1, pointer, &status);
        }
    }

    // IMFSample and IMFMediaBuffer.
    public static IntPtr CreateSample(ReadOnlySpan<byte> data, int capacity, long time, long duration)
    {
        Check(MFCreateSample(out var sample), "MFCreateSample");
        IntPtr buffer = IntPtr.Zero;
        try
        {
            Check(MFCreateMemoryBuffer((uint)Math.Max(capacity, data.Length), out buffer), "MFCreateMemoryBuffer");
            if (!data.IsEmpty)
            {
                byte* target;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)Slot(buffer, 3))(buffer, &target, null, null), "Lock");
                data.CopyTo(new Span<byte>(target, data.Length));
                _ = ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(buffer, 4))(buffer);
                Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(buffer, 6))(buffer, (uint)data.Length), "SetCurrentLength");
            }

            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(sample, 42))(sample, buffer), "AddBuffer");
            Check(((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Slot(sample, 36))(sample, time), "SetSampleTime");
            Check(((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Slot(sample, 38))(sample, duration), "SetSampleDuration");
            return sample;
        }
        catch
        {
            Release(sample);
            throw;
        }
        finally
        {
            Release(buffer);
        }
    }

    /// <summary>Gives the sample's bytes to <paramref name="read"/> while they are locked.</summary>
    public static T ReadSample<T>(IntPtr sample, SampleReader<T> read)
    {
        IntPtr buffer;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(sample, 41))(sample, &buffer), "ConvertToContiguousBuffer");
        try
        {
            byte* data;
            uint length;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)Slot(buffer, 3))(buffer, &data, null, &length), "Lock");
            try
            {
                return read(new ReadOnlySpan<byte>(data, (int)length));
            }
            finally
            {
                _ = ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(buffer, 4))(buffer);
            }
        }
        finally
        {
            Release(buffer);
        }
    }

    public delegate T SampleReader<out T>(ReadOnlySpan<byte> data);

    // ICodecAPI. Each setting is optional: encoders that do not support one keep their default.
    public static bool TrySetCodecUInt32(IntPtr codecApi, Guid setting, uint value)
    {
        var variant = new Variant { Type = VariantUInt32, UInt32 = value };
        return codecApi != IntPtr.Zero &&
            ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)Slot(codecApi, 9))(codecApi, &setting, &variant) >= 0;
    }

    public static bool TrySetCodecBool(IntPtr codecApi, Guid setting, bool value)
    {
        var variant = new Variant { Type = VariantBool, Bool = value ? (short)-1 : (short)0 };
        return codecApi != IntPtr.Zero &&
            ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)Slot(codecApi, 9))(codecApi, &setting, &variant) >= 0;
    }

    private static void* Slot(IntPtr unknown, int index) => (*(void***)unknown)[index];

    [LibraryImport("mfplat.dll")]
    private static partial int MFStartup(uint version, uint flags);

    [LibraryImport("mfplat.dll")]
    private static partial int MFShutdown();

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateMediaType(out IntPtr mediaType);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateSample(out IntPtr sample);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateMemoryBuffer(uint maximumLength, out IntPtr buffer);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* classId, IntPtr outer, uint context, Guid* interfaceId, out IntPtr instance);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(IntPtr reserved, uint model);
}

/// <summary>A Media Foundation call failed; carries the HRESULT for diagnostics, never media content.</summary>
public sealed class MediaFoundationException(string operation, int result)
    : Exception($"Media Foundation: {operation} falhou (0x{result:X8}).")
{
    public int Result { get; } = result;
}
