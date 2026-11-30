using Glyph.Bar;
using Glyph.Ui;
using Glyph.Widgets;

namespace Glyph.UI;

/// The Design page: a live preview of the theme you can click, drag, resize and draw boxes on.
internal sealed partial class SettingsForm
{
    sealed class Canvas2 : Control
    {
        public Canvas2() { DoubleBuffered = true; SetStyle(ControlStyles.ResizeRedraw | ControlStyles.Selectable, true); }
    }

    enum Sel { None, Widget, Bar, Module, Background, Look }
    enum Drag { None, Move, Resize, Draw }

    readonly Canvas2 view = new() { Dock = DockStyle.Fill };
    readonly PropertyGrid designGrid = Grid();
    readonly Label selLabel = new() { Dock = DockStyle.Top, Height = 30, Font = new Font("Segoe UI Semibold", 11f), AutoEllipsis = true };
    readonly FlowLayoutPanel swatchStrip = new() { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(0, 6, 0, 0), WrapContents = false, AutoScroll = true };
    readonly CheckBox animate = new() { Text = "Animate (mouse effects play)", AutoSize = true, Padding = new Padding(0, 7, 0, 0) };
    readonly Label drawHint = new() { AutoSize = true, Padding = new Padding(8, 9, 0, 0) };
    readonly CheckBox snapBox = new() { Text = "Snap", Checked = true, AutoSize = true, Padding = new Padding(4, 7, 0, 0) };
    readonly ComboBox gridPick = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100, Margin = new Padding(0, 4, 6, 6) };
    readonly ToolTip designTips = new();
    int gridSize;
    readonly List<(bool vertical, float at)> guides = new();   // lines the drag snapped to (screen units)
    Preview? preview;
    Bitmap? frame;
    Preview.Info? info;
    Sel sel = Sel.Background;
    int selIndex = -1;                 // widget's place in widgets.toml
    BarModuleOptions? selModule;
    Drag drag = Drag.None;
    string drawType = "";
    PointF dragStart; RectangleF dragOrig, dragRect;

    Control BuildDesign()
    {
        var root = new Panel { Dock = DockStyle.Fill };
        var tools = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Padding = new Padding(0, 4, 0, 4) };
        Button T(string text, Action a, bool primary = false)
        {
            var b = new Button { Text = text, AutoSize = true, Height = 34, Padding = new Padding(8, 0, 8, 0), Margin = new Padding(0, 0, 6, 6) };
            b.Click += (_, _) => a(); tools.Controls.Add(b);
            if (primary) b.HandleCreated += (_, _) => Dark.Primary(b);
            return b;
        }
        Button? draw = null;
        draw = T("+ Add widget ▾", () => DropDown(draw!, WidgetsFile.Types.Keys.Select(t => ($"{t}  —  {WidgetsFile.Help[t]}", (Action)(() => StartDrawing(t))))), true);
        undoButton = T("↶ Undo", Undo);
        redoButton = T("↷ Redo", Redo);
        designTips.SetToolTip(undoButton, "Undo the last change (Ctrl+Z). Works on every page that edits the theme.");
        designTips.SetToolTip(redoButton, "Redo (Ctrl+Y).");
        T("Background", () => Select(Sel.Background));
        T("Bar", () => Select(Sel.Bar));
        Button? more = null;
        more = T("More ▾", () => DropDown(more!, new (string, Action)[]
        {
            ("Theme look (style, fonts, effects)", () => Select(Sel.Look)),
            ("Pick a colour from the preview", StartPicking),
            ("Colours from the wallpaper…", ColorsFromWallpaper),
        }));
        tools.Controls.Add(snapBox);
        tools.Controls.Add(gridPick);
        designTips.SetToolTip(snapBox, "Moving and resizing line up with the screen's edges and middle and with other widgets. Hold Alt to place freely.");
        designTips.SetToolTip(gridPick, "Also keep positions and sizes on a grid of this many pixels.");
        gridPick.Items.AddRange(new object[] { "No grid", "Grid 4", "Grid 8", "Grid 16", "Grid 32" });
        gridPick.SelectedIndex = 0;
        gridPick.SelectedIndexChanged += (_, _) => gridSize = gridPick.SelectedIndex switch { 1 => 4, 2 => 8, 3 => 16, 4 => 32, _ => 0 };
        tools.Controls.Add(animate);
        tools.Controls.Add(screenPick);
        tools.Controls.Add(drawHint);
        screenPick.SelectedIndexChanged += (_, _) =>
        {
            if (fillingScreens || screenPick.SelectedIndex < 0) return;
            pickedScreen = screens[screenPick.SelectedIndex].Number;
            StopPreview(); StartPreview();
        };

        var split = Split(-470);   // the right side keeps 470 pixels
        split.Panel1.Controls.Add(view);
        split.Panel1.Controls.Add(swatchStrip);
        BuildRight(split.Panel2);
        root.Controls.Add(split);
        root.Controls.Add(tools);
        root.Controls.Add(Hint("Click a widget, the bar or the background to change it (right-click for quick changes like its frame). Drag to move: it snaps to edges, middles and other widgets (hold Alt to place freely, Shift to keep it in line). Drag the corner to resize. Arrow keys nudge (Shift = 10 px), Delete removes, Ctrl+D duplicates, Ctrl+Z undoes.", 46));

        view.Paint += PaintView;
        view.MouseDown += ViewDown;
        view.MouseMove += ViewMove;
        view.MouseUp += ViewUp;
        view.MouseLeave += (_, _) => preview?.SetMouse(new PointF(-1e6f, -1e6f));
        animate.CheckedChanged += (_, _) => { if (preview != null) { preview.Animate = animate.Checked; preview.Redraw(); } };
        designGrid.PropertyValueChanged += (_, _) => DesignChanged();
        return root;
    }

    // ───────────── preview life ─────────────

    // which display the preview shows (its size and scale): the one this theme is on unless another was picked
    readonly ComboBox screenPick = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300, Margin = new Padding(0, 4, 6, 6), Visible = false };
    List<Glyph.Desktop.ScreenInfo> screens = new();
    int pickedScreen;   // 0 = not picked: follow the theme
    bool fillingScreens;

    (int number, bool bar) PreviewScreen()
    {
        screens = Glyph.Desktop.Screens.All();
        var plan = app.Monitors.Plan(app.Theme);
        var shown = plan.FirstOrDefault(p => p.theme.Equals(themeName, StringComparison.OrdinalIgnoreCase));
        int number = pickedScreen != 0 && screens.Any(s => s.Number == pickedScreen) ? pickedScreen
            : shown.theme != null ? shown.screen.Number : screens.FirstOrDefault(s => s.Primary)?.Number ?? screens[0].Number;
        var entry = plan.FirstOrDefault(p => p.screen.Number == number);
        // the picker: only with several displays
        fillingScreens = true;
        screenPick.Items.Clear();
        foreach (var s in screens)
        {
            var on = plan.FirstOrDefault(p => p.screen.Number == s.Number).theme;
            screenPick.Items.Add($"Preview on screen {Glyph.Desktop.Screens.Describe(s)}" + (on != null ? $" · {on}" : ""));
        }
        screenPick.SelectedIndex = Math.Max(0, screens.FindIndex(s => s.Number == number));
        screenPick.Visible = screens.Count > 1;
        fillingScreens = false;
        return (number, entry.theme == null || entry.bar);
    }

    void StartPreview()
    {
        if (preview != null || themeName.Length == 0) return;
        var (number, barHere) = PreviewScreen();
        preview = new Preview(themeName, number, app.Monitors.Scaling, barHere) { Animate = animate.Checked };
        preview.Frame += (bmp, inf) =>
        {
            try { BeginInvoke(() => { frame = bmp; info = inf; view.Invalidate(); }); } catch { }
        };
    }

    void StopPreview()
    {
        preview?.Dispose(); preview = null;
        frame = null; info = null;
    }

    void DesignThemeChanged()
    {
        if (preview != null) preview.Theme = themeName;
        Select(Sel.Background);
        RefreshSwatches();
    }

    // ───────────── selection ─────────────

    void Select(Sel s, int index = -1, BarModuleOptions? module = null, Part? part = null)
    {
        sel = s; selIndex = index; selModule = module; selPart = s == Sel.Widget ? part : null;
        if (s != Sel.Widget) { paneButtons.Visible = false; ShowPane(Pane.Props); }
        switch (s)
        {
            case Sel.Widget when index >= 0 && index < widgets.Widgets.Count:
                ShowSelection();
                break;
            case Sel.Module when module != null:
                designGrid.SelectedObject = module;
                selLabel.Text = "Bar module: " + module;
                break;
            case Sel.Bar:
                designGrid.SelectedObject = bar.Bar;
                selLabel.Text = "The bar" + (bar.Bar.Enabled ? "" : "  (off: set Enabled to show it)");
                break;
            case Sel.Look:
                designGrid.SelectedObject = theme.Options;
                selLabel.Text = "Theme look: style, fonts, effects";
                break;
            default:
                sel = Sel.Background;
                designGrid.SelectedObject = wallpaper;
                designGrid.ExpandAllGridItems();
                selLabel.Text = "Background: backdrop, mouse effect, clicks";
                break;
        }
        UpdateRightSide();
        view.Invalidate();
    }

    void DesignChanged()
    {
        switch (sel)
        {
            case Sel.Widget: MarkWidgets(); RefreshWidgets(widgetList.SelectedItem as WidgetOptions); break;
            case Sel.Module: case Sel.Bar: MarkBar(); RefreshModules(moduleList.SelectedItem as BarModuleOptions); break;
            case Sel.Look: MarkTheme(); RefreshSwatches(); break;
            default: MarkWallpaper(); break;
        }
    }

    void DeleteSelected()
    {
        if (sel == Sel.Widget && selIndex >= 0 && selIndex < widgets.Widgets.Count)
        {
            widgets.Widgets.RemoveAt(selIndex); RefreshWidgets(); SaveSoon(ref dirtyWidgets); Select(Sel.Background);
        }
        else if (sel == Sel.Module && selModule != null)
        {
            bar.Left.Remove(selModule); bar.Center.Remove(selModule); bar.Right.Remove(selModule);
            RefreshModules(); SaveSoon(ref dirtyBar); Select(Sel.Bar);
        }
    }

    void DuplicateSelected()
    {
        if (sel != Sel.Widget || selIndex < 0 || selIndex >= widgets.Widgets.Count) return;
        var c = Glyph.Options.Binder.Clone(widgets.Widgets[selIndex]);
        c.OffsetX += 30; c.OffsetY += 30;
        widgets.Widgets.Add(c); RefreshWidgets(c); SaveSoon(ref dirtyWidgets);
        Select(Sel.Widget, widgets.Widgets.Count - 1);
    }

    void Reorder(int d)
    {
        if (sel != Sel.Widget || selIndex < 0 || selIndex >= widgets.Widgets.Count) return;
        int j = d > 0 ? widgets.Widgets.Count - 1 : 0;
        var w = widgets.Widgets[selIndex];
        widgets.Widgets.RemoveAt(selIndex); widgets.Widgets.Insert(j, w);
        RefreshWidgets(w); SaveSoon(ref dirtyWidgets);
        Select(Sel.Widget, j);
    }

    /// Saves now (not after the usual short wait), so the preview catches up quickly after a drag.
    void SaveSoon(ref bool flag) { flag = true; SaveNow(); }

    // ───────────── swatches: quick colour changes ─────────────

    void RefreshSwatches()
    {
        swatchStrip.Controls.Clear();
        if (theme == null) return;
        swatchStrip.Controls.Add(new Label { Text = "Colours:", AutoSize = true, Padding = new Padding(0, 8, 4, 0), ForeColor = Dark.Dim });
        foreach (var (n, c) in theme.PaletteList)
        {
            var b = new Button { Width = 34, Height = 28, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(c.R, c.G, c.B), Margin = new Padding(0, 0, 4, 0), Tag = n };
            b.FlatAppearance.BorderColor = Dark.Line;
            new ToolTip().SetToolTip(b, $"{n}  {c.Hex}  (click to change)");
            b.Click += (_, _) =>
            {
                var cur = theme.Palette[n];
                using var d = new ColorDialog { Color = Color.FromArgb(cur.R, cur.G, cur.B), FullOpen = true, AnyColor = true };
                if (d.ShowDialog(this) != DialogResult.OK) return;
                theme.SetColor(n, new Rgba(d.Color.R, d.Color.G, d.Color.B, cur.A));
                RefreshPalette(); RefreshSwatches();
                SaveSoon(ref dirtyTheme);
            };
            swatchStrip.Controls.Add(b);
        }
    }

    // ───────────── view mapping ─────────────

    (float scale, float ox, float oy) Map()
    {
        if (info == null) return (1, 0, 0);
        float s = Math.Min(view.Width / (float)info.W, view.Height / (float)info.H);
        return (s, (view.Width - info.W * s) / 2, (view.Height - info.H * s) / 2);
    }

    PointF ToScreen(Point p) { var (s, ox, oy) = Map(); return new PointF((p.X - ox) / s, (p.Y - oy) / s); }
    RectangleF ToView(RectangleF r) { var (s, ox, oy) = Map(); return new RectangleF(ox + r.X * s, oy + r.Y * s, r.Width * s, r.Height * s); }

    RectangleF? SelectedRect()
    {
        if (info == null) return null;
        if (sel == Sel.Widget) foreach (var (fi, r, _) in info.Widgets) if (fi == selIndex) return r;
        if (sel == Sel.Module && selModule != null) foreach (var (m, r) in info.Modules) if (Same(m, selModule)) return r;
        if (sel == Sel.Bar && info.BarOn) return info.BarRect;
        return null;
    }

    RectangleF Handle(RectangleF viewRect) => new(viewRect.Right - 7, viewRect.Bottom - 7, 14, 14);

    /// Where the picked part is in the latest preview frame (parts are rebuilt every frame: find the same one again).
    RectangleF? PartRect(Part part)
    {
        if (info == null) return null;
        foreach (var (fi, pt) in info.Parts) if (fi == selIndex && pt.Name == part.Name && pt.Rect == part.Rect) return pt.Rect;
        // moved or resized: the part with the same name nearest to where it was
        var same = info.Parts.Where(x => x.fileIndex == selIndex && x.part.Name == part.Name).Select(x => x.part.Rect).ToList();
        if (same.Count == 0) return null;
        float cx = part.Rect.X + part.Rect.Width / 2, cy = part.Rect.Y + part.Rect.Height / 2;
        return same.OrderBy(r => Math.Abs(r.X + r.Width / 2 - cx) + Math.Abs(r.Y + r.Height / 2 - cy)).First();
    }

    void PaintView(object? s, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Dark.Bg);
        if (frame == null || info == null)
        {
            TextRenderer.DrawText(g, "Starting the preview…", Font, view.ClientRectangle, Dark.Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }
        var (sc, ox, oy) = Map();
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
        lock (frame) g.DrawImage(frame, ox, oy, info.W * sc, info.H * sc);
        using var dim = new Pen(Color.FromArgb(110, Dark.Dim)) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot };
        foreach (var (_, r, _) in info.Widgets) { var v = ToView(r); g.DrawRectangle(dim, v.X, v.Y, v.Width, v.Height); }
        using var acc = new Pen(Dark.Accent, 2);
        RectangleF? box = drag is Drag.Move or Drag.Resize or Drag.Draw ? dragRect : SelectedRect();
        // the picked part, filled faintly, inside the widget's outline
        if (drag == Drag.None && sel == Sel.Widget && selPart is Part sp && PartRect(sp) is RectangleF pr)
        {
            var pv = ToView(pr);
            using var pf = new SolidBrush(Color.FromArgb(46, Dark.Accent));
            using var pp = new Pen(Color.FromArgb(230, 255, 255, 255), 1) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
            g.FillRectangle(pf, pv); g.DrawRectangle(pp, pv.X, pv.Y, pv.Width, pv.Height);
            TextRenderer.DrawText(g, sp.Name, Font, new Point((int)pv.X, (int)pv.Bottom + 2), Color.White, Dark.Accent);
        }
        // the part a frame row on the right is about (the mouse is on that row)
        if (drag == Drag.None && sel == Sel.Widget && hoverFrameProp != null)
        {
            using var hf = new SolidBrush(Color.FromArgb(70, Dark.Accent));
            using var hp = new Pen(Dark.Accent, 2);
            var rects = info.Parts.Where(x => x.fileIndex == selIndex && x.part.FrameProp == hoverFrameProp).Select(x => x.part.Rect).ToList();
            if (rects.Count == 0 && hoverFrameProp == "Frame" && SelectedRect() is RectangleF whole) rects.Add(whole);
            foreach (var r in rects) { var v = ToView(r); g.FillRectangle(hf, v); g.DrawRectangle(hp, v.X, v.Y, v.Width, v.Height); }
        }
        // lines the drag snapped to
        if (guides.Count > 0)
        {
            using var gp = new Pen(Color.FromArgb(230, 0, 200, 255), 1) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
            foreach (var (vertical, at) in guides)
            {
                if (vertical) { var x = ox + at * sc; g.DrawLine(gp, x, oy, x, oy + info.H * sc); }
                else { var y = oy + at * sc; g.DrawLine(gp, ox, y, ox + info.W * sc, y); }
            }
        }
        if (box is RectangleF b)
        {
            var v = ToView(b);
            g.DrawRectangle(acc, v.X, v.Y, v.Width, v.Height);
            if (sel == Sel.Widget || drag == Drag.Draw)
            {
                using var fill = new SolidBrush(Dark.Accent);
                var h = Handle(v);
                if (drag != Drag.Draw) g.FillRectangle(fill, h);
                var label = drag == Drag.Draw ? $"{drawType}  {(int)b.Width} × {(int)b.Height}"
                    : drag == Drag.Move ? $"x {(int)(b.X - info.Area.X)}  y {(int)(b.Y - info.Area.Y)}" : $"{(int)b.Width} × {(int)b.Height}";
                TextRenderer.DrawText(g, label, Font, new Point((int)v.X, (int)v.Y - 22), Dark.Accent);
            }
        }
        if (info.Problems.Count > 0) TextRenderer.DrawText(g, "⚠ " + info.Problems[0], Font, new Point(8, view.Height - 26), Color.Orange);
    }

    // ───────────── mouse ─────────────

    /// What's under a point on the preview: the smallest part (so a box stretched over the whole screen doesn't take
    /// every click), else the smallest widget, else a bar module, the bar, or the background.
    void PickAt(PointF p)
    {
        var hit = info!.Parts.Where(x => x.part.Rect.Contains(p)).OrderBy(x => x.part.Rect.Width * x.part.Rect.Height).FirstOrDefault();
        if (hit.part != null) { Select(Sel.Widget, hit.fileIndex, null, hit.part); return; }
        var wh = info.Widgets.Where(x => x.r.Contains(p)).OrderBy(x => x.r.Width * x.r.Height).FirstOrDefault();
        if (wh.label != null) { Select(Sel.Widget, wh.fileIndex); return; }
        if (info.BarOn && info.BarRect.Contains(p))
        {
            foreach (var (m, r) in info.Modules) if (r.Contains(p)) { SelectModule(m); return; }
            Select(Sel.Bar); return;
        }
        Select(Sel.Background);
    }

    RectangleF? WidgetRect(int fileIndex)
    {
        if (info == null) return null;
        foreach (var (fi, r, _) in info.Widgets) if (fi == fileIndex) return r;
        return null;
    }

    void StartDrawing(string type)
    {
        StopPicking();
        drawType = type;
        drawHint.Text = $"Drag on the preview to draw a {type} box, or click to drop one there (Esc to stop)";
        view.Cursor = Cursors.Cross;
        view.Focus();
    }

    void StopDrawing() { drawType = ""; drawHint.Text = ""; view.Cursor = Cursors.Default; }

    void ViewDown(object? s, MouseEventArgs e)
    {
        view.Focus();
        if (info == null) return;
        var p = ToScreen(e.Location);
        if (e.Button == MouseButtons.Right)
        {
            if (drawType.Length > 0 || picking) { StopDrawing(); StopPicking(); return; }
            PickAt(p);
            ShowContextMenu(e.Location, p);
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        if (picking) { if (PreviewColor(e.Location) is Color pc) Picked(pc, e.Location); return; }
        dragStart = p;
        guides.Clear();
        if (drawType.Length > 0) { drag = Drag.Draw; var sp = SnapPoint(p); dragStart = sp; dragRect = new RectangleF(sp, SizeF.Empty); return; }
        // resize handle of the selected widget
        if (sel == Sel.Widget && SelectedRect() is RectangleF sr && Handle(ToView(sr)).Contains(e.Location))
        {
            drag = Drag.Resize; dragOrig = dragRect = sr; return;
        }
        PickAt(p);
        if (sel == Sel.Widget && WidgetRect(selIndex) is RectangleF wr) { drag = Drag.Move; dragOrig = dragRect = wr; }
    }

    void SelectModule(BarModuleOptions m)
    {
        // the preview's module objects are its own copies: find ours by position in the same list
        foreach (var (list, idx) in new[] { (bar.Left, 0), (bar.Center, 1), (bar.Right, 2) })
            for (int k = 0; k < list.Count; k++)
                if (list[k].Type == m.Type && Same(list[k], m))
                {
                    barSection.SelectedIndex = idx;
                    RefreshModules(list[k]);
                    Select(Sel.Module, -1, list[k]);
                    return;
                }
        Select(Sel.Bar);
    }

    static bool Same(BarModuleOptions a, BarModuleOptions b)
    {
        var sa = new System.Text.StringBuilder(); var sb = new System.Text.StringBuilder();
        Glyph.Options.Binder.WriteValues(sa, a); Glyph.Options.Binder.WriteValues(sb, b);
        return sa.ToString() == sb.ToString();
    }

    // ───────────── snapping ─────────────

    bool Snapping => snapBox.Checked && (Control.ModifierKeys & Keys.Alt) == 0;

    /// How close (in screen units) an edge must come to a line to snap to it: about 7 pixels on the preview.
    float SnapReach => 7f / Math.Max(0.05f, Map().scale);

    /// Lines things snap to, across (x) or down (y): the usable area's edges and middle, the screen's, and the
    /// edges and middles of the other widgets.
    List<float> SnapLines(bool x)
    {
        var lines = new List<float>();
        if (info == null) return lines;
        var a = info.Area;
        if (x) lines.AddRange(new[] { a.Left, a.Right, a.X + a.Width / 2, 0, info.W, info.W / 2f });
        else lines.AddRange(new[] { a.Top, a.Bottom, a.Y + a.Height / 2, 0, info.H, info.H / 2f });
        foreach (var (fi, r, _) in info.Widgets)
        {
            if (sel == Sel.Widget && fi == selIndex && drag != Drag.Draw) continue;
            if (x) lines.AddRange(new[] { r.Left, r.Right, r.X + r.Width / 2 });
            else lines.AddRange(new[] { r.Top, r.Bottom, r.Y + r.Height / 2 });
        }
        return lines;
    }

    /// The nudge that brings the nearest of `edges` onto a snap line (or onto the grid), and the line it met.
    (float shift, float? line) SnapAxis(bool x, float[] edges, float gridFrom)
    {
        if (!Snapping) return (0, null);
        float reach = SnapReach, best = float.MaxValue, shift = 0; float? line = null;
        foreach (var l in SnapLines(x))
            foreach (var ed in edges)
                if (Math.Abs(l - ed) <= reach && Math.Abs(l - ed) < Math.Abs(best)) { best = l - ed; shift = best; line = l; }
        if (line == null && gridSize > 0)
        {
            float e0 = edges[0];
            shift = MathF.Round((e0 - gridFrom) / gridSize) * gridSize + gridFrom - e0;
        }
        return (shift, line);
    }

    PointF SnapPoint(PointF p)
    {
        if (info == null) return p;
        guides.Clear();
        var (sx, lx) = SnapAxis(true, new[] { p.X }, info.Area.X);
        var (sy, ly) = SnapAxis(false, new[] { p.Y }, info.Area.Y);
        if (lx is float gx) guides.Add((true, gx));
        if (ly is float gy) guides.Add((false, gy));
        return new PointF(p.X + sx, p.Y + sy);
    }

    void ViewMove(object? s, MouseEventArgs e)
    {
        if (info == null) return;
        var p = ToScreen(e.Location);
        preview?.SetMouse(p);
        switch (drag)
        {
            case Drag.Move:
            {
                float dx = p.X - dragStart.X, dy = p.Y - dragStart.Y;
                if ((Control.ModifierKeys & Keys.Shift) != 0) { if (Math.Abs(dx) > Math.Abs(dy)) dy = 0; else dx = 0; }   // keep it in line
                var r = new RectangleF(dragOrig.X + dx, dragOrig.Y + dy, dragOrig.Width, dragOrig.Height);
                guides.Clear();
                var (sx, lx) = SnapAxis(true, new[] { r.Left, r.X + r.Width / 2, r.Right }, info.Area.X);
                var (sy, ly) = SnapAxis(false, new[] { r.Top, r.Y + r.Height / 2, r.Bottom }, info.Area.Y);
                if (lx is float gx) guides.Add((true, gx));
                if (ly is float gy) guides.Add((false, gy));
                dragRect = new RectangleF(r.X + sx, r.Y + sy, r.Width, r.Height);
                view.Invalidate();
                break;
            }
            case Drag.Resize:
            {
                var r = RectangleF.FromLTRB(dragOrig.X, dragOrig.Y, Math.Max(dragOrig.X + 24, dragOrig.Right + p.X - dragStart.X), Math.Max(dragOrig.Y + 16, dragOrig.Bottom + p.Y - dragStart.Y));
                guides.Clear();
                var (sx, lx) = SnapAxis(true, new[] { r.Right }, r.X);
                var (sy, ly) = SnapAxis(false, new[] { r.Bottom }, r.Y);
                if (lx is float gx) guides.Add((true, gx));
                if (ly is float gy) guides.Add((false, gy));
                dragRect = RectangleF.FromLTRB(r.X, r.Y, Math.Max(r.X + 24, r.Right + sx), Math.Max(r.Y + 16, r.Bottom + sy));
                view.Invalidate();
                break;
            }
            case Drag.Draw:
            {
                var q = SnapPoint(p);
                dragRect = RectangleF.FromLTRB(Math.Min(dragStart.X, q.X), Math.Min(dragStart.Y, q.Y), Math.Max(dragStart.X, q.X), Math.Max(dragStart.Y, q.Y));
                view.Invalidate();
                break;
            }
            default:
                if (sel == Sel.Widget && SelectedRect() is RectangleF sr && Handle(ToView(sr)).Contains(e.Location)) view.Cursor = Cursors.SizeNWSE;
                else if (drawType.Length > 0 || picking) view.Cursor = Cursors.Cross;
                else view.Cursor = info.Widgets.Any(w => w.r.Contains(p)) ? Cursors.SizeAll : Cursors.Default;
                break;
        }
    }

    void ViewUp(object? s, MouseEventArgs e)
    {
        guides.Clear();
        if (info == null) { drag = Drag.None; return; }
        var d = drag; drag = Drag.None;
        switch (d)
        {
            case Drag.Move when sel == Sel.Widget && selIndex >= 0 && selIndex < widgets.Widgets.Count:
                if (Math.Abs(dragRect.X - dragOrig.X) + Math.Abs(dragRect.Y - dragOrig.Y) < 1) break;
                PlaceWidget(widgets.Widgets[selIndex], dragRect, false);
                break;
            case Drag.Resize when sel == Sel.Widget && selIndex >= 0 && selIndex < widgets.Widgets.Count:
                PlaceWidget(widgets.Widgets[selIndex], dragRect, true);
                break;
            case Drag.Draw:
                // a click (no drag) drops a box of a usual size there
                bool sized = dragRect.Width >= 12 && dragRect.Height >= 12;
                AddWidgetAt(drawType, sized ? dragRect : new RectangleF(dragStart.X, dragStart.Y, 240, 90), sized);
                StopDrawing();
                break;
        }
        view.Invalidate();
    }

    /// Adds a widget of `type` with its box at `r` (`size`: it takes that size, else it fits what's in it).
    void AddWidgetAt(string type, RectangleF r, bool size)
    {
        if (info == null) return;
        var w = WidgetsFile.Types[type]();
        w.Anchor = AnchorFor(r, info.Area);
        if (w is PanelOptions po) { po.Panel = true; if (po is TextOptions to) to.Text = "your text — {time:HH:mm}"; }
        widgets.Widgets.Add(w);
        PlaceWidget(w, r, size);
        Select(Sel.Widget, widgets.Widgets.Count - 1);
        status.Text = $"Added a {type} widget. Ctrl+Z takes it away again.";
    }

    // ───────────── keys and the right-click menu ─────────────

    /// Keys for the Design page (the keyboard isn't in a text box). True if one was used.
    bool DesignKey(Keys k)
    {
        bool onView = view.Focused;
        var w = SelWidget;
        switch (k)
        {
            case Keys.Control | Keys.D when w != null: DuplicateSelected(); return true;
            case Keys.Escape when onView:
                if (drawType.Length > 0 || picking) { StopDrawing(); StopPicking(); } else Select(Sel.Background);
                return true;
            case Keys.Delete when onView: DeleteSelected(); return true;
        }
        if (!onView || w == null) return false;
        int step = (k & Keys.Shift) != 0 ? 10 : 1;
        int dx = 0, dy = 0;
        switch (k & Keys.KeyCode)
        {
            case Keys.Left: dx = -step; break;
            case Keys.Right: dx = step; break;
            case Keys.Up: dy = -step; break;
            case Keys.Down: dy = step; break;
            default: return false;
        }
        if ((k & ~(Keys.Shift | Keys.KeyCode)) != 0) return false;
        // offsets count from the edge it sits against: towards that edge is smaller
        bool right = w.Anchor is "top_right" or "right" or "bottom_right", bottom = w.Anchor.StartsWith("bottom");
        if (!w.StretchW) w.OffsetX += right ? -dx : dx; else w.OffsetX = Math.Max(0, w.OffsetX + dx);
        if (!w.StretchH) w.OffsetY += bottom ? -dy : dy; else w.OffsetY = Math.Max(0, w.OffsetY + dy);
        MarkWidgets();   // saved (and one undo step) once the keys stop
        designGrid.Refresh();
        SyncBasics();
        preview?.Redraw();
        return true;
    }

    void ShowContextMenu(Point at, PointF screenPoint)
    {
        var m = Dark.Menu();
        void Item(ToolStripItemCollection items, string text, Action a, bool on = false, bool enabled = true)
        {
            var parts = text.Split('	');
            var it = new ToolStripMenuItem(parts[0], null, (_, _) => a()) { Checked = on, Enabled = enabled };
            if (parts.Length > 1) it.ShortcutKeyDisplayString = parts[1];   // shown at the right, like a menu's keys
            items.Add(it);
        }
        object? target = sel switch { Sel.Widget => SelWidget, Sel.Module => selModule, Sel.Bar => bar.Bar, _ => null };
        if (target != null)
        {
            var slots = FrameSlots(target).ToList();
            // the picked part's frame first: that's the one people mean
            if (selPart is Part sp) slots = slots.OrderBy(x => x.Prop.Name == sp.FrameProp ? 0 : 1).ToList();
            foreach (var slot in slots.Take(4))
            {
                var fm = new ToolStripMenuItem(slots.Count == 1 || slot.Prop.Name == "Frame" && target is not BarOptions ? "Frame" : $"Frame: {slot.Label}");
                var cur = slot.Value;
                var names = new List<(string v, string t)> { ("auto", "auto (the default)"), ("none", "none (no frame)") };
                names.AddRange(theme.Frames.Select(f => (f.Name, f.Name)));
                foreach (var (v, t) in names)
                    Item(fm.DropDownItems, t, () =>
                    {
                        slot.Value = v;
                        if (v != "none" && slot.Target is PanelOptions po && slot.Prop.Name == "Frame") po.Panel = true;
                        DesignChanged(); SaveNow(); designGrid.Refresh(); UpdateRightSide();
                    }, cur.Equals(v, StringComparison.OrdinalIgnoreCase));
                fm.DropDownItems.Add(new ToolStripSeparator());
                Item(fm.DropDownItems, "Edit this frame…", () => { advanced = false; UpdateRightSide(); OpenFrameEditor(slot); });
                Item(fm.DropDownItems, "Copy it just for this, then edit…", () => { advanced = false; UpdateRightSide(); if (CopyFrameFor(slot) is Glyph.Render.FrameOptions f) OpenFrameEditor(slot, f); });
                m.Items.Add(fm);
            }
            if (slots.Count > 0) m.Items.Add(new ToolStripSeparator());
        }
        if (SelWidget is WidgetOptions w)
        {
            Item(m.Items, "Duplicate\tCtrl+D", DuplicateSelected);
            Item(m.Items, "Delete\tDel", DeleteSelected);
            Item(m.Items, "Bring to front", () => Reorder(1));
            Item(m.Items, "Send to back", () => Reorder(-1));
            Item(m.Items, w.Enabled ? "Hide" : "Show", () => { w.Enabled = !w.Enabled; DesignChanged(); SaveNow(); UpdateRightSide(); });
            m.Items.Add(new ToolStripSeparator());
        }
        else if (sel == Sel.Module) { Item(m.Items, "Delete module", DeleteSelected); m.Items.Add(new ToolStripSeparator()); }
        var add = new ToolStripMenuItem("Add a widget here");
        foreach (var t in WidgetsFile.Types.Keys)
            Item(add.DropDownItems, $"{t}  —  {WidgetsFile.Help[t]}", () => AddWidgetAt(t, new RectangleF(screenPoint.X, screenPoint.Y, 240, 90), false));
        m.Items.Add(add);
        Item(m.Items, "Background settings", () => Select(Sel.Background));
        Item(m.Items, "Bar settings", () => Select(Sel.Bar));
        m.Items.Add(new ToolStripSeparator());
        Item(m.Items, "Undo\tCtrl+Z", Undo, enabled: historyAt > 0);
        Item(m.Items, "Redo\tCtrl+Y", Redo, enabled: historyAt >= 0 && historyAt < history.Count - 1);
        m.Show(view, at);
    }

    static string AnchorFor(RectangleF r, RectangleF a)
    {
        float cx = (r.X + r.Width / 2 - a.X) / a.Width, cy = (r.Y + r.Height / 2 - a.Y) / a.Height;
        string v = cy < 0.34f ? "top" : cy > 0.66f ? "bottom" : "";
        string h = cx < 0.34f ? "left" : cx > 0.66f ? "right" : "";
        return v.Length > 0 && h.Length > 0 ? $"{v}_{h}" : v.Length > 0 ? v : h.Length > 0 ? h : "center";
    }

    /// Turns a rectangle on the screen into the widget's anchor offsets (and size, if `size`).
    void PlaceWidget(WidgetOptions w, RectangleF r, bool size)
    {
        var a = info!.Area;
        var an = w.Anchor;
        bool left = an is "top_left" or "left" or "bottom_left", right = an is "top_right" or "right" or "bottom_right";
        bool top = an.StartsWith("top"), bottom = an.StartsWith("bottom");
        w.OffsetX = (int)Math.Round(left ? r.X - a.X : right ? a.Right - r.Right : r.X + r.Width / 2 - (a.X + a.Width / 2));
        w.OffsetY = (int)Math.Round(top ? r.Y - a.Y : bottom ? a.Bottom - r.Bottom : r.Y + r.Height / 2 - (a.Y + a.Height / 2));
        // a stretched side counts from the left / top edge whatever it sits against (and keeps the same gap at the other)
        if (w.StretchW) w.OffsetX = Math.Max(0, (int)Math.Round(r.X - a.X));
        if (w.StretchH) w.OffsetY = Math.Max(0, (int)Math.Round(r.Y - a.Y));
        if (size)
        {
            if (w is PanelOptions p) { p.Width = (int)r.Width; p.Height = (int)r.Height; }
            else if (w is VideoOptions vo) { vo.Width = Math.Max(16, (int)r.Width); vo.Height = Math.Max(16, (int)r.Height); }
            else if (w is ShortcutsOptions so) so.Columns = Math.Max(1, (int)Math.Round(r.Width / (so.ItemWidth + so.Spacing)));
        }
        RefreshWidgets(w);
        designGrid.Refresh();
        SaveSoon(ref dirtyWidgets);
        SyncBasics();
    }
}
