using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ajp.Remote.Capture.Windows;
using Ajp.Remote.Capture.Windows.Video;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;

namespace Ajp.Remote.Client;

/// <summary>
/// View and, when granted, control of the remote screen. Frames (JPEG or H.264) are decoded off the UI thread, one at
/// a time and in order; a frame whose decoded size differs from its authenticated header is discarded. H.264 pictures
/// are drawn into one reused bitmap. Closing the window ends the session.
/// </summary>
public partial class ViewerWindow : Window, IDisposable
{
    private readonly LanOperatorSession _session;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly ClipboardSync? _clipboard;
    private long _framesShown;
    private long _framesRejected;
    private long _bytesReceived;
    private bool _closingBySession;
    private readonly ViewerScaling _scaling;
    private H264Decoder? _h264;
    private WriteableBitmap? _surface;

    internal ViewerWindow(LanOperatorSession session, string clientName, Action onClipboardRefused, AppPreferences preferences, FreePlanGate? freePlan)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        InitializeComponent();
        Title = $"DeskLume — Tela de {clientName}";
        var canControl = session.GrantedScope.HasFlag(AccessScope.ControlInput);
        HeaderText.Text = canControl ? clientName : $"{clientName} — somente visualização";
        ControlCheckBox.IsChecked = canControl;
        ControlCheckBox.Visibility = canControl ? Visibility.Visible : Visibility.Collapsed;
        AttachInput();
        ArgumentNullException.ThrowIfNull(preferences);
        _scaling = preferences.Scaling;
        ApplyScaling();
        if (preferences.StartViewerFullScreen)
        {
            Loaded += (_, _) => OnFullScreenClick(this, new RoutedEventArgs());
        }

        if (session.CanShareClipboard)
        {
            // The technician's own copies only leave this PC when the remote screen is in use.
            _clipboard = new ClipboardSync(session, new WindowsClipboard(), () => IsActive, onClipboardRefused);
            Activated += (_, _) => _ = _clipboard.SendPendingAsync();
        }

        StartFreePlan(freePlan);
        _ = ReceiveAsync(_cancellation.Token);
    }

    /// <summary>Closes the window because the session already ended (does not send End again).</summary>
    public void CloseForEndedSession()
    {
        _closingBySession = true;
        Close();
    }

    private async Task ReceiveAsync(CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var windowStart = 0L;
        var framesInWindow = 0;
        try
        {
            await foreach (var frame in _session.ReadScreenFramesAsync(cancellationToken))
            {
                var (jpeg, picture) = await Task.Run(() => Decode(frame), cancellationToken);
                Interlocked.Add(ref _bytesReceived, frame.Data.Length);
                BitmapSource? bitmap = picture is null ? jpeg : Draw(picture);
                if (bitmap is null)
                {
                    _framesRejected++;
                    continue;
                }

                if (!ReferenceEquals(ScreenImage.Source, bitmap))
                {
                    ScreenImage.Source = bitmap;
                }

                if (_scaling == ViewerScaling.Original)
                {
                    ApplyScaling();
                }

                WaitingText.Visibility = Visibility.Collapsed;
                _framesShown++;
                framesInWindow++;
                var elapsed = stopwatch.ElapsedMilliseconds - windowStart;
                if (elapsed >= 1000)
                {
                    var fps = framesInWindow * 1000.0 / elapsed;
                    StatsText.Text =
                        $"{(frame.Format == ScreenFrameFormat.H264 ? "H.264" : "JPEG")} · {frame.Width}×{frame.Height} · {fps:0.0} quadros/s · {frame.Data.Length / 1024} KiB/quadro · " +
                        $"exibidos {_framesShown} · descartados {_framesRejected} · total {Interlocked.Read(ref _bytesReceived) / (1024 * 1024)} MiB";
                    windowStart = stopwatch.ElapsedMilliseconds;
                    framesInWindow = 0;
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException or PeerTransportException)
        {
        }
        finally
        {
            _h264?.Dispose();
            _h264 = null;
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            StatsText.Text = "Transmissão encerrada.";
        }
    }

    /// <summary>Runs on a pool thread; calls never overlap, so the H.264 decoder is used from one thread at a time.</summary>
    private (BitmapFrame? Jpeg, DecodedPicture? Picture) Decode(ScreenFrame frame)
    {
        if (frame.Format == ScreenFrameFormat.H264)
        {
            try
            {
                _h264 ??= new H264Decoder();
                return (null, _h264.Decode(frame.Data.Span, frame.Width, frame.Height));
            }
            catch (Exception exception) when (exception is MediaFoundationException or DllNotFoundException or EntryPointNotFoundException)
            {
                return (null, null);
            }
        }

        return (DecodeJpeg(frame), null);
    }

    private WriteableBitmap Draw(DecodedPicture picture)
    {
        if (_surface is null || _surface.PixelWidth != picture.Width || _surface.PixelHeight != picture.Height)
        {
            _surface = new WriteableBitmap(picture.Width, picture.Height, 96, 96, PixelFormats.Bgr32, null);
        }

        _surface.WritePixels(new Int32Rect(0, 0, picture.Width, picture.Height), picture.Bgra, picture.Width * 4, 0);
        return _surface;
    }

    private static BitmapFrame? DecodeJpeg(ScreenFrame frame)
    {
        if (frame.Format != ScreenFrameFormat.Jpeg)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(frame.Data.ToArray(), writable: false);
            var decoder = new JpegBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count != 1)
            {
                return null;
            }

            var bitmap = decoder.Frames[0];
            if (bitmap.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
            {
                return null;
            }

            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception exception) when (exception is FileFormatException or NotSupportedException or ArgumentException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>Original size means one remote pixel per physical pixel of this screen, whatever the Windows scaling.</summary>
    private void ApplyScaling()
    {
        var original = _scaling == ViewerScaling.Original;
        ScreenScroll.HorizontalScrollBarVisibility = original ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        ScreenScroll.VerticalScrollBarVisibility = original ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        ScreenImage.Stretch = _scaling switch
        {
            ViewerScaling.Stretch => Stretch.Fill,
            ViewerScaling.Original => Stretch.Fill,
            _ => Stretch.Uniform,
        };
        if (original && ScreenImage.Source is BitmapSource source)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            ScreenImage.Width = source.PixelWidth / dpi.DpiScaleX;
            ScreenImage.Height = source.PixelHeight / dpi.DpiScaleY;
        }
    }

    private async void OnEndClick(object sender, RoutedEventArgs e)
    {
        EndButton.IsEnabled = false;
        await _session.EndAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_cancellation.IsCancellationRequested)
        {
            _cancellation.Cancel();
        }

        if (!_closingBySession)
        {
            _ = _session.EndAsync().AsTask();
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        Dispose();
        base.OnClosed(e);
    }

    public void Dispose()
    {
        _freeTimer?.Stop();
        _clipboard?.Dispose();
        _cancellation.Cancel();
        _cancellation.Dispose();
        GC.SuppressFinalize(this);
    }
}
