using System.Runtime.InteropServices;

namespace Glyph.Ui;

/// The windows behind one of the bar's task buttons (a program with several windows open), like Windows' taskbar
/// shows them: a live picture of each (DWM thumbnails), its title, and a close button. Click one to bring it to the
/// front, × or a middle-click to close it. Opens next to the button; closes once the mouse has left both a moment.
/// Never takes the keyboard. UI thread only.
internal sealed class TaskPeek : Form
{
    /// Open now (read by the render thread, so moving to another button swaps the list at once).
    public static volatile bool IsOpen;
    static TaskPeek? open;

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int W, H; }
    [StructLayout(LayoutKind.Sequential)]
    struct THUMBPROPS
    {
        public int Flags;
        public RECT Dest, Source;
        public byte Opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool Visible;
        [MarshalAs(UnmanagedType.Bool)] public bool ClientOnly;
    }
    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
    [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref THUMBPROPS p);
    [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out SIZE size);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    [StructLayout(LayoutKind.Sequential)] struct WINDOWPLACEMENT { public int Length, Flags, ShowCmd; public Point Min, Max; public RECT Normal; }
    [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT p);

    sealed class Item
    {
        public IntPtr Window, Thumb;
        public string Title = "";
        public Bitmap? Icon;
        public Rectangle Cell, Picture, Close;
        public bool Minimised;
    }

    readonly List<Item> items = new();
    readonly string key;
    Rectangle anchor;
    readonly string edge;
    readonly float scale;
    readonly int thumbW;
    int hover = -1, hoverClose = -1;
    double awaySince = -1;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 80 };
    readonly Color bg, surface, raised, line, text, dim, accent;
    readonly Font font;

    /// `kind`: "hover" (opens after the bar's delay; already open for these windows = stays) or "click" (toggles).
    /// `rect`: the button on screen (pixels); `edge`: where the bar is (top, bottom, left, right).
    public static void Show(string kind, IReadOnlyList<IntPtr> windows, Rectangle rect, string edge, int width)
    {
        var list = windows.Where(Native.IsWindow).ToList();
        var key = string.Join(",", list.Select(h => h.ToInt64()));
        if (open != null && !open.IsDisposed && open.key == key)
        {
            if (kind == "click") { open.Close(); return; }
            open.anchor = rect; open.awaySince = -1;
            return;
        }
        open?.Close();
        if (list.Count == 0) return;
        var p = new TaskPeek(list, key, rect, edge, width);
        open = p;
        IsOpen = true;
        p.Show();
    }

    public static void Hide_() { open?.Close(); }

    TaskPeek(List<IntPtr> windows, string key, Rectangle anchor, string edge, int width)
    {
        this.key = key; this.anchor = anchor; this.edge = edge;
        scale = Glyph.Desktop.Screens.ScaleAt(anchor.X + anchor.Width / 2, anchor.Y + anchor.Height / 2);
        thumbW = (int)(Math.Clamp(width, 80, 600) * scale);
        Color C(string n, Color f) { var t = Prompt.Theme; if (t == null) return f; var c = t[n]; return Color.FromArgb(c.R, c.G, c.B); }
        bg = C("bg", Color.FromArgb(20, 20, 20)); surface = C("surface", Color.FromArgb(32, 32, 32)); raised = C("raised", Color.FromArgb(44, 44, 44));
        line = C("line", Color.DimGray); text = C("text", Color.Gainsboro); dim = C("dim", Color.Gray); accent = C("accent", Color.SteelBlue);
        var ui = Prompt.Theme?.Options.Ui.Font ?? "Segoe UI";
        font = new Font(Prompt.Family(ui), 9.5f * scale, GraphicsUnit.Point);
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        BackColor = bg; DoubleBuffered = true; Text = "Glyph windows";
        foreach (var h in windows)
            items.Add(new Item { Window = h, Title = Native.GetWindowTextOf(h), Minimised = Native.IsIconic(h), Icon = Glyph.Data.Tasks.Icon(h) is { } ic ? new Bitmap(ic) : null });
        timer.Tick += (_, _) => Tick();
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80 /* TOOLWINDOW */ | 0x08000000 /* NOACTIVATE */ | 0x8 /* TOPMOST */;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2; DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, 4);
        foreach (var it in items) if (!it.Minimised && DwmRegisterThumbnail(Handle, it.Window, out var t) == 0) it.Thumb = t;
        Arrange();
        timer.Start();
    }

    /// The size of a window's picture: its own shape, fitted into the cell.
    Size PictureSize(Item it)
    {
        float w = 16, h = 10;
        if (it.Thumb != IntPtr.Zero && DwmQueryThumbnailSourceSize(it.Thumb, out var s) == 0 && s.W > 40 && s.H > 40) { w = s.W; h = s.H; }
        else
        {
            var wp = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (GetWindowPlacement(it.Window, ref wp) && wp.Normal.R - wp.Normal.L > 40) { w = wp.Normal.R - wp.Normal.L; h = wp.Normal.B - wp.Normal.T; }
        }
        float maxH = thumbW * 0.75f;
        float k = Math.Min(thumbW / w, maxH / h);
        return new Size(Math.Max(8, (int)(w * k)), Math.Max(8, (int)(h * k)));
    }

    void Arrange()
    {
        int pad = (int)(10 * scale), gap = (int)(8 * scale), titleH = (int)(font.GetHeight() + 8 * scale);
        bool across = edge is "top" or "bottom";
        int cellW = thumbW + 2 * pad, cellH = titleH + (int)(thumbW * 0.75f) + 2 * pad;
        int x = gap, y = gap;
        foreach (var it in items)
        {
            it.Cell = new Rectangle(x, y, cellW, cellH);
            var ps = PictureSize(it);
            it.Picture = new Rectangle(x + pad + (thumbW - ps.Width) / 2, y + pad + titleH + ((int)(thumbW * 0.75f) - ps.Height) / 2, ps.Width, ps.Height);
            int cs = (int)(20 * scale);
            it.Close = new Rectangle(x + cellW - pad - cs, y + pad - (int)(2 * scale), cs, cs);
            if (across) x += cellW + gap; else y += cellH + gap;
        }
        int w = across ? x : cellW + 2 * gap, h = across ? cellH + 2 * gap : y;
        // next to the button, kept on its screen
        var work = Screen.FromRectangle(anchor).WorkingArea;
        var bounds = Screen.FromRectangle(anchor).Bounds;
        int off = (int)(8 * scale);
        int px = edge switch { "left" => anchor.Right + off, "right" => anchor.Left - off - w, _ => anchor.X + anchor.Width / 2 - w / 2 };
        int py = edge switch { "top" => anchor.Bottom + off, "bottom" => anchor.Top - off - h, _ => anchor.Y + anchor.Height / 2 - h / 2 };
        px = Math.Clamp(px, bounds.Left + off, Math.Max(bounds.Left + off, bounds.Right - w - off));
        py = Math.Clamp(py, bounds.Top + off, Math.Max(bounds.Top + off, bounds.Bottom - h - off));
        _ = work;
        Bounds = new Rectangle(px, py, w, h);
        foreach (var it in items)
        {
            if (it.Thumb == IntPtr.Zero) continue;
            var p = new THUMBPROPS
            {
                Flags = 0x1 | 0x4 | 0x8 | 0x10,   // destination, opacity, visible, client area only
                Dest = new RECT { L = it.Picture.Left, T = it.Picture.Top, R = it.Picture.Right, B = it.Picture.Bottom },
                Opacity = 255, Visible = true, ClientOnly = false,
            };
            DwmUpdateThumbnailProperties(it.Thumb, ref p);
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        using (var border = new Pen(line)) g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        int pad = (int)(10 * scale);
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (i == hover) using (var b = new SolidBrush(raised)) g.FillRectangle(b, it.Cell);
            int iconS = (int)(16 * scale);
            int tx = it.Cell.X + pad;
            if (it.Icon != null) { g.DrawImage(it.Icon, tx, it.Cell.Y + pad, iconS, iconS); tx += iconS + (int)(6 * scale); }
            var titleBox = new Rectangle(tx, it.Cell.Y + pad - (int)(1 * scale), it.Close.Left - tx - (int)(4 * scale), (int)font.GetHeight() + 4);
            TextRenderer.DrawText(g, it.Title.Length > 0 ? it.Title : "(untitled)", font, titleBox, i == hover ? text : dim, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter);
            if (i == hover)
            {
                if (hoverClose == i) using (var cb = new SolidBrush(Color.FromArgb(196, 43, 28))) g.FillRectangle(cb, it.Close);
                TextRenderer.DrawText(g, "✕", font, it.Close, hoverClose == i ? Color.White : text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            if (it.Thumb == IntPtr.Zero)
            {
                // minimised (or no picture): its icon, large, on a plain card
                using (var b = new SolidBrush(surface)) g.FillRectangle(b, it.Picture);
                if (it.Icon != null) { int s = Math.Min(it.Picture.Height, (int)(48 * scale)); g.DrawImage(it.Icon, it.Picture.X + (it.Picture.Width - s) / 2, it.Picture.Y + (it.Picture.Height - s) / 2, s, s); }
            }
            if (i == hover) using (var a = new Pen(accent, Math.Max(1, scale))) g.DrawRectangle(a, it.Picture.X - 1, it.Picture.Y - 1, it.Picture.Width + 1, it.Picture.Height + 1);
        }
    }

    int ItemAt(Point p) => items.FindIndex(i => i.Cell.Contains(p));

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int h = ItemAt(e.Location);
        int hc = h >= 0 && items[h].Close.Contains(e.Location) ? h : -1;
        if (h != hover || hc != hoverClose) { hover = h; hoverClose = hc; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e) { hover = hoverClose = -1; Invalidate(); }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        int i = ItemAt(e.Location);
        if (i < 0) return;
        var it = items[i];
        if (e.Button == MouseButtons.Middle || (e.Button == MouseButtons.Left && it.Close.Contains(e.Location)))
        {
            Glyph.Data.Tasks.Do("close", new List<IntPtr> { it.Window });
            Remove(i);
            return;
        }
        if (e.Button == MouseButtons.Left) { Glyph.Data.Tasks.Activate(it.Window); Close(); }
    }

    void Remove(int i)
    {
        var it = items[i];
        if (it.Thumb != IntPtr.Zero) DwmUnregisterThumbnail(it.Thumb);
        items.RemoveAt(i);
        hover = hoverClose = -1;
        if (items.Count == 0) Close(); else Arrange();
    }

    void Tick()
    {
        // windows that closed meanwhile go; minimising or restoring one swaps picture and icon
        for (int i = items.Count - 1; i >= 0; i--)
        {
            var it = items[i];
            if (!Native.IsWindow(it.Window)) { Remove(i); if (IsDisposed) return; continue; }
            bool min = Native.IsIconic(it.Window);
            if (min != it.Minimised)
            {
                it.Minimised = min;
                if (min && it.Thumb != IntPtr.Zero) { DwmUnregisterThumbnail(it.Thumb); it.Thumb = IntPtr.Zero; }
                else if (!min && DwmRegisterThumbnail(Handle, it.Window, out var t) == 0) it.Thumb = t;
                Arrange();
            }
        }
        // close once the mouse has been away from both the list and its button for a moment
        Native.GetCursorPos(out var c);
        var pt = new Point(c.X, c.Y);
        var near = Rectangle.Inflate(anchor, (int)(4 * scale), (int)(4 * scale));
        bool over = Bounds.Contains(pt) || near.Contains(pt) || Between(pt);
        double now = Environment.TickCount64 / 1000.0;
        if (over) awaySince = -1;
        else if (awaySince < 0) awaySince = now;
        else if (now - awaySince > 0.45) Close();
    }

    /// The gap between the button and the list counts as "on it" (so moving across doesn't close it).
    bool Between(Point p)
    {
        var a = anchor; var b = Bounds;
        var r = edge switch
        {
            "bottom" => Rectangle.FromLTRB(Math.Min(a.Left, b.Left), b.Bottom, Math.Max(a.Right, b.Right), a.Top),
            "top" => Rectangle.FromLTRB(Math.Min(a.Left, b.Left), a.Bottom, Math.Max(a.Right, b.Right), b.Top),
            "left" => Rectangle.FromLTRB(a.Right, Math.Min(a.Top, b.Top), b.Left, Math.Max(a.Bottom, b.Bottom)),
            _ => Rectangle.FromLTRB(b.Right, Math.Min(a.Top, b.Top), a.Left, Math.Max(a.Bottom, b.Bottom)),
        };
        return r.Contains(p);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Stop(); timer.Dispose();
        foreach (var it in items) { if (it.Thumb != IntPtr.Zero) DwmUnregisterThumbnail(it.Thumb); it.Icon?.Dispose(); }
        items.Clear();
        font.Dispose();
        if (open == this) { open = null; IsOpen = false; }
        base.OnFormClosed(e);
    }
}
