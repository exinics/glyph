using System.Runtime.InteropServices;
using Glyph.Bar;
using Glyph.Options;
using Glyph.Render;

namespace Glyph.UI;

/// Undo and redo (Ctrl+Z, Ctrl+Y / Ctrl+Shift+Z) for everything about the theme being edited: the Design page,
/// frames, colours, wallpaper, bar, widgets, variables and animations. After every save the theme's files are
/// remembered; undo writes the ones before back and reloads them (the desktop follows, as with any save).
/// Shortcuts, hotkeys and General aren't part of a theme, so they aren't undone.
internal sealed partial class SettingsForm
{
    static readonly string[] ThemeFiles = { "theme.toml", "wallpaper.toml", "widgets.toml", "bar.toml", "frames.toml", "animations.toml", "variables.toml" };
    const int HistoryMax = 80;

    readonly List<Dictionary<string, string?>> history = new();
    int historyAt = -1;
    string historyTheme = "";
    bool restoring;
    Button? undoButton, redoButton;

    Dictionary<string, string?> ReadThemeFiles()
    {
        var d = new Dictionary<string, string?>();
        var prev = historyAt >= 0 && historyAt < history.Count ? history[historyAt] : null;
        foreach (var f in ThemeFiles)
        {
            var path = Path.Combine(Paths.ThemeDir(themeName), f);
            string? text = null;
            try { if (File.Exists(path)) text = File.ReadAllText(path); } catch { }
            // the same text as last time: keep one copy of it
            if (prev != null && prev.TryGetValue(f, out var p) && p == text) text = p;
            d[f] = text;
        }
        return d;
    }

    static bool SameFiles(Dictionary<string, string?> a, Dictionary<string, string?> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// Starts a fresh history (a theme was opened).
    void ResetHistory()
    {
        history.Clear(); historyAt = -1;
        historyTheme = themeName;
        if (themeName.Length > 0) { history.Add(ReadThemeFiles()); historyAt = 0; }
        UpdateUndoButtons();
    }

    /// Remembers the theme's files after a save (a no-op when nothing changed).
    void Record()
    {
        if (restoring || themeName.Length == 0) return;
        if (historyTheme != themeName) { ResetHistory(); return; }
        var now = ReadThemeFiles();
        if (historyAt >= 0 && SameFiles(now, history[historyAt])) return;
        if (historyAt < history.Count - 1) history.RemoveRange(historyAt + 1, history.Count - historyAt - 1);
        history.Add(now); historyAt = history.Count - 1;
        while (history.Count > HistoryMax) { history.RemoveAt(0); historyAt--; }
        UpdateUndoButtons();
    }

    void Undo() => Step(-1);
    void Redo() => Step(1);

    void Step(int d)
    {
        SaveNow();   // a change still waiting to be saved becomes a step of its own first
        int to = historyAt + d;
        if (to < 0 || to >= history.Count) { status.Text = d < 0 ? "Nothing to undo." : "Nothing to redo."; return; }
        historyAt = to;
        Restore(history[to]);
        status.Text = d < 0 ? $"Undone. Ctrl+Y redoes it ({historyAt} more step{(historyAt == 1 ? "" : "s")} can be undone)." : "Redone. Ctrl+Z undoes it again.";
        UpdateUndoButtons();
    }

    /// Writes a remembered set of the theme's files back and reloads them, keeping what was picked.
    void Restore(Dictionary<string, string?> files)
    {
        restoring = true;
        try
        {
            foreach (var (f, text) in files)
            {
                var path = Path.Combine(Paths.ThemeDir(themeName), f);
                string? cur = File.Exists(path) ? File.ReadAllText(path) : null;
                if (cur == text) continue;
                if (text == null) File.Delete(path); else SafeFile.Write(path, text);
            }
            // what to pick again after the reload
            var keepSel = sel; int keepIndex = selIndex; string? keepPart = selPart?.Name;
            (int list, int index)? keepModule = null;
            if (selModule != null)
                foreach (var (l, i) in new[] { (bar.Left, 0), (bar.Center, 1), (bar.Right, 2) })
                    if (l.IndexOf(selModule) is int k && k >= 0) keepModule = (i, k);
            var keepFrame = (frameList.SelectedItem as FrameOptions)?.Name;
            var keepPane = pane; bool keepAdvanced = advanced;

            SelectTheme(themeName);

            if (keepFrame != null && theme.Frames.FirstOrDefault(f => f.Name == keepFrame) is FrameOptions fo) frameList.SelectedItem = fo;
            if (keepSel == Sel.Widget && keepIndex >= 0 && keepIndex < widgets.Widgets.Count)
            {
                pane = keepPane; advanced = keepAdvanced;
                Select(Sel.Widget, keepIndex, null, keepPart != null ? info?.Parts.FirstOrDefault(p => p.fileIndex == keepIndex && p.part.Name == keepPart).part : null);
            }
            else if (keepSel == Sel.Module && keepModule is (int li, int mi) && new[] { bar.Left, bar.Center, bar.Right }[li] is var list && mi < list.Count)
                Select(Sel.Module, -1, list[mi]);
            else Select(keepSel is Sel.Widget or Sel.Module ? Sel.Background : keepSel);
            preview?.Reload();
        }
        catch (Exception e) { status.Text = "Couldn't undo: " + e.Message; }
        finally { restoring = false; }
    }

    void UpdateUndoButtons()
    {
        if (undoButton != null) undoButton.Enabled = historyAt > 0;
        if (redoButton != null) redoButton.Enabled = historyAt >= 0 && historyAt < history.Count - 1;
    }

    [DllImport("user32.dll")] static extern IntPtr GetFocus();

    /// True while the keyboard is in a text box (there Ctrl+Z undoes typing, arrows move the caret).
    static bool Typing() => Control.FromHandle(GetFocus()) is TextBoxBase or ComboBox { DropDownStyle: ComboBoxStyle.DropDown } or NumericUpDown or UpDownBase
                            || Control.FromHandle(GetFocus())?.Parent is UpDownBase;

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!Typing())
        {
            if (keyData == (Keys.Control | Keys.Z)) { Undo(); return true; }
            if (keyData == (Keys.Control | Keys.Y) || keyData == (Keys.Control | Keys.Shift | Keys.Z)) { Redo(); return true; }
            if (currentPage == "Design" && DesignKey(keyData)) return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
