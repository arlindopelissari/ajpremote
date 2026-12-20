using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Media.Imaging;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;

namespace Ajp.Remote.OperatorApp;

/// <summary>
/// Read-only view of the client screen. Frames are decoded off the UI thread; a frame whose decoded
/// size differs from its authenticated header is discarded. Closing the window ends the session.
/// </summary>
public partial class ViewerWindow : Window, IDisposable
{
    private readonly LanOperatorSession _session;
    private readonly CancellationTokenSource _cancellation = new();
    private long _framesShown;
    private long _framesRejected;
    private long _bytesReceived;
    private bool _closingBySession;

    public ViewerWindow(LanOperatorSession session, string clientName)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        InitializeComponent();
        Title = $"AJP Remote — Tela de {clientName}";
        HeaderText.Text = $"{clientName} — {LanSessionMessages.DescribeScope(session.GrantedScope)}. O controle remoto ainda não está disponível nesta versão.";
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
                var bitmap = await Task.Run(() => Decode(frame), cancellationToken);
                Interlocked.Add(ref _bytesReceived, frame.Data.Length);
                if (bitmap is null)
                {
                    _framesRejected++;
                    continue;
                }

                ScreenImage.Source = bitmap;
                WaitingText.Visibility = Visibility.Collapsed;
                _framesShown++;
                framesInWindow++;
                var elapsed = stopwatch.ElapsedMilliseconds - windowStart;
                if (elapsed >= 1000)
                {
                    var fps = framesInWindow * 1000.0 / elapsed;
                    StatsText.Text =
                        $"{frame.Width}×{frame.Height} · {fps:0.0} quadros/s · {frame.Data.Length / 1024} KiB/quadro · " +
                        $"exibidos {_framesShown} · descartados {_framesRejected} · total {Interlocked.Read(ref _bytesReceived) / (1024 * 1024)} MiB";
                    windowStart = stopwatch.ElapsedMilliseconds;
                    framesInWindow = 0;
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException or PeerTransportException)
        {
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            StatsText.Text = "Transmissão encerrada.";
        }
    }

    private static BitmapFrame? Decode(ScreenFrame frame)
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
        _cancellation.Cancel();
        _cancellation.Dispose();
        GC.SuppressFinalize(this);
    }
}
