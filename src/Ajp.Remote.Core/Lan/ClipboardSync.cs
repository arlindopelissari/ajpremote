using System.Threading.Channels;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;

namespace Ajp.Remote.Core.Lan;

/// <summary>Local clipboard, always accessed from the thread that created <see cref="ClipboardSync"/>.</summary>
public interface ILocalClipboard : IDisposable
{
    event EventHandler? Changed;

    /// <summary>Changes whenever any program changes the clipboard.</summary>
    uint Sequence { get; }

    /// <summary>Null when there is no text or its owner marked it as private.</summary>
    ValueTask<string?> ReadShareableTextAsync(CancellationToken cancellationToken);

    /// <summary>Replaces the clipboard unless it already holds exactly this text.</summary>
    ValueTask WriteTextAsync(string text, Func<bool> isStillAllowed, CancellationToken cancellationToken);
}

/// <summary>
/// Shares plain text copied during one session. Whatever was on the clipboard before it started is never sent.
/// Owns the clipboard adapter. Not thread-safe: continuations stay on the creating (UI) context.
/// </summary>
public sealed class ClipboardSync : IDisposable
{
    private readonly LanSessionBase _session;
    private readonly ILocalClipboard _clipboard;
    private readonly Func<bool> _canSendNow;
    private readonly Action _onTextRefused;
    private readonly CancellationTokenSource _cancellation = new();
    private uint _handledSequence;
    private bool _sending;
    private bool _disposed;

    public ClipboardSync(LanSessionBase session, ILocalClipboard clipboard, Func<bool> canSendNow, Action onTextRefused)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _canSendNow = canSendNow ?? throw new ArgumentNullException(nameof(canSendNow));
        _onTextRefused = onTextRefused ?? throw new ArgumentNullException(nameof(onTextRefused));
        _handledSequence = clipboard.Sequence;
        clipboard.Changed += OnClipboardChanged;
        Receiving = ReceiveAsync(_cancellation.Token);
    }

    internal Task Receiving { get; }

    /// <summary>Sends the newest local text if it was not handled yet and sending is currently appropriate.</summary>
    public async Task SendPendingAsync()
    {
        if (_sending || _disposed)
        {
            return;
        }

        _sending = true;
        try
        {
            while (!_disposed && _session.CanShareClipboard && _canSendNow() && _clipboard.Sequence != _handledSequence)
            {
                // Taken before reading: a change during the read is picked up by the next turn.
                _handledSequence = _clipboard.Sequence;
                var text = await _clipboard.ReadShareableTextAsync(_cancellation.Token);
                if (string.IsNullOrEmpty(text))
                {
                    continue;
                }

                if (!ClipboardTextCodec.CanEncode(text))
                {
                    _onTextRefused();
                    continue;
                }

                await _session.SendClipboardTextAsync(text, _cancellation.Token);
            }
        }
        catch (Exception exception) when (IsSessionEnd(exception))
        {
            // Session or permission ended: nothing else is shared.
        }
        finally
        {
            _sending = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _clipboard.Changed -= OnClipboardChanged;
        _cancellation.Cancel();
        _clipboard.Dispose();
        _cancellation.Dispose();
    }

    private async Task ReceiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var text in _session.ReadClipboardTextAsync(cancellationToken))
            {
                // Permission may end while this text waits for the clipboard.
                await _clipboard.WriteTextAsync(text, () => !_disposed && _session.CanShareClipboard, cancellationToken);
                // The received text must not be sent back.
                _handledSequence = _clipboard.Sequence;
            }
        }
        catch (Exception exception) when (IsSessionEnd(exception))
        {
        }
    }

    private void OnClipboardChanged(object? sender, EventArgs e) => _ = SendPendingAsync();

    private static bool IsSessionEnd(Exception exception) => exception is OperationCanceledException or ObjectDisposedException
        or UnauthorizedAccessException or ChannelClosedException or PeerTransportException;
}
