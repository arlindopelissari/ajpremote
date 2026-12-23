using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;

namespace Ajp.Remote.Client;

public partial class ViewerWindow
{
    private const int HorizontalWheelMessage = 0x020E;
    private readonly HashSet<ushort> _heldKeys = [];
    private readonly HashSet<PointerButtonKind> _heldButtons = [];
    private uint _moveSequence;
    private (ushort X, ushort Y) _lastPosition;

    /// <summary>Commands stop during a Free pause; the session itself goes on and can be ended at any time.</summary>
    private bool IsControlling => ControlCheckBox.IsChecked == true && ControlCheckBox.Visibility == Visibility.Visible && !_freePaused;

    private void AttachInput()
    {
        ScreenArea.MouseMove += OnPointerMove;
        ScreenArea.MouseDown += OnPointerButton;
        ScreenArea.MouseUp += OnPointerButton;
        // Before the scroll bars of the original-size view: while controlling, the wheel belongs to the other PC.
        ScreenArea.PreviewMouseWheel += OnPointerWheel;
        ScreenArea.LostMouseCapture += (_, _) => ReleaseButtons();
        PreviewKeyDown += OnKey;
        PreviewKeyUp += OnKey;
        Deactivated += (_, _) => ReleaseHeld();
        Activated += (_, _) => ScreenArea.Focus();
        SourceInitialized += (_, _) => (PresentationSource.FromVisual(this) as HwndSource)?.AddHook(OnWindowMessage);
    }

    private void OnControlChanged(object sender, RoutedEventArgs e)
    {
        ReleaseHeld();
        ScreenArea.Focus();
    }

    private void OnFullScreenClick(object sender, RoutedEventArgs e)
    {
        var enter = WindowStyle != WindowStyle.None;
        // Leaving Maximized first is required for the borderless window to cover the taskbar.
        WindowState = WindowState.Normal;
        WindowStyle = enter ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        WindowState = enter ? WindowState.Maximized : WindowState.Normal;
        FullScreenButton.Content = enter ? "Sair da tela cheia" : "Tela cheia";
    }

    /// <summary>Maps to the image itself; while a button is held, positions outside are clamped to its edge.</summary>
    private bool TryGetPosition(MouseEventArgs e, out (ushort X, ushort Y) position)
    {
        position = _lastPosition;
        if (ScreenImage.Source is null || ScreenImage.ActualWidth < 1 || ScreenImage.ActualHeight < 1)
        {
            return false;
        }

        var point = e.GetPosition(ScreenImage);
        var x = point.X / ScreenImage.ActualWidth;
        var y = point.Y / ScreenImage.ActualHeight;
        if (_heldButtons.Count == 0 && (x is < 0 or > 1 || y is < 0 or > 1))
        {
            return false;
        }

        position = (
            (ushort)Math.Round(Math.Clamp(x, 0, 1) * ushort.MaxValue),
            (ushort)Math.Round(Math.Clamp(y, 0, 1) * ushort.MaxValue));
        _lastPosition = position;
        return true;
    }

    private void OnPointerMove(object sender, MouseEventArgs e)
    {
        // WPF also raises MouseMove when the picture changes under a still cursor; that is not the technician's input
        // and must not keep the remote PC's idle timer from running.
        var previous = _lastPosition;
        if (IsControlling && TryGetPosition(e, out var position) && position != previous)
        {
            Send(PeerChannel.PointerMotion, new PointerMove(++_moveSequence, position.X, position.Y));
        }
    }

    private void OnPointerButton(object sender, MouseButtonEventArgs e)
    {
        ScreenArea.Focus();
        PointerButtonKind? kind = e.ChangedButton switch
        {
            MouseButton.Left => PointerButtonKind.Left,
            MouseButton.Right => PointerButtonKind.Right,
            MouseButton.Middle => PointerButtonKind.Middle,
            MouseButton.XButton1 => PointerButtonKind.Back,
            MouseButton.XButton2 => PointerButtonKind.Forward,
            _ => null
        };
        if (!IsControlling || kind is not { } button || !TryGetPosition(e, out var position))
        {
            return;
        }

        var isPressed = e.ButtonState == MouseButtonState.Pressed;
        if (isPressed)
        {
            _heldButtons.Add(button);
            ScreenArea.CaptureMouse();
        }
        else if (!_heldButtons.Remove(button))
        {
            return;
        }

        Send(PeerChannel.Control, new PointerButton(button, isPressed, position.X, position.Y));
        if (_heldButtons.Count == 0)
        {
            ScreenArea.ReleaseMouseCapture();
        }

        e.Handled = true;
    }

    private void OnPointerWheel(object sender, MouseWheelEventArgs e)
    {
        if (IsControlling && TryGetPosition(e, out _))
        {
            SendWheel(e.Delta, isHorizontal: false);
            e.Handled = true;
        }
    }

    private IntPtr OnWindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // WPF has no horizontal wheel event.
        if (message == HorizontalWheelMessage && IsControlling && ScreenArea.IsMouseOver)
        {
            SendWheel(unchecked((short)((long)wParam >> 16)), isHorizontal: true);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void SendWheel(int delta, bool isHorizontal)
    {
        var limited = (short)Math.Clamp(delta, -2400, 2400);
        if (limited != 0)
        {
            Send(PeerChannel.Control, new PointerWheel(limited, isHorizontal));
        }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (!IsControlling)
        {
            return;
        }

        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.DeadCharProcessed => e.DeadCharProcessedKey,
            _ => e.Key
        };
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        e.Handled = true;
        if (virtualKey is < 0x08 or > 0xFE)
        {
            return;
        }

        var code = (ushort)virtualKey;
        if (e.IsDown)
        {
            _heldKeys.Add(code);
        }
        else if (!_heldKeys.Remove(code))
        {
            return;
        }

        Send(PeerChannel.Control, new KeyboardKey(code, e.IsDown));
    }

    private void ReleaseButtons()
    {
        foreach (var button in _heldButtons.ToArray())
        {
            _heldButtons.Remove(button);
            Send(PeerChannel.Control, new PointerButton(button, false, _lastPosition.X, _lastPosition.Y));
        }
    }

    /// <summary>Nothing stays pressed remotely when this window loses focus or control is switched off.</summary>
    private void ReleaseHeld()
    {
        ReleaseButtons();
        foreach (var key in _heldKeys.ToArray())
        {
            _heldKeys.Remove(key);
            Send(PeerChannel.Control, new KeyboardKey(key, false));
        }
    }

    private async void Send(PeerChannel channel, RemoteInputEvent input)
    {
        try
        {
            await _session.SendInputAsync(channel, RemoteInputCodec.Encode(input), CancellationToken.None);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or PeerTransportException or InvalidOperationException)
        {
            // The session ended; its own notification closes this window.
        }
    }
}
