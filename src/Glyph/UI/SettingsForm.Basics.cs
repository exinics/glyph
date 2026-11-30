using System.ComponentModel;
using System.Reflection;
using Glyph.Bar;
using Glyph.Options;
using Glyph.Render;
using Glyph.Widgets;

namespace Glyph.UI;

/// The Design page's right side, made simple: "Basics" shows what most changes need (the frames a widget is drawn
/// with, one row per part, where it sits and how big it is, its animations and its own settings); "Advanced" is
/// everything else (every option by part, the part's frame in full, the animations list). Editing a frame opens it
/// right here with its common options, and says what else uses it.
internal sealed partial class SettingsForm
{
    bool advanced;
    readonly FlowLayoutPanel tabStrip = new() { Dock = DockStyle.Top, Height = 44, WrapContents = false, Padding = new Padding(0, 4, 0, 4) };
    readonly Panel basicsPane = new() { Dock = DockStyle.Fill };
    readonly Panel basicsTop = new() { Dock = DockStyle.Top, AutoScroll = true };
    readonly Label basicsGridLabel = new() { Dock = DockStyle.Top, Height = 34, TextAlign = ContentAlignment.BottomLeft, Font = new Font("Segoe UI Semibold", 10.5f), UseMnemonic = false };
    readonly PropertyGrid basicsGrid = Grid();
    readonly Panel advancedBox = new() { Dock = DockStyle.Fill, Visible = false };
    readonly Panel frameEditPane = new() { Dock = DockStyle.Fill, Visible = false };
    readonly PropertyGrid frameEditGrid = Grid();
    readonly Label frameEditTitle = new() { Dock = DockStyle.Top, Height = 30, Font = new Font("Segoe UI Semibold", 10.5f), UseMnemonic = false, AutoEllipsis = true };
    readonly Label frameEditInfo = Hint("", 48);
    readonly CheckBox frameEditAll = new() { Text = "Show every frame option", AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(2, 4, 0, 4) };
    readonly ToolTip basicsTips = new();
    Button? bBasics, bAdvanced;
    FrameOptions? editingFrame;
    Slot? editingSlot;
    string? hoverFrameProp;   // a frame row under the mouse: its part is lit on the preview
    bool fillingBasics;
    NumericUpDown? numX, numY, numW, numH;

    /// One option that picks a frame (a widget's Frame, a menu's Tab frame…), with a plain name for the part it styles.
    sealed record Slot(object Target, PropertyInfo Prop, string Label, string Help)
    {
        public string Value { get => (string)(Prop.GetValue(Target) ?? ""); set => Prop.SetValue(Target, value); }
    }

    sealed record Choice(string Value, string Text) { public override string ToString() => Text; }

    /// The frame options in the short list (the rest show with "Show every frame option").
    static readonly HashSet<string> CommonFrame = new()
    {
        "Padding", "Radius", "Fill", "FillOpacity", "Border", "BorderWidth", "BorderOpacity", "Header", "TitleColor", "TitleUpper",
        "HoverFill", "Shadow", "Glow", "Pattern", "CutTopLeft", "CutBottomRight",
    };

    void BuildRight(Control host)
    {
        Button TB(string text, Action a) { var b = new Button { Text = text, AutoSize = true, Height = 32, Padding = new Padding(10, 0, 10, 0), Margin = new Padding(0, 0, 6, 0) }; b.Click += (_, _) => a(); tabStrip.Controls.Add(b); return b; }
        bBasics = TB("Basics", () => { advanced = false; UpdateRightSide(); });
        bAdvanced = TB("Advanced", () => { advanced = true; UpdateRightSide(); });
        basicsTips.SetToolTip(bBasics, "The common things: frames, position and size, animations, the widget's own settings.");
        basicsTips.SetToolTip(bAdvanced, "Every option, picked part by part, with the part's frame and the animations in full.");

        basicsPane.Controls.Add(basicsGrid);
        basicsPane.Controls.Add(basicsGridLabel);
        basicsPane.Controls.Add(basicsTop);
        basicsGrid.PropertyValueChanged += (_, _) => { DesignChanged(); designGrid.Refresh(); };
        basicsPane.SizeChanged += (_, _) => FitBasicsTop();

        BuildPanes(advancedBox);

        var fb = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, WrapContents = false, Padding = new Padding(0, 4, 0, 4) };
        Button FB(string text, string tip, Action a) { var b = new Button { Text = text, AutoSize = true, Height = 32, Padding = new Padding(6, 0, 6, 0), Margin = new Padding(0, 0, 6, 0) }; b.Click += (_, _) => a(); basicsTips.SetToolTip(b, tip); fb.Controls.Add(b); return b; }
        FB("← Back", "Back to the widget.", UpdateRightSide);
        FB("Copy just for this", "Make a copy of this frame used only here, so the others that use it stay as they are.", () =>
        {
            if (editingSlot is Slot s && CopyFrameFor(s) is FrameOptions c) OpenFrameEditor(s, c);
        });
        FB("Frames page", "Open this frame on the Frames page (every frame, with a bigger preview).", () =>
        {
            if (editingFrame == null) return;
            ShowPage("Frames");
            frameList.SelectedItem = editingFrame;
        });
        frameEditPane.Controls.Add(frameEditGrid);
        frameEditPane.Controls.Add(frameEditAll);
        frameEditPane.Controls.Add(frameEditInfo);
        frameEditPane.Controls.Add(fb);
        frameEditPane.Controls.Add(frameEditTitle);
        frameEditAll.CheckedChanged += (_, _) => ShowFrameGrid();
        frameEditGrid.PropertyValueChanged += (_, e) =>
        {
            Changed(ref dirtyFrames); SaveNow();
            if (e.ChangedItem?.PropertyDescriptor?.Name == nameof(FrameOptions.Name)) RefreshFrames();
        };

        var body = new Panel { Dock = DockStyle.Fill };
        body.Controls.Add(basicsPane);
        body.Controls.Add(advancedBox);
        body.Controls.Add(frameEditPane);
        host.Controls.Add(body);
        host.Controls.Add(tabStrip);
        host.Controls.Add(selLabel);
    }

    /// Basics or Advanced for what's picked (the background and the theme look only have the full list).
    void UpdateRightSide()
    {
        bool hasBasics = sel is Sel.Widget or Sel.Module or Sel.Bar;
        tabStrip.Visible = hasBasics;
        frameEditPane.Visible = false; editingFrame = null; editingSlot = null;
        bool adv = !hasBasics || advanced;
        advancedBox.Visible = adv;
        basicsPane.Visible = !adv;
        foreach (var (b, on) in new[] { (bBasics, !adv), (bAdvanced, adv) })
            if (b != null) { b.BackColor = on ? Dark.Accent : Dark.Raised; b.ForeColor = on ? Color.White : Dark.Text; b.FlatAppearance.BorderColor = on ? Dark.Accent : Dark.Line; }
        if (!adv) BuildBasics();
    }

    IEnumerable<Slot> FrameSlots(object target)
    {
        var props = target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(PropsView.IsFrame).ToList();
        // the whole box first, then the parts in the order the options are written
        foreach (var p in props.OrderBy(p => p.Name == "Frame" ? 0 : 1))
        {
            var help = p.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "";
            string label = p.Name == "Frame"
                ? target switch { WidgetOptions => "Whole box", BarOptions => "Whole bar", _ => "This module" }
                : p.Name == "ModuleFrame" ? "Every module"
                : (p.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName ?? Friendly.Spaced(p.Name)).Replace(" frame", "", StringComparison.OrdinalIgnoreCase);
            if (label.Length > 0) label = char.ToUpperInvariant(label[0]) + label[1..];
            yield return new Slot(target, p, label, help);
        }
    }

    /// The frame a slot shows now ("auto" followed to what it stands for).
    string ResolvedFrame(Slot s)
    {
        var v = s.Value;
        if (v != "auto") return v;
        if (s.Target is WidgetOptions && s.Prop.Name == "Frame") return theme.Options.Ui.PanelFrame;
        if (s.Target is BarModuleOptions && s.Prop.Name == "Frame") return bar.Bar.ModuleFrame;
        return v;
    }

    void MarkFor(object target)
    {
        if (target is WidgetOptions) MarkWidgets(); else MarkBar();
    }

    void BuildBasics()
    {
        fillingBasics = true;
        basicsTop.SuspendLayout();
        foreach (Control c in basicsTop.Controls.Cast<Control>().ToList()) c.Dispose();
        basicsTop.Controls.Clear();
        numX = numY = numW = numH = null;
        var inner = new Panel { Location = new Point(0, 0), Width = Math.Max(200, basicsTop.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2), Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right };
        var rows = new List<Control>();
        object? target = sel switch { Sel.Widget => SelWidget, Sel.Module => selModule, Sel.Bar => bar.Bar, _ => null };
        if (target == null) { basicsTop.ResumeLayout(); fillingBasics = false; return; }

        if (target is WidgetOptions w)
        {
            rows.Add(ActionsRow(w));
            rows.Add(SectionLabel("Frame"));
            rows.Add(Note(selPart is Part sp && !string.IsNullOrEmpty(sp.FrameProp) && !sp.FrameProp.StartsWith("theme:")
                ? $"You picked \"{sp.Name}\": its frame is the highlighted row. Point at a row to see its part on the preview."
                : "The box design each part is drawn with (point at a row to see the part). Edit changes that frame everywhere it's used; Copy makes one just for this."));
            if (w is PanelOptions po && !po.Panel)
                rows.Add(Check("Draw a box behind it (frames need one)", false, v => { po.Panel = v; DesignChanged(); SaveNow(); BuildBasics(); }));
            foreach (var s in FrameSlots(w)) rows.Add(FrameRow(s));

            rows.Add(SectionLabel("Position and size"));
            rows.Add(AnchorRow(w));
            numX = Num(-8000, 8000, w.OffsetX, v => { w.OffsetX = v; DesignChanged(); designGrid.Refresh(); });
            numY = Num(-8000, 8000, w.OffsetY, v => { w.OffsetY = v; DesignChanged(); designGrid.Refresh(); });
            rows.Add(Pair("Offset X / Y", numX, numY, "Pixels from the edge(s) it sits against (from the middle for Centre). Dragging on the preview changes these."));
            if (w is PanelOptions pw)
            {
                numW = Num(0, 4000, pw.Width, v => { pw.Width = v; DesignChanged(); designGrid.Refresh(); });
                numH = Num(0, 4000, pw.Height, v => { pw.Height = v; DesignChanged(); designGrid.Refresh(); });
                rows.Add(Pair("Width / height", numW, numH, "0 = just fit what's in it. Drag the corner on the preview to set them."));
            }
            else if (w is VideoOptions vw)
            {
                numW = Num(16, 8000, vw.Width, v => { vw.Width = v; DesignChanged(); designGrid.Refresh(); });
                numH = Num(16, 8000, vw.Height, v => { vw.Height = v; DesignChanged(); designGrid.Refresh(); });
                rows.Add(Pair("Width / height", numW, numH, null));
            }
            rows.Add(ChoiceRow("Stretch", new[] { ("none", "No: its own size"), ("width", "Across the screen"), ("height", "Down the screen"), ("both", "Fill the screen") }, w.Stretch,
                v => { w.Stretch = v; DesignChanged(); SaveNow(); designGrid.Refresh(); }, "Stretch it between the offsets on both sides."));

            rows.Add(SectionLabel("Animations"));
            rows.Add(AnimRow(w));

            // its own settings (what it shows), not the placement or box ones shown above
            var own = new HashSet<string>(w.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(p => !PropsView.IsFrame(p)).Select(p => p.Name));
            if (w is PanelOptions)
            {
                own.UnionWith(new[] { "Title", "TitleRight", "Scale" });
                own.UnionWith(typeof(PanelOptions).GetProperties().Where(p => p.GetCustomAttribute<CategoryAttribute>()?.Category == "Colours").Select(p => p.Name));
            }
            basicsGridLabel.Text = $"What the {w.Type} widget shows";
            basicsGrid.SelectedObject = new PropsView(w, p => own.Contains(p.Name));
        }
        else
        {
            rows.Add(SectionLabel("Frame"));
            rows.Add(Note(target is BarOptions
                ? "Frames for the bar and its modules. Edit changes the frame everywhere it's used; Copy makes one just for this."
                : "The frame around this module. auto = the bar's module frame."));
            foreach (var s in FrameSlots(target)) rows.Add(FrameRow(s));
            if (target is BarModuleOptions m) rows.Insert(0, ModuleActions(m));
            basicsGridLabel.Text = target is BarOptions ? "The bar's settings" : "This module's settings";
            basicsGrid.SelectedObject = new PropsView(target, p => !(p.PropertyType == typeof(string) && p.Converter is FrameNameConverter));
        }
        basicsGrid.ExpandAllGridItems();
        Friendly.Tidy(basicsGrid);

        // rows top to bottom (a control docked to the top later goes above: send each new one under the others)
        foreach (var r in rows) { r.Dock = DockStyle.Top; inner.Controls.Add(r); r.BringToFront(); }
        basicsTop.Controls.Add(inner);
        Dark.Apply(inner);
        inner.BackColor = Dark.Bg;
        foreach (var r in rows) HighlightRow(r);
        inner.PerformLayout();
        inner.Height = rows.Sum(r => r.Height + r.Margin.Vertical) + 6;
        basicsTop.ResumeLayout();
        FitBasicsTop();
        fillingBasics = false;
    }

    void FitBasicsTop()
    {
        if (basicsTop.Controls.Count == 0) return;
        var inner = basicsTop.Controls[0];
        int max = Math.Max(160, (int)(basicsPane.Height * 0.56));
        basicsTop.Height = Math.Min(inner.Height, max);
        inner.Width = Math.Max(200, basicsTop.ClientSize.Width);
    }

    /// Keeps the numbers in step after a drag on the preview.
    void SyncBasics()
    {
        if (SelWidget is not WidgetOptions w || basicsPane.Visible == false) return;
        fillingBasics = true;
        try
        {
            static void Set(NumericUpDown? n, int v) { if (n != null) n.Value = Math.Clamp(v, (int)n.Minimum, (int)n.Maximum); }
            Set(numX, w.OffsetX); Set(numY, w.OffsetY);
            if (w is PanelOptions p) { Set(numW, p.Width); Set(numH, p.Height); }
            else if (w is VideoOptions v) { Set(numW, v.Width); Set(numH, v.Height); }
        }
        finally { fillingBasics = false; }
    }

    // ───────── rows ─────────

    Label SectionLabel(string text) => new() { Text = text, Height = 34, TextAlign = ContentAlignment.BottomLeft, Font = new Font("Segoe UI Semibold", 10.5f), UseMnemonic = false, Tag = "section" };

    static Label Note(string text) => Hint(text, 40);

    Control Row(string label, Control fill, string? tip, params Control[] right)
    {
        var row = new Panel { Height = 38, Padding = new Padding(0, 5, 0, 5) };
        fill.Dock = DockStyle.Fill;
        row.Controls.Add(fill);
        foreach (var b in right) { b.Dock = DockStyle.Right; row.Controls.Add(b); }   // the last one docks first: right-most
        var l = new Label { Text = label, Dock = DockStyle.Left, Width = 118, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false };
        row.Controls.Add(l);
        if (tip != null) { basicsTips.SetToolTip(l, tip); basicsTips.SetToolTip(fill, tip); }
        return row;
    }

    Button Small(string text, string tip, Action a)
    {
        var b = new Button { Text = text, Width = 62, Margin = new Padding(4, 0, 0, 0) };
        b.Click += (_, _) => a();
        basicsTips.SetToolTip(b, tip);
        return b;
    }

    NumericUpDown Num(int min, int max, int value, Action<int> set)
    {
        var n = new NumericUpDown { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Width = 90 };
        n.ValueChanged += (_, _) => { if (!fillingBasics) set((int)n.Value); };
        return n;
    }

    Control Pair(string label, Control a, Control b, string? tip)
    {
        var box = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, Padding = Padding.Empty };
        box.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); box.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        a.Dock = b.Dock = DockStyle.Fill; a.Margin = new Padding(0, 0, 4, 0); b.Margin = new Padding(4, 0, 0, 0);
        box.Controls.Add(a, 0, 0); box.Controls.Add(b, 1, 0);
        return Row(label, box, tip);
    }

    Control Check(string text, bool value, Action<bool> set)
    {
        var c = new CheckBox { Text = text, Checked = value, Height = 32, AutoSize = false, Padding = new Padding(2, 0, 0, 0) };
        c.CheckedChanged += (_, _) => { if (!fillingBasics) set(c.Checked); };
        return c;
    }

    Control ChoiceRow(string label, (string value, string text)[] items, string current, Action<string> set, string? tip)
    {
        var cb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        foreach (var (v, t) in items) cb.Items.Add(new Choice(v, t));
        cb.SelectedIndex = Math.Max(0, Array.FindIndex(items, i => i.value == current));
        cb.SelectedIndexChanged += (_, _) => { if (!fillingBasics && cb.SelectedItem is Choice c) set(c.Value); };
        return Row(label, cb, tip);
    }

    static readonly (string value, string text)[] Anchors =
    {
        ("top_left", "Top left"), ("top", "Top"), ("top_right", "Top right"), ("left", "Left"), ("center", "Centre"),
        ("right", "Right"), ("bottom_left", "Bottom left"), ("bottom", "Bottom"), ("bottom_right", "Bottom right"),
    };

    Control AnchorRow(WidgetOptions w) => ChoiceRow("Sits against", Anchors, w.Anchor, v =>
    {
        // keep it where it is on the screen: only what its offsets are measured from changes
        var r = SelectedRect();
        w.Anchor = v;
        if (r is RectangleF rect && info != null) PlaceWidget(w, rect, false);
        else { DesignChanged(); SaveNow(); }
        SyncBasics();
    }, "The corner or edge of the screen it's measured from. It stays where it is when you change this.");

    Control FrameRow(Slot s)
    {
        var cb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 260 };
        string autoText = s.Target is WidgetOptions && s.Prop.Name == "Frame" ? $"auto ({theme.Options.Ui.PanelFrame})"
            : s.Target is BarModuleOptions && s.Prop.Name == "Frame" ? $"auto ({bar.Bar.ModuleFrame})" : "auto";
        var choices = new List<Choice> { new("auto", autoText), new("none", "none") };
        choices.AddRange(theme.Frames.Select(f => new Choice(f.Name, f.Name)));
        var cur = s.Value;
        if (!choices.Any(c => c.Value.Equals(cur, StringComparison.OrdinalIgnoreCase))) choices.Add(new Choice(cur, cur + "  (missing)"));
        foreach (var c in choices) cb.Items.Add(c);
        cb.SelectedItem = choices.First(c => c.Value.Equals(cur, StringComparison.OrdinalIgnoreCase));
        cb.SelectedIndexChanged += (_, _) =>
        {
            if (fillingBasics || cb.SelectedItem is not Choice c) return;
            s.Value = c.Value;
            if (c.Value != "none" && s.Target is PanelOptions po && s.Prop.Name == "Frame" && !po.Panel) po.Panel = true;
            DesignChanged(); SaveNow(); designGrid.Refresh();
            BeginInvoke(BuildBasics);   // the box tick, and Edit / Copy now act on the new frame
        };
        var edit = Small("Edit", "Change this frame (its colours, border, corners…). Every part that uses it changes too.", () => OpenFrameEditor(s));
        var copy = Small("Copy", "Make a copy of this frame just for this part, then change it.", () => { if (CopyFrameFor(s) is FrameOptions f) OpenFrameEditor(s, f); });
        var row = Row(s.Label, cb, s.Help, edit, copy);
        row.Tag = s;
        void Hover(Control c)
        {
            c.MouseEnter += (_, _) => { hoverFrameProp = s.Prop.Name; view.Invalidate(); };
            c.MouseLeave += (_, _) => { if (!row.ClientRectangle.Contains(row.PointToClient(Cursor.Position))) { hoverFrameProp = null; view.Invalidate(); } };
            foreach (Control k in c.Controls) Hover(k);
        }
        Hover(row);
        return row;
    }

    /// The frame row of the part picked on the preview stands out.
    void HighlightRow(Control r)
    {
        if (r.Tag is Slot s && selPart is Part p && p.FrameProp == s.Prop.Name)
            foreach (Control c in r.Controls) if (c is Label l) { l.ForeColor = Dark.Accent; l.Font = new Font(l.Font, FontStyle.Bold); }
        if (r is Label { Tag: "section" } sec) sec.ForeColor = Dark.Accent;
    }

    Control ActionsRow(WidgetOptions w)
    {
        var f = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Padding = new Padding(0, 4, 0, 0) };
        void B(string text, string tip, Action a) { var b = new Button { Text = text, AutoSize = true, Height = 30, Padding = new Padding(2, 0, 2, 0), Margin = new Padding(0, 0, 5, 5) }; b.Click += (_, _) => a(); basicsTips.SetToolTip(b, tip); f.Controls.Add(b); }
        B("Duplicate", "A copy of it, a little to the side (Ctrl+D).", DuplicateSelected);
        B("Delete", "Remove it (Delete key). Ctrl+Z brings it back.", DeleteSelected);
        B("To front", "Draw it over the others.", () => Reorder(1));
        B("To back", "Draw it under the others.", () => Reorder(-1));
        B(w.Enabled ? "Hide" : "Show", "Turn it off without deleting it (it stays in the list).", () => { w.Enabled = !w.Enabled; DesignChanged(); SaveNow(); BuildBasics(); });
        return f;
    }

    Control ModuleActions(BarModuleOptions m)
    {
        var f = new FlowLayoutPanel { Height = 40, WrapContents = false, Padding = new Padding(0, 4, 0, 0) };
        var b = new Button { Text = "Delete", AutoSize = true, Height = 30, Margin = new Padding(0, 0, 5, 0) };
        b.Click += (_, _) => DeleteSelected();
        f.Controls.Add(b);
        return f;
    }

    Control AnimRow(WidgetOptions w)
    {
        int n = anims.Tweens.Count(t => Targets(t, w));
        var l = new Label { Text = n == 0 ? "None yet." : $"{n} on this widget (Advanced > Animations to change them).", AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Dark.Dim };
        Button? add = null;
        add = Small("Add ▾", "Ready-made animations: fade in, rise in, lift on hover, bob…", () =>
            DropDown(add!, TweenOptions.Presets.Select(p => (p.name, (Action)(() => { AddTween(p.make()); BuildBasics(); })))));
        var play = Small("▶ Play", "Play its appear and loop animations again.", () => { SaveNow(); preview?.Replay(); });
        var row = (Panel)Row("", l, null, add, play);
        row.Controls.OfType<Label>().Last().Width = 0;   // no name column: the note uses the width
        return row;
    }

    // ───────── editing a frame here ─────────

    void OpenFrameEditor(Slot s, FrameOptions? f = null)
    {
        f ??= theme.Frames.FirstOrDefault(x => x.Name.Equals(ResolvedFrame(s), StringComparison.OrdinalIgnoreCase));
        f ??= CopyFrameFor(s);   // no frame yet ("none"): make one for it
        if (f == null) return;
        editingFrame = f; editingSlot = s;
        frameEditTitle.Text = $"Frame \"{f.Name}\"  ·  {s.Label}";
        frameEditInfo.Text = (s.Target is PanelOptions { Panel: false } && s.Prop.Name == "Frame"
                ? "This widget doesn't draw its box yet, so the frame doesn't show on it: go Back and tick \"Draw a box behind it\".  " : "")
            + FrameUses(f.Name) + "  Changes show on all of those; \"Copy just for this\" keeps the others as they are.";
        ShowFrameGrid();
        basicsPane.Visible = advancedBox.Visible = false;
        frameEditPane.Visible = true;
    }

    void ShowFrameGrid()
    {
        if (editingFrame == null) return;
        var f = editingFrame;
        frameEditGrid.SelectedObject = frameEditAll.Checked ? f : new PropsView(f, p => CommonFrame.Contains(p.Name));
        frameEditGrid.ExpandAllGridItems();
    }

    /// Copies the slot's frame (or a plain one) under a new name and points the slot at it.
    FrameOptions? CopyFrameFor(Slot s)
    {
        var basis = theme.Frames.FirstOrDefault(f => f.Name.Equals(ResolvedFrame(s), StringComparison.OrdinalIgnoreCase));
        var copy = basis != null ? Binder.Clone(basis) : new FrameOptions();
        string owner = s.Target switch
        {
            WidgetOptions w => w.Name.Length > 0 ? w.Name : w.Type,
            BarOptions => "bar",
            BarModuleOptions m => m.Type,
            _ => "frame",
        };
        var stem = (owner + "-" + s.Label).ToLowerInvariant().Replace(' ', '-');
        var fresh = stem; int n = 2;
        while (theme.Frames.Any(f => f.Name.Equals(fresh, StringComparison.OrdinalIgnoreCase))) fresh = stem + "-" + n++;
        copy.Name = fresh;
        theme.Frames.Add(copy);
        s.Value = fresh;
        if (s.Target is PanelOptions po && s.Prop.Name == "Frame") po.Panel = true;
        RefreshFrames();
        Changed(ref dirtyFrames);
        MarkFor(s.Target);
        SaveNow();
        designGrid.Refresh();
        status.Text = $"Made the frame \"{fresh}\" just for this" + (basis != null ? $" (a copy of \"{basis.Name}\")." : ".");
        return copy;
    }
}
