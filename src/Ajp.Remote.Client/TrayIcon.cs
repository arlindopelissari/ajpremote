using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Ajp.Remote.Client;

/// <summary>
/// The notification-area icon through Shell_NotifyIcon directly, so the app does not carry Windows Forms just for it.
/// Left click opens the window; right click shows Abrir/Sair. The icon comes back if Explorer restarts.
/// </summary>
internal sealed partial class TrayIcon : IDisposable
{
    private const int CallbackMessage = 0x8000 + 1; // WM_APP + 1
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;
    private const int WmNull = 0x0000;
    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const uint NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10;
    private const uint NiifInfo = 0x1;
    private const uint MfString = 0x0;
    private const uint TpmReturnCmd = 0x100, TpmRightButton = 0x2;
    private const int OpenCommand = 1, ExitCommand = 2;

    private readonly HwndSource _window;
    private readonly IntPtr _icon;
    private readonly bool _ownsIcon;
    private readonly string _tip;
    private readonly Action _open;
    private readonly Action _exit;
    private readonly uint _taskbarCreated;
    private bool _disposed;

    public TrayIcon(string tip, Action open, Action exit)
    {
        _tip = tip;
        _open = open;
        _exit = exit;
        // A hidden top-level window (not message-only) so it also receives Explorer's TaskbarCreated broadcast.
        _window = new HwndSource(new HwndSourceParameters("DeskLumeTray") { Width = 0, Height = 0, WindowStyle = 0 });
        _window.AddHook(OnMessage);
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        _icon = Environment.ProcessPath is { } path && ExtractIconExW(path, 0, IntPtr.Zero, out var small, 1) > 0 && small != IntPtr.Zero
            ? small
            : IntPtr.Zero;
        _ownsIcon = _icon != IntPtr.Zero;
        if (!_ownsIcon)
        {
            _icon = LoadIconW(IntPtr.Zero, 32512); // IDI_APPLICATION
        }

        Add();
    }

    public void ShowInfo(string title, string text)
    {
        var data = Create(NifInfo);
        data.SetInfo(title, text);
        data.dwInfoFlags = NiifInfo;
        _ = ShellNotifyIconW(NimModify, ref data);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var data = Create(0);
        _ = ShellNotifyIconW(NimDelete, ref data);
        _window.RemoveHook(OnMessage);
        _window.Dispose();
        if (_ownsIcon)
        {
            _ = DestroyIcon(_icon);
        }
    }

    private void Add()
    {
        var data = Create(NifMessage | NifIcon | NifTip);
        data.uCallbackMessage = CallbackMessage;
        data.hIcon = _icon;
        data.SetTip(_tip);
        _ = ShellNotifyIconW(NimAdd, ref data);
    }

    private NotifyIconData Create(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = _window.Handle,
        uID = 1,
        uFlags = flags,
    };

    private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == CallbackMessage)
        {
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case WmLButtonUp:
                    _open();
                    handled = true;
                    break;
                case WmRButtonUp:
                    ShowMenu(hwnd);
                    handled = true;
                    break;
            }
        }
        else if (_taskbarCreated != 0 && message == (int)_taskbarCreated)
        {
            Add();
        }

        return IntPtr.Zero;
    }

    private void ShowMenu(IntPtr hwnd)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            _ = AppendMenuW(menu, MfString, OpenCommand, "Abrir");
            _ = AppendMenuW(menu, MfString, ExitCommand, "Sair");
            _ = GetCursorPos(out var point);
            // Required so the menu closes when the user clicks elsewhere.
            _ = SetForegroundWindow(hwnd);
            var command = TrackPopupMenu(menu, TpmReturnCmd | TpmRightButton, point.X, point.Y, 0, hwnd, IntPtr.Zero);
            _ = PostMessageW(hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);
            if (command == OpenCommand)
            {
                _open();
            }
            else if (command == ExitCommand)
            {
                _exit();
            }
        }
        finally
        {
            _ = DestroyMenu(menu);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uTimeoutOrVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;

        public void SetTip(string text)
        {
            fixed (char* target = szTip)
            {
                Copy(text, target, 128);
            }
        }

        public void SetInfo(string title, string text)
        {
            fixed (char* target = szInfoTitle)
            {
                Copy(title, target, 64);
            }

            fixed (char* target = szInfo)
            {
                Copy(text, target, 256);
            }
        }

        private static void Copy(string text, char* target, int capacity)
        {
            var length = Math.Min(text.Length, capacity - 1);
            text.AsSpan(0, length).CopyTo(new Span<char>(target, capacity));
            target[length] = '\0';
        }
    }

    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShellNotifyIconW(uint message, ref NotifyIconData data);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ExtractIconExW(string file, int index, IntPtr large, out IntPtr small, uint count);

    [LibraryImport("user32.dll")]
    private static partial IntPtr LoadIconW(IntPtr instance, IntPtr name);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr icon);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string name);

    [LibraryImport("user32.dll")]
    private static partial IntPtr CreatePopupMenu();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenuW(IntPtr menu, uint flags, nint id, string text);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(IntPtr menu);

    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr window, IntPtr rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
