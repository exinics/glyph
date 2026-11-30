using System.Diagnostics;
using Glyph.Bar;
using Glyph.Desktop;
using Glyph.Render;

namespace Glyph.Ui;

/// Renders a theme off screen (desktop + bar, at the real screen size) on its own thread, for the editor.
/// Also reports where every widget and bar module is, so they can be clicked and dragged.
internal sealed class Preview : IDisposable
{
    public sealed class Info
    {
        public int W, H;
        public RectangleF Area;
        public List<(int fileIndex, RectangleF r, string label)> Widgets = new();
        public List<(int fileIndex, Glyph.Widgets.Part part)> Parts = new();
        public bool BarOn;
        public RectangleF BarRect;
        public List<(BarModuleOptions m, RectangleF r)> Modules = new();
        public List<string> Problems = new();
    }

    readonly Thread thread;
    volatile bool stop, reload = true, dirty = true, replay;
    volatile string theme = "";
    public volatile bool Animate;
    PointF mouse = new(-1e6f, -1e6f);
    readonly object gate = new();
    readonly AutoResetEvent wake = new(false);
    /// Raised on the preview thread with a finished frame. The bitmap stays valid until the next frame after the one after.
    public event Action<Bitmap, Info>? Frame;
    readonly Bitmap[] buffers = new Bitmap[2];
    int which;

    readonly int screenNumber;
    readonly bool scaling, barHere;

    /// `screen`: the display to preview (its size, display scale and taskbar; 0 = the main display), so widgets
    /// land where they will on that screen. `scaling` = glyph.toml [monitors] scaling; `bar` = the bar shows there.
    public Preview(string themeName, int screen = 0, bool scaling = true, bool bar = true)
    {
        theme = themeName;
        screenNumber = screen; this.scaling = scaling; barHere = bar;
        thread = new Thread(Run) { IsBackground = true, Name = "Glyph preview", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    public string Theme { get => theme; set { theme = value; Reload(); } }
    public void Reload() { reload = true; wake.Set(); }
    public void Redraw() { dirty = true; wake.Set(); }
    /// Plays the theme's appear / loop animations again.
    public void Replay() { replay = true; dirty = true; wake.Set(); }
    public void SetMouse(PointF p) { lock (gate) mouse = p; if (Animate) wake.Set(); }

    /// Which edge of a w*h screen a strip runs along.
    static string EdgeOf(RectangleF r, float w, float h)
    {
        if (r.Width >= r.Height) return Math.Abs(r.Bottom - h) <= Math.Abs(r.Top) ? "bottom" : "top";
        return Math.Abs(r.Left) <= Math.Abs(r.Right - w) ? "left" : "right";
    }

    /// `area` less a strip along one edge of a w*h screen.
    static RectangleF Cut(RectangleF area, RectangleF strip, float w, float h) => EdgeOf(strip, w, h) switch
    {
        "bottom" => RectangleF.FromLTRB(area.Left, area.Top, area.Right, Math.Min(area.Bottom, strip.Top)),
        "top" => RectangleF.FromLTRB(area.Left, Math.Max(area.Top, strip.Bottom), area.Right, area.Bottom),
        "left" => RectangleF.FromLTRB(Math.Max(area.Left, strip.Right), area.Top, area.Right, area.Bottom),
        _ => RectangleF.FromLTRB(area.Left, area.Top, Math.Min(area.Right, strip.Left), area.Bottom),
    };

    void Run()
    {
        var screens = Screens.All();
        var scr = screens.FirstOrDefault(x => x.Number == screenNumber) ?? screens.FirstOrDefault(x => x.Primary) ?? screens.First();
        var screen = scr.Bounds;
        float scale = scaling ? scr.Scale : 1;
        int W = screen.Width, H = screen.Height;
        buffers[0] = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        buffers[1] = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        Renderer? desk = null, barR = null;
        Bitmap? barBmp = null;
        var comp = new Composer();
        var bar = new BarScene();
        var barGrid = new Grid();
        string fontKey = "", barFontKey = "";
        var clock = Stopwatch.StartNew();
        double last = 0, time = 0;
        try
        {
            desk = new Renderer(IntPtr.Zero, W, H);
            while (!stop)
            {
                if (reload)
                {
                    reload = false;
                    try { comp.Load(theme); bar.Load(comp.Theme, comp.Problems); }
                    catch (Exception e) { Log.Write("preview load: " + e.Message); }
                    desk.Canvas.Reset(); barR?.Canvas.Reset();
                    dirty = true;
                }
                if (replay) { replay = false; comp.ReplayAnimations(); }
                bool loading = comp.Widgets.Any(w => w.Animated) || comp.Anim.Running;   // e.g. shortcut icons still coming in, tweens playing
                if (!dirty && !loading && !Animate) { wake.WaitOne(500); continue; }
                dirty = false;

                // like the desktop on that screen: fonts at its display scale; smooth themes lay out in pixels ÷ scale
                comp.Scale = scale;
                float vs = comp.Theme.Smooth ? scale : 1;
                var font = Screens.Scaled(comp.Font, scale);
                if (font.Key != fontKey) { desk.SetFont(font); fontKey = font.Key; }
                double now = clock.Elapsed.TotalSeconds;
                float dt = (float)Math.Min(0.1, now - last); last = now; time += dt;

                // the usable area: screen minus the taskbar and the bar's strip. Everything in Info is in layout
                // pixels (the units widgets.toml uses: screen pixels ÷ scale for smooth themes)
                // like the desktop's work area: the screen less the strips Windows' taskbars keep on it (a second
                // screen's own taskbar too, and a hidden taskbar's still-kept strip), then less the bar's strip
                var cuts = Taskbar.Reserved(screen);
                var area = new RectangleF(0, 0, W, H);
                var bo = bar.O;
                bool barOn = bar.Enabled && barHere;
                string barEdge = bo.Position is "bottom" or "left" or "right" ? bo.Position : "top";
                RectangleF? keptOnBarEdge = null;   // a hidden taskbar's strip on the bar's edge: the bar sits in it
                foreach (var (strip, hidden) in cuts)
                {
                    var r = new RectangleF(strip.X - screen.X, strip.Y - screen.Y, strip.Width, strip.Height);
                    if (hidden && barOn && bo.ReserveSpace && EdgeOf(r, W, H) == barEdge) { keptOnBarEdge = r; continue; }
                    area = Cut(area, r, W, H);
                }
                var areaL = new RectangleF(area.X / vs, area.Y / vs, area.Width / vs, area.Height / vs);
                var info = new Info { W = (int)MathF.Round(W / vs), H = (int)MathF.Round(H / vs), Problems = comp.Problems.ToList() };
                if (barOn)
                {
                    info.BarOn = true;
                    (info.BarRect, areaL) = bo.PlaceIn(areaL);
                    if (keptOnBarEdge is RectangleF k)
                    {
                        // the strip stays kept even where the bar is thinner than it
                        var kl = new RectangleF(k.X / vs, k.Y / vs, k.Width / vs, k.Height / vs);
                        areaL = RectangleF.Intersect(areaL, Cut(new RectangleF(0, 0, info.W, info.H), kl, info.W, info.H));
                    }
                }
                info.Area = areaL;
                area = new RectangleF(areaL.X * vs, areaL.Y * vs, areaL.Width * vs, areaL.Height * vs);

                PointF m; lock (gate) m = Animate ? mouse : new PointF(-1e6f, -1e6f);
                if (m.X > -1e5f) m = new PointF(m.X * vs, m.Y * vs);
                var atlas = desk.Atlas!;
                comp.Env.Canvas = desk.Canvas;
                comp.Env.Editing = true;   // empty widgets show a placeholder here
                comp.UpdateHover(m.X, m.Y, m.X > -1e5f);   // hover looks and hover tweens (only with Animate on)
                comp.Compose(W, H, atlas.CellW, atlas.CellH, (float)time, dt, m.X, m.Y, area);
                desk.Draw(comp.Grid, comp.Effects, (float)time, comp.ClearColor, comp.HasBackdrop ? comp.Scaled(comp.DrawBackdrop) : null, comp.HasVectorLayer ? comp.Scaled(comp.DrawWidgets) : null);
                var target = buffers[which];
                which ^= 1;
                lock (target) desk.ReadBackInto(target);
                foreach (var w in comp.Widgets)
                {
                    if (w.Bounds.IsEmpty)
                    {
                        // nothing to show right now (and not a panel, which draws its own placeholder here): outline
                        // where it sits, so it can still be picked, moved and deleted
                        if (w.Opt == null) continue;
                        var r = Glyph.Widgets.Widget.PlaceholderFor(w.Opt, comp.Env.Area);
                        info.Widgets.Add((w.FileIndex, r, w.Opt.Type));
                        info.Parts.Add((w.FileIndex, new Glyph.Widgets.Part("Box", r, new[] { "Placement", "Box", "Transform", "Link", "Glow & halo", "*own" }, "Frame")));
                        lock (target)
                            using (var g = Graphics.FromImage(target))
                            using (var pen = new Pen(Color.FromArgb(200, 200, 200, 200), Math.Max(1, vs)) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash })
                            using (var f = new Font("Segoe UI", 10 * vs, GraphicsUnit.Pixel))
                            {
                                var dr = new RectangleF(r.X * vs, r.Y * vs, r.Width * vs, r.Height * vs);
                                using (var fill = new SolidBrush(Color.FromArgb(70, 0, 0, 0))) g.FillRectangle(fill, dr);
                                g.DrawRectangle(pen, dr.X, dr.Y, dr.Width, dr.Height);
                                g.DrawString($"{w.Opt.Type}{(w.Opt.Name.Length > 0 ? "  ·  " + w.Opt.Name : "")}\nnothing to show right now", f, Brushes.White, new RectangleF(dr.X + 8 * vs, dr.Y + 6 * vs, Math.Max(10, dr.Width - 16 * vs), Math.Max(10, dr.Height - 12 * vs)));
                            }
                        continue;
                    }
                    info.Widgets.Add((w.FileIndex, w.Bounds, w.GetType().Name.Replace("Widget", "").ToLowerInvariant()));
                    try { foreach (var pt in w.Parts()) if (!pt.Rect.IsEmpty) info.Parts.Add((w.FileIndex, pt)); } catch { }
                }

                if (info.BarOn)
                {
                    // laid out in layout pixels, drawn at the screen's scale (as the real bar is)
                    int lw = (int)MathF.Round(info.BarRect.Width), lh = (int)MathF.Round(info.BarRect.Height);
                    int bw = Math.Max(1, (int)MathF.Round(lw * vs)), bh = Math.Max(1, (int)MathF.Round(lh * vs));
                    if (barR == null || barR.Width != bw || barR.Height != bh)
                    {
                        barR?.Dispose(); barBmp?.Dispose();
                        barR = new Renderer(IntPtr.Zero, bw, bh, share: desk);
                        barBmp = new Bitmap(bw, bh, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                        barFontKey = "";
                    }
                    var bf = Screens.Scaled(bar.BarFont(), scale);
                    if (bf.Key != barFontKey) { barR.SetFont(bf); barFontKey = bf.Key; }
                    var ba = barR.Atlas!;
                    barGrid.Resize((bw + ba.CellW - 1) / ba.CellW, (bh + ba.CellH - 1) / ba.CellH);
                    bar.Signature(ba.CellW, ba.CellH, barR.Canvas);
                    bar.Layout(vs == 1 ? bw : lw, vs == 1 ? bh : lh, ba.CellW, ba.CellH, barR.Canvas);
                    bar.PaintCells(barGrid);
                    Action<Canvas> paintBar = vs == 1 ? bar.PaintVector : c =>
                    {
                        var t0 = c.Dc.Transform;
                        c.Dc.Transform = System.Numerics.Matrix3x2.CreateScale(vs) * t0;
                        try { bar.PaintVector(c); } finally { c.Dc.Transform = t0; }
                    };
                    barR.Draw(barGrid, new EffectSettings { Enabled = false }, (float)time, bar.ClearColor, null, paintBar);
                    barR.ReadBackInto(barBmp!);
                    lock (target) using (var g = Graphics.FromImage(target)) g.DrawImage(barBmp!, info.BarRect.X * vs, info.BarRect.Y * vs, bw, bh);
                    foreach (var (mo, r) in bar.ModuleRects()) info.Modules.Add((mo, new RectangleF(r.X + info.BarRect.X, r.Y + info.BarRect.Y, r.Width, r.Height)));
                }
                Frame?.Invoke(target, info);
                if (comp.Anim.Running) Thread.Sleep(30);   // tweens: smooth enough to judge them
                else if (Animate) Thread.Sleep(60); else if (loading) Thread.Sleep(120);   // playing videos: a lighter preview
            }
        }
        catch (Exception e) { Log.Write("preview: " + e); }
        finally { barR?.Dispose(); desk?.Dispose(); barBmp?.Dispose(); comp.Dispose(); }
    }

    public void Dispose()
    {
        stop = true; wake.Set();
        thread.Join(2000);
    }
}
