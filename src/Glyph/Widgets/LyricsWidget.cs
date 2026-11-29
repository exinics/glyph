using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using Glyph.Data;
using Glyph.Options;
using Glyph.Render;
using Glyph.Ui;

namespace Glyph.Widgets;

internal sealed class LyricsOptions : PanelOptions
{
    public override string Type => "lyrics";
    public LyricsOptions() { Anchor = "bottom_left"; OffsetX = 40; OffsetY = 200; Width = 380; Panel = false; }
    [Category("Lyrics"), DisplayName("Lines before"), Description("How many sung lines to show before the current one."), Range(0, 10)] public int Before { get; set; } = 1;
    [Category("Lyrics"), DisplayName("Lines after"), Description("How many lines to show after the current one."), Range(0, 20)] public int After { get; set; } = 2;
    [Category("Lyrics"), DisplayName("Current colour"), Description("The line being sung (and, with Follow the words, the words already sung)."), Color, TypeConverter(typeof(ColorNameConverter))] public string CurrentColor { get; set; } = "bright";
    [Category("Lyrics"), DisplayName("Other lines colour"), Color, TypeConverter(typeof(ColorNameConverter))] public string OtherColor { get; set; } = "dim";
    [Category("Lyrics"), DisplayName("Current size"), Choices("normal", "large"), TypeConverter(typeof(ChoicesConverter))] public string CurrentSize { get; set; } = "large";
    [Category("Lyrics"), DisplayName("Current bold")] public bool CurrentBold { get; set; } = true;
    [Category("Lyrics"), DisplayName("Fade far lines"), Description("Lines further from the current one get fainter.")] public bool Fade { get; set; } = true;
    [Category("Lyrics"), Description("Seconds to shift the lyrics by if they come early (negative) or late (positive)."), Range(-10, 10)] public float Offset { get; set; }
    [Category("Lyrics"), DisplayName("Hide when nothing plays"), Description("(The widget is empty anyway while nothing plays or the words are being looked up.)")] public bool HideWhenIdle { get; set; } = true;

    [Category("Motion"), DisplayName("Slide"), Description("Smooth style: the lines slide up as the song moves on (the sung line rises and fades away, the next one grows into its place) instead of jumping.")] public bool Animate { get; set; } = true;
    [Category("Motion"), DisplayName("Slide time"), Description("Seconds each slide takes."), Range(0.05, 3)] public float SlideTime { get; set; } = 0.55f;
    [Category("Motion"), DisplayName("Follow the words"), Description("Smooth style: the line being sung lights up as it's sung. sweep = a smooth fill along the letters, words = each word lights up when it's reached, off = the whole line at once. Uses word timings when the lyrics have them, else spreads the line at singing speed."), Choices("sweep", "words", "off"), TypeConverter(typeof(ChoicesConverter))] public string Flow { get; set; } = "sweep";
    [Category("Motion"), DisplayName("Unsung colour"), Description("The words of the current line still to come. auto = the current colour, faint."), Color, TypeConverter(typeof(ColorNameConverter))] public string UnsungColor { get; set; } = "auto";
    [Category("Motion"), DisplayName("Frame rate"), Description("Frames per second while it moves (higher = smoother, more CPU). It only moves while a line slides or fills."), Range(5, 60)] public int Fps { get; set; } = 30;
}

/// Widgets that move at their own frame rate (the desktop runs at it while only they move).
internal interface IOwnRate
{
    bool OwnRate { get; }
    int Fps { get; }
}

/// The words of the song playing, the line being sung highlighted (time-synced lyrics from lrclib.net). In the
/// smooth style the lines slide up as the song goes on and the current line fills in as it's sung.
internal sealed class LyricsWidget : PanelWidget, IOwnRate
{
    readonly LyricsOptions o;
    public LyricsWidget(LyricsOptions o, Theme t) : base(o, t) { this.o = o; }

    static readonly Stopwatch clock = Stopwatch.StartNew();
    static double Now => clock.Elapsed.TotalSeconds;

    // the slide: `scroll` = which line is at the current line's place (fractional while sliding)
    int target = int.MinValue;
    double slideStart = -1;
    float fromScroll;
    bool moving;

    public override bool Animated => base.Animated || moving;
    protected override string EmptyHint => "the words show here while a song with lyrics plays";
    public bool OwnRate => moving && !base.Animated;
    public int Fps => o.Fps;

    protected override ColEl? Build(WidgetEnv e)
    {
        Lyrics.Use();
        moving = false;
        if (!Media.HasSession && o.HideWhenIdle) return null;
        var p = e.Painter;
        if (p.Terminal || p.Canvas == null || !o.Animate || !Lyrics.Synced) return BuildStill(e);
        var all = Lyrics.All;
        if (all.Count == 0) return null;

        double pos = Media.Position + o.Offset;
        int cur = Lyrics.IndexAt(all, pos);
        float s = ScrollNow(cur);
        bool sliding = slideStart >= 0;
        bool filling = o.Flow != "off" && cur >= 0 && Lyrics.SungChars(all, cur, pos) < all[cur].Text.Length;
        double nextIn = cur + 1 < all.Count ? all[cur + 1].At - pos : -1;
        // keep moving while sliding or filling, and from just before the next line starts (so the slide starts on time)
        moving = sliding || (Media.Playing && (filling || (nextIn >= 0 && nextIn < 0.3)));

        float big = Big, lineH = LineH(p), gap = Gap(p);
        var look = new Look(p.Font, p.Px(TextSize.Normal), lineH, gap);
        float width = o.Width > 0 ? o.Width - 4 : 360;
        float height = o.Before * (lineH + gap) + lineH * big + gap + o.After * (lineH + gap);
        int sung = cur >= 0 ? (int)(Lyrics.SungChars(all, cur, pos) * 2) : 0;
        var el = new DrawEl
        {
            Width = width, Height = height, Key = $"{cur}|{s:0.###}|{(o.Flow == "off" ? 0 : sung)}|{Media.Playing}",
            Paint = (c, r) => Paint(c, r, look, all),
        };
        return new ColEl { Items = { el } };
    }

    float Big => o.CurrentSize == "large" ? 1.45f : 1f;
    static float LineH(Painter p) => p.Px(TextSize.Normal) * 1.3f;
    static float Gap(Painter p) => p.LineH() * 0.25f;

    static float EaseOut(double k) { var u = 1 - Math.Clamp(k, 0, 1); return (float)(1 - u * u * u); }

    /// Where the slide is now, starting a new one when the current line changed.
    float ScrollNow(int cur)
    {
        double t = Now;
        if (cur != target)
        {
            float from = target == int.MinValue ? cur : Scroll(t);
            target = cur;
            if (Math.Abs(cur - from) > 3 || o.SlideTime <= 0) { slideStart = -1; fromScroll = cur; }   // first time, a new song or a jump: no slide
            else { slideStart = t; fromScroll = from; }
        }
        return Scroll(t);
    }

    float Scroll(double t)
    {
        if (slideStart < 0) return target;
        double k = (t - slideStart) / Math.Max(0.05, o.SlideTime);
        if (k >= 1) { slideStart = -1; return target; }
        return fromScroll + (target - fromScroll) * EaseOut(k);
    }

    // wrapped lines (at the normal size, the whole width) and how much each may grow as the current line and still
    // fit; kept while the words and sizes stay the same. One wrapping for every size = no jumps while it grows.
    readonly Dictionary<int, (List<(string text, int start)> parts, float fit)> pieces = new();
    string piecesKey = "";

    (List<(string text, int start)> parts, float fit) Pieces(Canvas c, Look look, IReadOnlyList<Lyrics.Line> all, int i, float width)
    {
        var key = $"{all.GetHashCode()}|{width}|{look.Font}|{look.Px}|{Big}|{Fonts.Version}";
        if (key != piecesKey) { pieces.Clear(); piecesKey = key; }
        if (pieces.TryGetValue(i, out var got)) return got;
        var list = new List<(string, int)>();
        var text = all[i].Text;
        // measured bold (wider) so the line still fits when it turns bold
        float W(string s) => c.Measure(s, look.Font, look.Px, o.CurrentBold);
        int start = 0, at = 0;
        string line = "";
        float widest = 0;
        foreach (var word in text.Split(' '))
        {
            var next = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && W(next) > width) { list.Add((line, start)); widest = Math.Max(widest, W(line)); start = at; line = word; }
            else line = next;
            at += word.Length + 1;
        }
        if (line.Length > 0 || list.Count == 0) { list.Add((line, start)); widest = Math.Max(widest, W(line)); }
        float fit = widest > 0 ? Math.Clamp(width / widest, 1, Big) : Big;
        got = (list, fit);
        pieces[i] = got;
        return got;
    }

    /// The font and sizes the widget was laid out with (the painter is shared: others change it before drawing).
    readonly record struct Look(string Font, float Px, float LineH, float Gap);

    void Paint(Canvas c, RectangleF r, Look look, IReadOnlyList<Lyrics.Line> all)
    {
        double pos = Media.Position + o.Offset;
        int cur = Lyrics.IndexAt(all, pos);
        float s = ScrollNow(cur);
        float lineH = look.LineH, gap = look.Gap, size = look.Px;
        Rgba current = T[o.CurrentColor], other = T[o.OtherColor];
        Rgba unsung = o.UnsungColor == "auto" ? current : T[o.UnsungColor];
        float unsungOpacity = o.UnsungColor == "auto" ? 0.38f : 1f;

        float Emph(int i) => Math.Clamp(1 - Math.Abs(i - s), 0, 1);
        // the line's size now: it grows (as far as it fits) while it's the current line
        float Scale(int i) => i < 0 || i >= all.Count ? 1 : 1 + (Pieces(c, look, all, i, r.Width).fit - 1) * Emph(i);
        float Height(int i) => i < 0 || i >= all.Count ? lineH + gap : Pieces(c, look, all, i, r.Width).parts.Count * lineH * Scale(i) + gap;

        // the line at `s` sits where the current line belongs (under `Before` lines); the others stack around it
        int f = (int)MathF.Floor(s);
        float yf = r.Y + o.Before * (lineH + gap) - (s - f) * Height(f);
        int lo = Math.Max(0, f - o.Before - 2), hi = Math.Min(all.Count - 1, f + o.After + 3);
        var ys = new Dictionary<int, float> { [f] = yf };
        for (int i = f + 1; i <= hi; i++) ys[i] = ys[i - 1] + Height(i - 1);
        for (int i = f - 1; i >= lo; i--) ys[i] = ys[i + 1] - Height(i);

        var t0 = c.Dc.Transform;
        // lines fade out over one line's height past the top and bottom edges (rising away, coming in)
        c.Dc.PushAxisAlignedClip(new Vortice.Mathematics.Rect(r.X - 4, r.Y - lineH * 1.6f, r.Width + 8, r.Height + lineH * 3.2f), Vortice.Direct2D1.AntialiasMode.PerPrimitive);
        try
        {
            for (int i = lo; i <= hi; i++)
            {
                float d = i - s;
                float alpha = o.Fade && Math.Abs(d) > 1 ? Math.Clamp(1 - 0.3f * (Math.Abs(d) - 1), 0.25f, 1) : 1;
                float em = Emph(i), scale = Scale(i);
                float y = ys[i];
                // grown around the line's top-left corner
                c.Dc.Transform = Matrix3x2.CreateScale(scale, new Vector2(r.X, y)) * t0;
                // how far it's been sung: lines before the current one are done, later ones not started
                float sungChars = o.Flow == "off" || i < cur ? float.MaxValue : i > cur ? 0 : Lyrics.SungChars(all, i, pos);
                var lit = Rgba.Lerp(other, current, em);
                var dark = Rgba.Lerp(other, unsung, em);
                float darkOpacity = 1 + (unsungOpacity - 1) * em;
                bool bold = o.CurrentBold && em >= 0.5f;
                var list = Pieces(c, look, all, i, r.Width).parts;
                for (int k = 0; k < list.Count; k++)
                {
                    var (text, start) = list[k];
                    float py = y + k * lineH * scale, ph = lineH * scale;
                    // where this piece is against the edges (screen pixels)
                    float edge = Math.Min(Math.Clamp((py - (r.Y - lineH)) / lineH, 0, 1), Math.Clamp((r.Bottom + lineH - (py + ph)) / lineH, 0, 1));
                    float a = alpha * edge * edge * (3 - 2 * edge);
                    if (a <= 0.01f) continue;
                    float local = Math.Clamp(sungChars - start, 0, text.Length);
                    DrawPiece(c, look.Font, text, r.X, y + k * lineH, size, lineH, bold, a, lit, dark, darkOpacity, local);
                }
            }
        }
        finally
        {
            c.Dc.Transform = t0;
            c.Dc.PopAxisAlignedClip();
        }
    }

    /// One wrapped piece of a line: the unsung colour, then the sung part over it (a sweep, or word by word).
    void DrawPiece(Canvas c, string font, string text, float x, float y, float size, float lineH, bool bold, float alpha, Rgba lit, Rgba dark, float darkOpacity, float sung)
    {
        if (text.Length == 0) return;
        var box = new RectangleF(x, y, 100000, lineH * 1.25f);
        if (sung >= text.Length) { c.Text(text, box, lit, font, size, bold, "left", false, alpha); return; }
        c.Text(text, box, dark, font, size, bold, "left", false, alpha * darkOpacity);
        if (sung <= 0) return;
        float W(string s) => c.Measure(s, font, size, bold);
        if (o.Flow == "words")
        {
            // whole words: each one lights up (quickly fading in) once the singing reaches it
            int at = 0;
            foreach (var word in text.Split(' '))
            {
                float k = Math.Clamp((sung - at) / 1.5f, 0, 1);
                if (k <= 0) break;
                float wx = x + (at > 0 ? W(text[..at]) : 0);
                c.Text(word, new RectangleF(wx, y, 100000, lineH * 1.25f), lit, font, size, bold, "left", false, alpha * k);
                at += word.Length + 1;
            }
            return;
        }
        // a sweep along the letters, part way through the one being sung, with a soft leading edge
        int n = (int)sung;
        float w0 = n > 0 ? W(text[..n]) : 0;
        float w1 = n < text.Length ? W(text[..(n + 1)]) : w0;
        float edge = x + w0 + (w1 - w0) * (sung - n);
        float soft = size * 0.25f;
        void Lit(float from, float to, float k)
        {
            if (to <= from) return;
            c.Dc.PushAxisAlignedClip(new Vortice.Mathematics.Rect(from, y - lineH, to - from, lineH * 3), Vortice.Direct2D1.AntialiasMode.PerPrimitive);
            c.Text(text, box, lit, font, size, bold, "left", false, alpha * k);
            c.Dc.PopAxisAlignedClip();
        }
        Lit(x - 2, edge - soft, 1);
        Lit(Math.Max(x - 2, edge - soft), edge, 0.7f);
        Lit(edge, edge + soft, 0.35f);
    }

    /// The lines as plain text without motion (terminal style, words without timings, or Slide off).
    ColEl? BuildStill(WidgetEnv e)
    {
        var col = new ColEl();
        var (lines, cur) = Lyrics.Around(o.Before, o.After, o.Offset);
        if (lines.Count == 0) return null;   // nothing playing, looking them up, or none found: just empty
        float maxW = o.Width > 0 ? o.Width - 4 : 360;
        for (int i = 0; i < lines.Count; i++)
        {
            bool now = i == cur;
            var size = now && o.CurrentSize == "large" ? TextSize.Large : TextSize.Normal;
            var c = now ? T[o.CurrentColor] : T[o.OtherColor];
            if (!now && o.Fade && cur >= 0) c = c.WithAlpha(Math.Clamp(1f - 0.3f * (Math.Abs(i - cur) - 1), 0.25f, 1f));
            foreach (var part in Wrap(e, lines[i], maxW, size, now && o.CurrentBold))
                col.Items.Add(new TextEl { Spans = { new Span(part, c) }, Size = size, Bold = now && o.CurrentBold, Tight = true });
            if (i < lines.Count - 1 && !e.Painter.Terminal) col.Items.Add(new GapEl(0.25f));
        }
        return col;
    }

    /// Splits a line into pieces that fit `width` pixels (at spaces).
    static List<string> Wrap(WidgetEnv e, string text, float width, TextSize size, bool bold)
    {
        var p = e.Painter;
        if (p.Terminal || p.Canvas == null) return new List<string> { text };
        float px = p.Px(size);
        float W(string s) => Glyph.Render.FramePainter.MeasureText(p.Canvas!, s, p.Font, px, bold, 0);
        var res = new List<string>();
        var cur = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = cur.Length == 0 ? word : cur + " " + word;
            if (cur.Length > 0 && W(next) > width) { res.Add(cur); cur = word; }
            else cur = next;
        }
        if (cur.Length > 0) res.Add(cur);
        return res.Count > 0 ? res : new List<string> { text };
    }
}
