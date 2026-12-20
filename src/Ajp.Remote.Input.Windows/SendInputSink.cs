using System.Runtime.InteropServices;
using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Protocol;

namespace Ajp.Remote.Input.Windows;

/// <summary>
/// SendInput on the primary monitor, with the integrity level of the current user: it does not bypass
/// UAC/UIPI. Tracks what the remote side holds down so that it can always be released.
/// </summary>
public sealed partial class SendInputSink : IRemoteInputSink
{
    private static readonly HashSet<ushort> ExtendedKeys =
    [
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, // PgUp, PgDn, End, Home, arrows
        0x2C, 0x2D, 0x2E, // PrintScreen, Insert, Delete
        0x5B, 0x5C, 0x5D, // Win, Apps
        0x6F, 0x90, 0xA3, 0xA5 // Divide, NumLock, right Ctrl, right Alt
    ];

    private readonly object _sync = new();
    private readonly Func<NativeInput, bool> _send;
    private readonly HashSet<ushort> _heldKeys = [];
    private readonly HashSet<PointerButtonKind> _heldButtons = [];
    private uint? _lastMove;

    public SendInputSink()
        : this(SendNative)
    {
    }

    internal SendInputSink(Func<NativeInput, bool> send) => _send = send;

    public bool Apply(SessionAuthorization authorization, RemoteInputEvent input)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(input);
        lock (_sync)
        {
            authorization.EnsureActive(AccessScope.ViewScreen | AccessScope.ControlInput);
            switch (input)
            {
                case PointerMove move:
                    // Serial comparison: tolerates wrap-around, drops stale movement.
                    if (_lastMove is { } last && unchecked((int)(move.Sequence - last)) <= 0)
                    {
                        return true;
                    }

                    _lastMove = move.Sequence;
                    return _send(Mouse(MouseFlags.Move | MouseFlags.Absolute, move.X, move.Y));

                case PointerButton button:
                    if (!button.IsPressed && !_heldButtons.Contains(button.Button))
                    {
                        return true;
                    }

                    _send(Mouse(MouseFlags.Move | MouseFlags.Absolute, button.X, button.Y));
                    var buttonSent = _send(Button(button.Button, button.IsPressed));
                    Track(_heldButtons, button.Button, button.IsPressed, buttonSent);
                    return buttonSent;

                case PointerWheel wheel:
                    return _send(Mouse(wheel.IsHorizontal ? MouseFlags.HorizontalWheel : MouseFlags.Wheel, 0, 0, wheel.Delta));

                case KeyboardKey key:
                    if (!key.IsPressed && !_heldKeys.Contains(key.VirtualKey))
                    {
                        return true;
                    }

                    var keySent = _send(Key(key.VirtualKey, key.IsPressed));
                    Track(_heldKeys, key.VirtualKey, key.IsPressed, keySent);
                    return keySent;

                default:
                    return false;
            }
        }
    }

    public void ReleaseAll()
    {
        lock (_sync)
        {
            foreach (var key in _heldKeys)
            {
                _send(Key(key, isPressed: false));
            }

            foreach (var button in _heldButtons)
            {
                _send(Button(button, isPressed: false));
            }

            _heldKeys.Clear();
            _heldButtons.Clear();
            _lastMove = null;
        }
    }

    private static void Track<T>(HashSet<T> held, T item, bool isPressed, bool sent)
    {
        if (isPressed && sent)
        {
            held.Add(item);
        }
        else if (!isPressed && sent)
        {
            held.Remove(item);
        }
    }

    private static NativeInput Button(PointerButtonKind button, bool isPressed) => button switch
    {
        PointerButtonKind.Left => Mouse(isPressed ? MouseFlags.LeftDown : MouseFlags.LeftUp, 0, 0),
        PointerButtonKind.Right => Mouse(isPressed ? MouseFlags.RightDown : MouseFlags.RightUp, 0, 0),
        PointerButtonKind.Middle => Mouse(isPressed ? MouseFlags.MiddleDown : MouseFlags.MiddleUp, 0, 0),
        PointerButtonKind.Back => Mouse(isPressed ? MouseFlags.XDown : MouseFlags.XUp, 0, 0, 1),
        PointerButtonKind.Forward => Mouse(isPressed ? MouseFlags.XDown : MouseFlags.XUp, 0, 0, 2),
        _ => throw new ArgumentOutOfRangeException(nameof(button))
    };

    private static NativeInput Mouse(MouseFlags flags, int x, int y, int data = 0) => new()
    {
        Type = 0,
        Data = new InputUnion { Mouse = new MouseInput { X = x, Y = y, Data = data, Flags = flags } }
    };

    private static NativeInput Key(ushort virtualKey, bool isPressed) => new()
    {
        Type = 1,
        Data = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                VirtualKey = virtualKey,
                ScanCode = (ushort)MapVirtualKey(virtualKey, 0),
                Flags = (ExtendedKeys.Contains(virtualKey) ? 1u : 0u) | (isPressed ? 0u : 2u)
            }
        }
    };

    private static bool SendNative(NativeInput input) =>
        SendInput(1, [input], Marshal.SizeOf<NativeInput>()) == 1;

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint SendInput(uint count, [In] NativeInput[] inputs, int size);

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static partial uint MapVirtualKey(uint code, uint mapType);

    [Flags]
    internal enum MouseFlags : uint
    {
        None = 0,
        Move = 0x0001,
        LeftDown = 0x0002,
        LeftUp = 0x0004,
        RightDown = 0x0008,
        RightUp = 0x0010,
        MiddleDown = 0x0020,
        MiddleUp = 0x0040,
        XDown = 0x0080,
        XUp = 0x0100,
        Wheel = 0x0800,
        HorizontalWheel = 0x1000,
        Absolute = 0x8000
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeInput
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInput Mouse;

        [FieldOffset(0)]
        public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseInput
    {
        public int X;
        public int Y;
        public int Data;
        public MouseFlags Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }
}
