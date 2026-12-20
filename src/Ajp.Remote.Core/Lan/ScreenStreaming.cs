using System.Diagnostics;
using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;

namespace Ajp.Remote.Core.Lan;

/// <summary>An encoded capture of the local screen. Implementations must not capture outside calls.</summary>
public sealed record EncodedScreenImage(ScreenFrameFormat Format, int Width, int Height, ReadOnlyMemory<byte> Data);

/// <summary>Captures and encodes the local screen on demand.</summary>
public interface IScreenFrameSource : IAsyncDisposable
{
    /// <summary>Returns the current screen, or null when unchanged since the previous call.</summary>
    ValueTask<EncodedScreenImage?> CaptureAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Same, preferring <paramref name="preferred"/>. A source may still return JPEG (for example, when this Windows
    /// has no H.264 encoder); the viewer accepts both once it announced H.264.
    /// </summary>
    ValueTask<EncodedScreenImage?> CaptureAsync(ScreenFrameFormat preferred, CancellationToken cancellationToken) =>
        CaptureAsync(cancellationToken);
}

/// <summary>Capture or encoding failed locally (for example, the desktop is not accessible).</summary>
public sealed class ScreenCaptureException : Exception
{
    public ScreenCaptureException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed record ScreenStreamOptions
{
    public static readonly ScreenStreamOptions Default = new();

    /// <summary>Minimum interval between JPEG captures (default ≈ 8 fps).</summary>
    public TimeSpan FrameInterval { get; init; } = TimeSpan.FromMilliseconds(125);

    /// <summary>Minimum interval between H.264 captures (default ≈ 30 fps); only changes are sent, so a still screen costs nothing.</summary>
    public TimeSpan H264FrameInterval { get; init; } = TimeSpan.FromMilliseconds(33);

    /// <summary>Above this many locally buffered bytes, frames are skipped instead of queued.</summary>
    public ulong MaximumBufferedBytes { get; init; } = 256 * 1024;
}

/// <summary>
/// Sends captures only while the <see cref="SessionAuthorization"/> is active with
/// <see cref="AccessScope.ViewScreen"/>; authorization is checked before every capture and every send.
/// </summary>
internal static class ScreenStreamer
{
    /// <summary>Returns null when stopped normally, or "capture_failed".</summary>
    public static async Task<string?> RunAsync(
        IScreenFrameSource source,
        SessionAuthorization authorization,
        IPeerTransport transport,
        ScreenStreamOptions options,
        Action onFrameSent,
        CancellationToken sessionToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, authorization.Ended);
        var token = linked.Token;
        uint frameId = 0;
        // Only a viewer that announced H.264 gets it; older viewers would discard it and show nothing.
        var preferred = transport.PeerAcceptsH264Screen ? ScreenFrameFormat.H264 : ScreenFrameFormat.Jpeg;
        var interval = preferred == ScreenFrameFormat.H264 ? options.H264FrameInterval : options.FrameInterval;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var started = Stopwatch.GetTimestamp();
                authorization.EnsureActive(AccessScope.ViewScreen);
                if (transport.GetBufferedAmount(PeerChannel.ScreenFrames) <= options.MaximumBufferedBytes)
                {
                    var image = await source.CaptureAsync(preferred, token).ConfigureAwait(false);
                    if (image is not null && (image.Format == ScreenFrameFormat.Jpeg || image.Format == preferred))
                    {
                        authorization.EnsureActive(AccessScope.ViewScreen);
                        var frame = new ScreenFrame(++frameId, image.Format, image.Width, image.Height, image.Data);
                        foreach (var chunk in ScreenFrameCodec.Split(frame))
                        {
                            token.ThrowIfCancellationRequested();
                            await transport.SendAsync(PeerChannel.ScreenFrames, chunk, token).ConfigureAwait(false);
                        }

                        onFrameSent();
                    }
                }

                var remaining = interval - Stopwatch.GetElapsedTime(started);
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session ended or consent revoked/expired: capture stops immediately.
        }
        catch (PeerTransportException)
        {
            // Transport loss is handled (and reported) by the session itself.
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (ScreenCaptureException)
        {
            return "capture_failed";
        }

        return null;
    }
}
