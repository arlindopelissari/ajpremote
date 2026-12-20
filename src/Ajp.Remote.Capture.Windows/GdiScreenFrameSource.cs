using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ajp.Remote.Capture.Windows.Video;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Protocol;

namespace Ajp.Remote.Capture.Windows;

/// <summary>
/// Primary monitor via GDI BitBlt with the cursor drawn in, encoded as H.264 (Media Foundation, ADR 0007) when the
/// viewer accepts it, otherwise as JPEG (WIC/WPF, ADR 0003). Captures only when asked; all GDI, WIC and encoder work
/// runs on one dedicated thread, which also owns the encoder.
/// </summary>
public sealed partial class GdiScreenFrameSource : IScreenFrameSource
{
    public const int DefaultMaximumWidth = 1920;
    public const int DefaultJpegQuality = 70;

    private readonly BlockingCollection<CaptureRequest> _requests = new(boundedCapacity: 1);
    private readonly Thread _worker;
    private readonly int _maximumWidth;
    private readonly int _jpegQuality;
    private byte[] _current = [];
    private byte[] _previous = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private H264Encoder? _encoder;
    private byte[] _nv12 = [];
    private bool _h264Unavailable;
    private int _disposed;

    public GdiScreenFrameSource(int maximumWidth = DefaultMaximumWidth, int jpegQuality = DefaultJpegQuality)
    {
        if (maximumWidth is < 320 or > ScreenFrameCodec.MaximumDimension)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumWidth));
        }

        if (jpegQuality is < 10 or > 95)
        {
            throw new ArgumentOutOfRangeException(nameof(jpegQuality));
        }

        _maximumWidth = maximumWidth;
        _jpegQuality = jpegQuality;
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "AJP screen capture" };
        _worker.SetApartmentState(ApartmentState.STA);
        _worker.Start();
    }

    public ValueTask<EncodedScreenImage?> CaptureAsync(CancellationToken cancellationToken) =>
        CaptureAsync(ScreenFrameFormat.Jpeg, cancellationToken);

    public ValueTask<EncodedScreenImage?> CaptureAsync(ScreenFrameFormat preferred, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        var request = new CaptureRequest(preferred, cancellationToken);
        try
        {
            _requests.Add(request, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            // Adding completed: the source is being disposed.
            throw new ObjectDisposedException(nameof(GdiScreenFrameSource), exception);
        }

        return new ValueTask<EncodedScreenImage?>(request.Completion.Task.WaitAsync(cancellationToken));
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return ValueTask.CompletedTask;
        }

        _requests.CompleteAdding();
        _worker.Join(TimeSpan.FromSeconds(5));
        _requests.Dispose();
        return ValueTask.CompletedTask;
    }

    private void WorkerLoop()
    {
        foreach (var request in _requests.GetConsumingEnumerable())
        {
            if (request.CancellationToken.IsCancellationRequested)
            {
                request.Completion.TrySetCanceled(request.CancellationToken);
                continue;
            }

            try
            {
                request.Completion.TrySetResult(CaptureOnWorker(request.Preferred));
            }
            catch (ScreenCaptureException exception)
            {
                request.Completion.TrySetException(exception);
            }
            catch (Exception exception) when (exception is ExternalException or InvalidOperationException or IOException or NotSupportedException)
            {
                request.Completion.TrySetException(new ScreenCaptureException("Falha ao codificar a captura de tela.", exception));
            }
        }

        _encoder?.Dispose();
        _encoder = null;
    }

    private EncodedScreenImage? CaptureOnWorker(ScreenFrameFormat preferred)
    {
        var width = NativeMethods.GetSystemMetrics(NativeMethods.SmCxScreen);
        var height = NativeMethods.GetSystemMetrics(NativeMethods.SmCyScreen);
        if (width is < 1 or > ScreenFrameCodec.MaximumDimension || height is < 1 or > ScreenFrameCodec.MaximumDimension)
        {
            throw new ScreenCaptureException("Dimensões do monitor principal indisponíveis.");
        }

        var stride = width * 4;
        var length = stride * height;
        if (_current.Length != length)
        {
            _current = new byte[length];
            _previous = [];
        }

        if (!CapturePrimaryScreen(width, height, _current))
        {
            // Transient (e.g. secure desktop or display change): skip this frame.
            return null;
        }

        if (_previous.Length == length && _current.AsSpan().SequenceEqual(_previous))
        {
            return null;
        }

        (_previous, _current) = (_current, _previous.Length == length ? _previous : new byte[length]);
        if (preferred == ScreenFrameFormat.H264 && !_h264Unavailable)
        {
            try
            {
                return EncodeH264(_previous, width, height, stride);
            }
            catch (Exception exception) when (exception is MediaFoundationException or DllNotFoundException or EntryPointNotFoundException)
            {
                // No usable H.264 encoder on this Windows: JPEG for the rest of the session.
                _h264Unavailable = true;
                _encoder?.Dispose();
                _encoder = null;
            }
        }

        return Encode(_previous, width, height, stride);
    }

    private EncodedScreenImage? EncodeH264(byte[] pixels, int width, int height, int stride)
    {
        var source = pixels;
        var sourceStride = stride;
        if (width > _maximumWidth)
        {
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
            var scale = (double)_maximumWidth / width;
            var scaled = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            (width, height) = (scaled.PixelWidth, scaled.PixelHeight);
            sourceStride = width * 4;
            source = new byte[sourceStride * height];
            scaled.CopyPixels(source, sourceStride, 0);
        }

        // The codec works on even sizes: at most one column and one row are left out.
        width &= ~1;
        height &= ~1;
        if (_encoder is null || _encoder.Width != width || _encoder.Height != height)
        {
            // A new encoder starts with a keyframe, so the viewer can follow a resolution change.
            _encoder?.Dispose();
            _encoder = null;
            _encoder = new H264Encoder(width, height);
            _nv12 = new byte[Nv12.GetLength(width, height)];
        }

        Nv12.FromBgra(source, sourceStride, width, height, _nv12);
        var unit = _encoder.Encode(_nv12, _clock.Elapsed);
        if (unit.Length > ScreenFrameCodec.MaximumFrameBytes)
        {
            throw new ScreenCaptureException("O quadro codificado excede o limite do protocolo.");
        }

        return unit.Length == 0 ? null : new EncodedScreenImage(ScreenFrameFormat.H264, width, height, unit);
    }

    private EncodedScreenImage Encode(byte[] pixels, int width, int height, int stride)
    {
        BitmapSource source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
        if (width > _maximumWidth)
        {
            var scale = (double)_maximumWidth / width;
            source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        }

        var encoder = new JpegBitmapEncoder { QualityLevel = _jpegQuality };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        if (stream.Length > ScreenFrameCodec.MaximumFrameBytes)
        {
            throw new ScreenCaptureException("O quadro codificado excede o limite do protocolo.");
        }

        return new EncodedScreenImage(ScreenFrameFormat.Jpeg, source.PixelWidth, source.PixelHeight, stream.ToArray());
    }

    private static bool CapturePrimaryScreen(int width, int height, byte[] destination)
    {
        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            throw new ScreenCaptureException("Não foi possível acessar a área de trabalho.");
        }

        var memoryDc = IntPtr.Zero;
        var bitmap = IntPtr.Zero;
        var previousObject = IntPtr.Zero;
        try
        {
            memoryDc = NativeMethods.CreateCompatibleDC(screenDc);
            bitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
            if (memoryDc == IntPtr.Zero || bitmap == IntPtr.Zero)
            {
                return false;
            }

            previousObject = NativeMethods.SelectObject(memoryDc, bitmap);
            if (!NativeMethods.BitBlt(memoryDc, 0, 0, width, height, screenDc, 0, 0, NativeMethods.SrcCopy))
            {
                return false;
            }

            DrawCursor(memoryDc);
            NativeMethods.SelectObject(memoryDc, previousObject);
            previousObject = IntPtr.Zero;

            var info = new NativeMethods.BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<NativeMethods.BitmapInfoHeader>(),
                Width = width,
                Height = -height, // top-down
                Planes = 1,
                BitCount = 32,
                Compression = 0
            };
            var lines = NativeMethods.GetDIBits(memoryDc, bitmap, 0, (uint)height, destination, ref info, 0);
            return lines == height;
        }
        finally
        {
            if (previousObject != IntPtr.Zero)
            {
                NativeMethods.SelectObject(memoryDc, previousObject);
            }

            if (bitmap != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(bitmap);
            }

            if (memoryDc != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(memoryDc);
            }

            _ = NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void DrawCursor(IntPtr memoryDc)
    {
        var cursor = new NativeMethods.CursorInfo { Size = Marshal.SizeOf<NativeMethods.CursorInfo>() };
        if (!NativeMethods.GetCursorInfo(ref cursor) || (cursor.Flags & NativeMethods.CursorShowing) == 0 || cursor.Cursor == IntPtr.Zero)
        {
            return;
        }

        var hotspotX = 0;
        var hotspotY = 0;
        if (NativeMethods.GetIconInfo(cursor.Cursor, out var iconInfo))
        {
            hotspotX = iconInfo.HotspotX;
            hotspotY = iconInfo.HotspotY;
            if (iconInfo.MaskBitmap != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(iconInfo.MaskBitmap);
            }

            if (iconInfo.ColorBitmap != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(iconInfo.ColorBitmap);
            }
        }

        NativeMethods.DrawIconEx(memoryDc, cursor.ScreenX - hotspotX, cursor.ScreenY - hotspotY, cursor.Cursor, 0, 0, 0, IntPtr.Zero, NativeMethods.DiNormal);
    }

    private sealed class CaptureRequest(ScreenFrameFormat preferred, CancellationToken cancellationToken)
    {
        public ScreenFrameFormat Preferred { get; } = preferred;

        public CancellationToken CancellationToken { get; } = cancellationToken;

        public TaskCompletionSource<EncodedScreenImage?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static partial class NativeMethods
    {
        public const int SmCxScreen = 0;
        public const int SmCyScreen = 1;
        public const uint SrcCopy = 0x00CC0020;
        public const int CursorShowing = 0x00000001;
        public const uint DiNormal = 0x0003;

        [StructLayout(LayoutKind.Sequential)]
        public struct BitmapInfoHeader
        {
            public uint Size;
            public int Width;
            public int Height;
            public ushort Planes;
            public ushort BitCount;
            public uint Compression;
            public uint SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public uint ClrUsed;
            public uint ClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct CursorInfo
        {
            public int Size;
            public int Flags;
            public IntPtr Cursor;
            public int ScreenX;
            public int ScreenY;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IconInfo
        {
            public int IsIcon;
            public int HotspotX;
            public int HotspotY;
            public IntPtr MaskBitmap;
            public IntPtr ColorBitmap;
        }

        [LibraryImport("user32.dll")]
        public static partial int GetSystemMetrics(int index);

        [LibraryImport("user32.dll")]
        public static partial IntPtr GetDC(IntPtr window);

        [LibraryImport("user32.dll")]
        public static partial int ReleaseDC(IntPtr window, IntPtr deviceContext);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool GetCursorInfo(ref CursorInfo info);

        [LibraryImport("user32.dll", EntryPoint = "GetIconInfo")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool GetIconInfo(IntPtr icon, out IconInfo info);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool DrawIconEx(IntPtr deviceContext, int x, int y, IntPtr icon, int width, int height, uint step, IntPtr brush, uint flags);

        [LibraryImport("gdi32.dll")]
        public static partial IntPtr CreateCompatibleDC(IntPtr deviceContext);

        [LibraryImport("gdi32.dll")]
        public static partial IntPtr CreateCompatibleBitmap(IntPtr deviceContext, int width, int height);

        [LibraryImport("gdi32.dll")]
        public static partial IntPtr SelectObject(IntPtr deviceContext, IntPtr gdiObject);

        [LibraryImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool BitBlt(IntPtr destination, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint operation);

        [LibraryImport("gdi32.dll")]
        public static partial int GetDIBits(IntPtr deviceContext, IntPtr bitmap, uint startLine, uint lineCount, [Out] byte[] bits, ref BitmapInfoHeader info, uint usage);

        [LibraryImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool DeleteObject(IntPtr gdiObject);

        [LibraryImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool DeleteDC(IntPtr deviceContext);
    }
}
