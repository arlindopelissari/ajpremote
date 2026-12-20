using System.IO;
using System.Windows.Media.Imaging;
using Ajp.Remote.Capture.Windows;
using Ajp.Remote.Capture.Windows.Video;
using Ajp.Remote.Protocol;

namespace Ajp.Remote.Capture.Windows.Tests;

/// <summary>Real GDI capture of the primary monitor; requires an interactive Windows session.</summary>
[TestClass]
public sealed class GdiScreenFrameSourceTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task CapturesPrimaryMonitorAsDecodableJpegWithinLimits()
    {
        await using var source = new GdiScreenFrameSource(maximumWidth: 1280);

        var image = await source.CaptureAsync(CancellationToken.None);

        Assert.IsNotNull(image, "A primeira captura deve produzir um quadro.");
        Assert.AreEqual(ScreenFrameFormat.Jpeg, image.Format);
        Assert.IsLessThanOrEqualTo(1280, image.Width);
        Assert.IsLessThanOrEqualTo(ScreenFrameCodec.MaximumFrameBytes, image.Data.Length);
        using var stream = new MemoryStream(image.Data.ToArray());
        var decoded = new JpegBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        Assert.AreEqual(image.Width, decoded.PixelWidth);
        Assert.AreEqual(image.Height, decoded.PixelHeight);
        Assert.IsNotEmpty(ScreenFrameCodec.Split(new ScreenFrame(1, image.Format, image.Width, image.Height, image.Data)));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task CapturesPrimaryMonitorAsDecodableH264WhenPreferred()
    {
        await using var source = new GdiScreenFrameSource(maximumWidth: 1280);

        var image = await source.CaptureAsync(ScreenFrameFormat.H264, CancellationToken.None);

        Assert.IsNotNull(image, "A primeira captura deve produzir um quadro.");
        Assert.AreEqual(ScreenFrameFormat.H264, image.Format);
        Assert.IsLessThanOrEqualTo(1280, image.Width);
        Assert.AreEqual(0, image.Width % 2);
        Assert.AreEqual(0, image.Height % 2);
        using var decoder = new H264Decoder();
        var picture = decoder.Decode(image.Data.Span, image.Width, image.Height);
        Assert.IsNotNull(picture, "O primeiro quadro H.264 deve ser completo (quadro-chave).");
        Assert.AreEqual(image.Width, picture.Width);
        Assert.AreEqual(image.Height, picture.Height);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task CancelledRequestDoesNotCapture()
    {
        await using var source = new GdiScreenFrameSource();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await source.CaptureAsync(cancelled.Token));
    }

    [TestMethod]
    public async Task DisposedSourceRefusesCapture()
    {
        var source = new GdiScreenFrameSource();
        await source.DisposeAsync();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await source.CaptureAsync(CancellationToken.None));
    }

    [TestMethod]
    public void InvalidSettingsAreRejected()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new GdiScreenFrameSource(maximumWidth: 100));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new GdiScreenFrameSource(jpegQuality: 100));
    }
}
