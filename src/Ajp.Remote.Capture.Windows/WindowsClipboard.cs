using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Ajp.Remote.Core.Lan;

namespace Ajp.Remote.Capture.Windows;

/// <summary>
/// Plain-text access to the Windows clipboard. Requires an STA thread with a message loop. Another program may hold the
/// clipboard open for a moment, so every access is retried briefly and then abandoned.
/// </summary>
public sealed partial class WindowsClipboard : ILocalClipboard
{
    private const int ClipboardUpdateMessage = 0x031D;
    private const int OpenAttempts = 5;
    private static readonly IntPtr MessageOnlyParent = new(-3);
    private static readonly TimeSpan OpenRetryDelay = TimeSpan.FromMilliseconds(40);
    private readonly HwndSource _window;
    private bool _disposed;

    public WindowsClipboard()
    {
        _window = new HwndSource(new HwndSourceParameters("AjpRemoteClipboard") { ParentWindow = MessageOnlyParent, WindowStyle = 0 });
        _window.AddHook(OnWindowMessage);
        AddClipboardFormatListener(_window.Handle);
    }

    public event EventHandler? Changed;

    public uint Sequence => GetClipboardSequenceNumber();

    public async ValueTask<string?> ReadShareableTextAsync(CancellationToken cancellationToken)
    {
        string? text = null;
        await RetryAsync(
            () =>
            {
                var data = Clipboard.GetDataObject();
                text = data is null || IsMarkedPrivate(data) || !data.GetDataPresent(DataFormats.UnicodeText)
                    ? null
                    : data.GetData(DataFormats.UnicodeText) as string;
            },
            cancellationToken);
        return text;
    }

    public ValueTask WriteTextAsync(string text, Func<bool> isStillAllowed, CancellationToken cancellationToken) => RetryAsync(
        () =>
        {
            if (isStillAllowed() && !(Clipboard.ContainsText() && string.Equals(Clipboard.GetText(), text, StringComparison.Ordinal)))
            {
                Clipboard.SetText(text);
            }
        },
        cancellationToken);

    /// <summary>Formats Windows documents, and password managers use, to keep content out of other tools.</summary>
    public static bool IsMarkedPrivate(IDataObject data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") ||
            data.GetDataPresent("Clipboard Viewer Ignore") ||
            IsDenied(data, "CanIncludeInClipboardHistory") ||
            IsDenied(data, "CanUploadToCloudClipboard");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RemoveClipboardFormatListener(_window.Handle);
        _window.Dispose();
    }

    private static bool IsDenied(IDataObject data, string format) =>
        // Fail closed: a marker that cannot be read counts as a refusal.
        data.GetDataPresent(format) &&
        (data.GetData(format) is not MemoryStream { Length: >= 4 } stream || BitConverter.ToInt32(stream.ToArray(), 0) == 0);

    private static async ValueTask RetryAsync(Action access, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= OpenAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                access();
                return;
            }
            catch (ExternalException)
            {
                await Task.Delay(OpenRetryDelay, cancellationToken);
            }
        }
    }

    private IntPtr OnWindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == ClipboardUpdateMessage)
        {
            handled = true;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return IntPtr.Zero;
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AddClipboardFormatListener(IntPtr window);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveClipboardFormatListener(IntPtr window);
}
