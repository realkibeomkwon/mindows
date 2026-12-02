using System.Windows.Interop;
using static Mindows.Native;

namespace Mindows;

/// <summary>Window placements behind the 윈도우 menu, and global shortcuts (Config.WindowShortcuts) for those in 이동 및 크기 조절.</summary>
static class WindowLayout
{
    /// <summary>Name and area as fractions (x, y, width, height) of the work area. Config.WindowShortcuts follows this order, then RestoreName.</summary>
    public static readonly (string Name, double X, double Y, double W, double H)[] Placements =
    {
        ("왼쪽 절반", 0, 0, .5, 1), ("오른쪽 절반", .5, 0, .5, 1), ("위쪽 절반", 0, 0, 1, .5), ("아래쪽 절반", 0, .5, 1, .5),
        ("왼쪽 위", 0, 0, .5, .5), ("오른쪽 위", .5, 0, .5, .5), ("왼쪽 아래", 0, .5, .5, .5), ("오른쪽 아래", .5, .5, .5, .5),
    };
    public const string RestoreName = "이전 크기로 복원";
    public static readonly string[] ShortcutNames = Placements.Select(p => p.Name).Append(RestoreName).ToArray();

    static Config? config;
    static HwndSource? hotkeys;
    /// <summary>Per Config.WindowShortcuts entry: RegisterHotKey refused it, usually because another app owns the combination.</summary>
    public static bool[] Failed { get; } = new bool[ShortcutNames.Length];

    public static void Start(Config c)
    {
        config = c;
        hotkeys = new HwndSource(new HwndSourceParameters("MindowsWindowShortcuts") { ParentWindow = new IntPtr(-3) }); // HWND_MESSAGE
        hotkeys.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
        {
            if (msg == 0x312 && (int)w >= 1 && (int)w <= ShortcutNames.Length) Run((int)w - 1); // WM_HOTKEY; the id is the index + 1
            return IntPtr.Zero;
        });
        Apply();
    }

    /// <summary>Registers the shortcuts again; off, it only lets go of them, so the settings recorder can receive them as keys.</summary>
    public static void Apply(bool register = true) => VirtualDesktops.Register(hotkeys!.Handle, config!.WindowShortcuts, Failed, register);

    static void Run(int i)
    {
        // As in VirtualDesktops.Switch: letting go of the shortcut's Alt or Win would otherwise open a menu or Start.
        keybd_event(0xE8, 0, 0, UIntPtr.Zero);
        keybd_event(0xE8, 0, 2, UIntPtr.Zero); // KEYEVENTF_KEYUP
        var h = GetForegroundWindow();
        if (!WindowTracker.IsAppWindow(h) || WindowTracker.Resolve(h) == null) return;
        if (i < Placements.Length) Place(h, Placements[i].X, Placements[i].Y, Placements[i].W, Placements[i].H);
        else Restore(h);
    }

    // Where each window was before the first placement since its last restore, for RestoreName.
    static readonly Dictionary<IntPtr, RECT> placedFrom = new();

    public static bool CanRestore(IntPtr h) => placedFrom.ContainsKey(h);

    public static void Restore(IntPtr h)
    {
        if (!placedFrom.Remove(h, out var r)) return;
        if (IsZoomed(h)) ShowWindow(h, SW_RESTORE);
        SetWindowPos(h, IntPtr.Zero, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>Restores the window from maximized or minimized and remembers its rectangle then, unless one is kept already.</summary>
    static void Unzoom(IntPtr h)
    {
        if (IsZoomed(h) || IsIconic(h)) ShowWindow(h, SW_RESTORE);
        GetWindowRect(h, out var r);
        foreach (var gone in placedFrom.Keys.Where(w => !IsWindow(w)).ToList()) placedFrom.Remove(gone);
        placedFrom.TryAdd(h, r);
    }

    /// <summary>Fits the window's visible frame to a fraction (x, y, width, height from 0 to 1) of its monitor's work area.</summary>
    public static void Place(IntPtr h, double x, double y, double w, double height)
    {
        Unzoom(h);
        var a = WorkAreas(h)[0];
        int W = a.Right - a.Left, H = a.Bottom - a.Top;
        int Px(double f) => a.Left + (int)Math.Round(W * f);
        int Py(double f) => a.Top + (int)Math.Round(H * f);
        SetVisibleBounds(h, new RECT { Left = Px(x), Top = Py(y), Right = Px(x + w), Bottom = Py(y + height) });
    }

    public static void Center(IntPtr h)
    {
        Unzoom(h);
        var (a, f) = (WorkAreas(h)[0], VisibleBounds(h));
        int w = f.Right - f.Left, height = f.Bottom - f.Top;
        int left = a.Left + (a.Right - a.Left - w) / 2, top = Math.Max(a.Top, a.Top + (a.Bottom - a.Top - height) / 2);
        SetVisibleBounds(h, new RECT { Left = left, Top = top, Right = left + w, Bottom = top + height });
    }

    /// <summary>Moves the window to the next monitor, keeping its place and size relative to the work area; maximized stays maximized.</summary>
    public static void MoveToNextDisplay(IntPtr h)
    {
        var zoomed = IsZoomed(h);
        Unzoom(h);
        var areas = WorkAreas(h);
        RECT from = areas[0], to = areas[1], f = VisibleBounds(h);
        int X(int v) => to.Left + (int)Math.Round((v - from.Left) * (double)(to.Right - to.Left) / (from.Right - from.Left));
        int Y(int v) => to.Top + (int)Math.Round((v - from.Top) * (double)(to.Bottom - to.Top) / (from.Bottom - from.Top));
        var target = new RECT { Left = X(f.Left), Top = Y(f.Top), Right = X(f.Right), Bottom = Y(f.Bottom) };
        // Crossing to a monitor with another DPI, the app resizes itself to Windows' suggestion; the second call puts it back.
        SetVisibleBounds(h, target);
        SetVisibleBounds(h, target);
        if (zoomed) ShowWindow(h, SW_MAXIMIZE);
    }
}
