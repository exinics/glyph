using System.Runtime.InteropServices;

namespace Glyph.Desktop;

/// Auto-hides the Windows taskbar while Glyph runs (if you choose), and puts it back on quit.
internal static class Taskbar
{
    [StructLayout(LayoutKind.Sequential)]
    struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage, uEdge; public Native.RECT rc; public IntPtr lParam; }
    [DllImport("shell32.dll")] static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);
    const uint ABM_GETSTATE = 4, ABM_SETSTATE = 10;
    const int ABS_AUTOHIDE = 1, ABS_ALWAYSONTOP = 2;
    const string Marker = "taskbar_autohide_by_glyph";

    static APPBARDATA Data() => new() { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = Glyph.Data.Tray.ExplorerTray() };

    static bool AutoHide
    {
        get { var d = Data(); return ((long)SHAppBarMessage(ABM_GETSTATE, ref d) & ABS_AUTOHIDE) != 0; }
        set { var d = Data(); d.lParam = (IntPtr)(value ? ABS_AUTOHIDE : ABS_ALWAYSONTOP); SHAppBarMessage(ABM_SETSTATE, ref d); }
    }

    static bool ChangedByUs
    {
        get => File.Exists(Paths.State) && File.ReadAllText(Paths.State).Contains(Marker);
        set
        {
            Directory.CreateDirectory(Paths.Logs);
            var lines = File.Exists(Paths.State) ? File.ReadAllLines(Paths.State).Where(l => l != Marker).ToList() : new List<string>();
            if (value) lines.Add(Marker);
            File.WriteAllLines(Paths.State, lines);
        }
    }

    const string HiddenMarker = "taskbar_hidden_by_glyph";
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);

    static IEnumerable<IntPtr> Bars()
    {
        var main = Glyph.Data.Tray.ExplorerTray();
        if (main != IntPtr.Zero) yield return main;
        IntPtr h = IntPtr.Zero;
        while ((h = Native.FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero) yield return h;
    }

    static bool Marked(string m) => File.Exists(Paths.State) && File.ReadAllLines(Paths.State).Contains(m);
    static void Mark(string m, bool on)
    {
        Directory.CreateDirectory(Paths.Logs);
        var lines = File.Exists(Paths.State) ? File.ReadAllLines(Paths.State).Where(l => l != m).ToList() : new List<string>();
        if (on) lines.Add(m);
        File.WriteAllLines(Paths.State, lines);
    }

    /// "bar" = hide Windows' taskbar only on screens that show a Glyph bar (the others keep theirs), "every" = on all.
    public static volatile string Where = "bar";
    static List<Rectangle>? barScreens;   // null = not known yet (Glyph just started): "bar" waits for it
    static readonly object gate = new();

    /// The screens (bounds) that show a Glyph bar now.
    public static void SetBarScreens(IEnumerable<Rectangle> screens) { lock (gate) barScreens = screens.ToList(); }

    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);

    /// The screen a taskbar belongs to (the nearest: an auto-hidden one sits mostly past the screen's edge).
    static Rectangle? ScreenOf(IntPtr b)
    {
        var m = MonitorFromWindow(b, 2 /* MONITOR_DEFAULTTONEAREST */);
        return Screens.All().FirstOrDefault(s => s.Handle == m)?.Bounds;
    }

    static bool OnBarScreen(IntPtr b)
    {
        var s = ScreenOf(b);
        lock (gate) return barScreens == null || barScreens.Count == 0 || s == null || barScreens.Contains(s.Value);
    }

    /// Which taskbars "hide" hides: all of them, or (Where = "bar") those on a screen with a Glyph bar.
    static bool ToHide(IntPtr b) => Where != "bar" || OnBarScreen(b);
    static bool Waiting { get { lock (gate) return Where == "bar" && barScreens == null; } }

    /// The strips Windows' taskbars keep free on `screen` right now (screen pixels), as the work area the desktop lays
    /// out in sees them: a shown taskbar (unless it auto-hides: then it keeps nothing), and a taskbar Glyph hid that
    /// still keeps its strip (`hidden`). The Design page's preview uses this to lay out like the desktop does.
    public static List<(Rectangle strip, bool hidden)> Reserved(Rectangle screen)
    {
        var list = new List<(Rectangle, bool)>();
        try
        {
            bool autoHide = AutoHide;
            foreach (var b in Bars())
            {
                if (!Native.GetWindowRect(b, out var r) || ScreenOf(b) != screen) continue;
                var rr = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                rr.Intersect(screen);
                if (rr.Width <= 0 || rr.Height <= 0 || Math.Min(rr.Width, rr.Height) > Math.Max(screen.Width, screen.Height) / 3) continue;
                if (Native.IsWindowVisible(b)) { if (!autoHide) list.Add((rr, false)); }
                else if (HiddenStrip(screen) is Rectangle hs) list.Add((hs, true));
            }
        }
        catch { }
        return list;
    }

    /// While a hidden taskbar still keeps its strip free (Windows' auto-hide is off because another screen's taskbar
    /// stays as it is): that strip on `screen`, in screen pixels. The bar on the same edge moves into it.
    public static Rectangle? HiddenStrip(Rectangle screen)
    {
        try
        {
            if (!Marked(HiddenMarker) || AutoHide) return null;
            foreach (var b in Bars())
            {
                if (Native.IsWindowVisible(b) || !Native.GetWindowRect(b, out var r)) continue;
                var rr = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                if (rr.Width <= 0 || rr.Height <= 0 || ScreenOf(b) != screen) continue;
                rr.Intersect(screen);
                return rr;
            }
        }
        catch { }
        return null;
    }

    /// "hide": called every second, because Windows shows the taskbar again now and then (e.g. the Win key).
    public static void Enforce(string mode)
    {
        if (mode != "hide" || Waiting) return;
        foreach (var b in Bars()) if (ToHide(b) && Native.IsWindowVisible(b)) ShowWindow(b, 0);
    }

    public static void Apply(string mode)
    {
        try
        {
            if (mode == "hide")
            {
                if (Waiting) return;   // which screens have a bar isn't known yet: decided once it is
                var all = Bars().ToList();
                var keep = all.Where(b => !ToHide(b)).ToList();
                if (keep.Count == 0) { if (!AutoHide) { AutoHide = true; ChangedByUs = true; } }   // frees the space it reserves
                else if (AutoHide && ChangedByUs) { AutoHide = false; ChangedByUs = false; Log.Write("taskbar auto-hide off again (another screen keeps its taskbar)"); }
                foreach (var b in all) ShowWindow(b, keep.Contains(b) ? 5 : 0);
                if (!Marked(HiddenMarker)) { Mark(HiddenMarker, true); Log.Write(keep.Count == 0 ? "taskbar hidden" : $"taskbar hidden on the screens with a Glyph bar ({keep.Count} kept)"); }
                return;
            }
            if (Marked(HiddenMarker)) { foreach (var b in Bars()) ShowWindow(b, 5); Mark(HiddenMarker, false); Log.Write("taskbar shown"); }
            bool want = mode == "autohide";
            if (want && !AutoHide) { AutoHide = true; ChangedByUs = true; Log.Write("taskbar set to auto-hide"); }
            else if (!want && AutoHide && ChangedByUs) { AutoHide = false; ChangedByUs = false; Log.Write("taskbar shown again"); }
        }
        catch (Exception e) { Log.Write("taskbar: " + e.Message); }
    }

    public static void Restore()
    {
        try
        {
            if (Marked(HiddenMarker)) { foreach (var b in Bars()) ShowWindow(b, 5); Mark(HiddenMarker, false); }
            if (ChangedByUs) { AutoHide = false; ChangedByUs = false; }
        }
        catch { }
    }
}
