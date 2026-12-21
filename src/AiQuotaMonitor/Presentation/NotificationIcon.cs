using AiQuotaMonitor.Services;
using System.Drawing;
using System.Runtime.InteropServices;

namespace AiQuotaMonitor.Presentation;

// The owning WPF HWND remains alive while hidden. The (HWND, id) pair is unique to this instance.
internal sealed class NotificationIcon : IDisposable
{
    public const int Callback = 0x8000 + 71;
    private const uint Add = 0, Modify = 1, Delete = 2, SetVersion = 4;
    private const uint IconId = 1;
    private readonly Icon _icon;
    private Data _data;
    private bool _registered, _versionSet, _disposed;
    public bool AccessDenied { get; private set; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Data
    {
        public int Size;
        public IntPtr Window;
        public uint Id, Flags, Message;
        public IntPtr IconHandle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Identifier
    {
        public int Size;
        public IntPtr Window;
        public uint Id;
        public Guid Guid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", ExactSpelling = true, SetLastError = true)]
    private static extern bool Notify(uint command, ref Data data);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int Shell_NotifyIconGetRect(ref Identifier id, out Bounds bounds);

    public NotificationIcon(IntPtr handle, Icon icon, string title)
    {
        _icon = icon;
        _data = new Data
        {
            Size = Marshal.SizeOf<Data>(), Window = handle, Id = IconId,
            Flags = 1 | 2 | 4 | 128, // NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP
            Message = Callback, IconHandle = icon.Handle, Tip = title,
            Version = 4, Info = "", InfoTitle = ""
        };
    }

    public bool EnsureRegistered()
    {
        if (_disposed) return false;
        AccessDenied = false;
        if (_registered && _versionSet && Locate()) return true;
        // A fresh icon needs NIM_ADD. Probe our own id only when recovering a previous registration.
        _registered = (_registered && Notify(Modify, ref _data)) || Notify(Add, ref _data);
        _versionSet = _registered && Notify(SetVersion, ref _data);
        if (!_versionSet)
        {
            var code = Marshal.GetLastPInvokeError();
            AccessDenied = code == 5;
            App.Log.Record(_registered ? Operation.TrayVersion : Operation.TrayAdd,
                AccessDenied ? new UnauthorizedAccessException() : new InvalidOperationException(), code);
            return false;
        }
        return Locate();
    }

    public bool Locate()
    {
        if (!_registered || _disposed) return false;
        var id = new Identifier { Size = Marshal.SizeOf<Identifier>(), Window = _data.Window, Id = IconId };
        int result = Shell_NotifyIconGetRect(ref id, out var rect);
        if (result >= 0 && rect.Right > rect.Left && rect.Bottom > rect.Top) return true;
        App.Log.Record(Operation.TrayLocate, new InvalidOperationException(), result);
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (_registered) Notify(Delete, ref _data); }
        finally { _icon.Dispose(); }
    }
}
