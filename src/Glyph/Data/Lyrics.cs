using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Glyph.Data;

/// Time-synced lyrics for the song playing, from lrclib.net (free, no account). Only the song's title, artist,
/// album and length are sent. Found lyrics are kept in logs\lyrics so a song is only looked up once.
internal static class Lyrics
{
    /// A line and when it starts. `Words`: when each word starts (its first character's index in Text), for lyrics
    /// timed word by word ("enhanced" LRC: <mm:ss.xx> before words); null = only the line is timed.
    internal readonly record struct Line(double At, string Text, (int Char, double At)[]? Words = null);

    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    static string key = "";
    static long retryAt;   // after a failed look-up: when to try that song again (0 = not waiting)
    static volatile List<Line> lines = new();
    static volatile bool synced;
    public static volatile int Version;
    public static volatile string Status = "";   // "" = found, else why there are none ("looking…", "no lyrics")

    static Lyrics() { http.DefaultRequestHeaders.UserAgent.ParseAdd("Glyph/1.0"); }

    static string Folder => Path.Combine(Paths.Logs, "lyrics");

    /// Makes sure the lyrics for the song now playing are loaded (or being looked up).
    public static void Use()
    {
        Media.Use();
        if (!Media.HasSession) { if (key.Length > 0) { key = ""; lines = new(); Status = ""; Version++; } return; }
        string title = Media.Title, artist = Media.Artist, album = Media.Album;
        double len = Media.TrackLength;
        if (title.Length == 0) return;
        var k = $"{artist}\n{title}";
        if (k == key && (Interlocked.Read(ref retryAt) == 0 || Environment.TickCount64 < Interlocked.Read(ref retryAt))) return;
        Interlocked.Exchange(ref retryAt, 0);
        key = k; lines = new(); synced = false; Status = "looking…"; Version++;
        _ = Task.Run(() => Fetch(k, title, artist, album, len));
    }

    static string CacheFile(string k)
    {
        var hash = System.Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(k)))[..16];
        return Path.Combine(Folder, hash + ".lrc");
    }

    static async Task Fetch(string k, string title, string artist, string album, double len)
    {
        try
        {
            var cache = CacheFile(k);
            string text = "";
            if (File.Exists(cache)) text = await File.ReadAllTextAsync(cache);
            else
            {
                // wait for this song's length (the timeline usually comes a moment after the title); without it the
                // look-up goes without a length rather than with the last song's
                for (int i = 0; i < 10 && Media.TrackLength <= 0 && key == k; i++) await Task.Delay(300);
                len = Media.TrackLength > 0 ? Media.TrackLength : len;
                string Q(string s) => Uri.EscapeDataString(s);
                var url = $"https://lrclib.net/api/get?track_name={Q(title)}&artist_name={Q(artist)}" + (album.Length > 0 ? $"&album_name={Q(album)}" : "") + (len > 0 ? $"&duration={Math.Round(len)}" : "");
                // only a 404 means "not there"; any other error (busy, rate-limited, down) is tried again later, not cached
                using (var r = await http.GetAsync(url))
                {
                    if (r.IsSuccessStatusCode) text = Pick(JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement);
                    else if (r.StatusCode != System.Net.HttpStatusCode.NotFound) throw new HttpRequestException($"lrclib said {(int)r.StatusCode}");
                }
                if (text.Length == 0)
                {
                    using var r2 = await http.GetAsync($"https://lrclib.net/api/search?track_name={Q(title)}&artist_name={Q(artist)}");
                    if (!r2.IsSuccessStatusCode) throw new HttpRequestException($"lrclib search said {(int)r2.StatusCode}");
                    {
                        var arr = JsonDocument.Parse(await r2.Content.ReadAsStringAsync()).RootElement;
                        if (arr.ValueKind == JsonValueKind.Array)
                            foreach (var e in arr.EnumerateArray().OrderBy(e => len > 0 && e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? Math.Abs(d.GetDouble() - len) : 0))
                            { text = Pick(e); if (text.Length > 0) break; }
                    }
                }
                Directory.CreateDirectory(Folder);
                await File.WriteAllTextAsync(cache, text);   // an empty file = looked, none found
            }
            if (key != k) return;
            var (parsed, isSynced) = Parse(text);
            lines = parsed; synced = isSynced; Status = parsed.Count == 0 ? "no lyrics found" : ""; Version++;
        }
        catch (Exception e)
        {
            Log.Write("lyrics: " + e.Message);
            if (key == k) { Status = "lyrics unavailable"; Version++; Interlocked.Exchange(ref retryAt, Environment.TickCount64 + 60_000); }   // try again in a minute (not 4 times a second)
        }
    }

    static string Pick(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return "";
        if (e.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } sl) return sl;
        if (e.TryGetProperty("plainLyrics", out var p) && p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } pl) return pl;
        return "";
    }

    static readonly Regex Stamp = new(@"\[(\d+):(\d+(?:\.\d+)?)\]");
    static readonly Regex WordStamp = new(@"<(\d+):(\d+(?:\.\d+)?)>");
    static readonly Regex Spaces = new(@"\s+");

    static double Seconds(Match m) => int.Parse(m.Groups[1].Value) * 60 + double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);

    /// The words of a line with single spaces, and the word timings when it has <mm:ss.xx> stamps.
    static (string text, (int, double)[]? words) Words(string raw)
    {
        if (!WordStamp.IsMatch(raw)) return (Spaces.Replace(raw, " ").Trim(), null);
        var sb = new System.Text.StringBuilder();
        var times = new List<(int, double)>();
        int at = 0;
        double? pending = null;
        foreach (Match m in WordStamp.Matches(raw))
        {
            Add(raw[at..m.Index]);
            pending = Seconds(m);
            at = m.Index + m.Length;
        }
        Add(raw[at..]);
        void Add(string piece)
        {
            piece = Spaces.Replace(piece, " ");
            if (sb.Length == 0) piece = piece.TrimStart();
            if (sb.Length > 0 && sb[^1] == ' ' && piece.StartsWith(' ')) piece = piece.TrimStart();
            if (pending is double t && piece.Trim().Length > 0)
            {
                int first = sb.Length + (piece.Length - piece.TrimStart().Length);
                times.Add((first, t)); pending = null;
            }
            sb.Append(piece);
        }
        var text = sb.ToString().TrimEnd();
        return (text, times.Count > 0 ? times.Where(x => x.Item1 < text.Length).ToArray() : null);
    }

    static (List<Line>, bool) Parse(string text)
    {
        var list = new List<Line>();
        bool any = false;
        foreach (var raw in text.Split('\n'))
        {
            var ms = Stamp.Matches(raw);
            var (words, times) = Words(Stamp.Replace(raw, ""));
            if (ms.Count == 0) { if (raw.Trim().Length > 0 && !raw.TrimStart().StartsWith('[')) list.Add(new Line(-1, words)); continue; }
            any = true;
            foreach (Match m in ms) list.Add(new Line(Seconds(m), words, times));
        }
        if (any) list = list.Where(l => l.At >= 0).OrderBy(l => l.At).ToList();
        return (list, any);
    }

    /// Every line of the song playing (sorted by time when synced).
    public static IReadOnlyList<Line> All => lines;
    /// The lines are timed (else they're the plain words).
    public static bool Synced => synced;

    /// Index of the line being sung at `pos` seconds, or -1 before the first.
    public static int IndexAt(IReadOnlyList<Line> all, double pos)
    {
        int lo = 0, hi = all.Count - 1, cur = -1;
        while (lo <= hi) { int mid = (lo + hi) / 2; if (all[mid].At <= pos) { cur = mid; lo = mid + 1; } else hi = mid - 1; }
        return cur;
    }

    /// How many characters of line `i` have been sung at `pos` (a fraction part way through one). Word-timed lines
    /// follow their stamps; others are spread over the line at about singing speed (never past the next line).
    public static float SungChars(IReadOnlyList<Line> all, int i, double pos)
    {
        if (i < 0 || i >= all.Count) return 0;
        var l = all[i];
        int n = l.Text.Length;
        if (n == 0 || pos <= l.At) return 0;
        double next = i + 1 < all.Count ? all[i + 1].At : l.At + Math.Max(3, n * 0.09);
        double gap = Math.Max(0.2, next - l.At);
        if (l.Words is { Length: > 0 } w)
        {
            if (pos < w[0].At) return w[0].Char * (float)Math.Clamp((pos - l.At) / Math.Max(0.05, w[0].At - l.At), 0, 1);
            for (int k = 0; k < w.Length; k++)
            {
                int c1 = k + 1 < w.Length ? w[k + 1].Char : n;
                double t1 = k + 1 < w.Length ? w[k + 1].At : Math.Min(next, w[k].At + Math.Max(0.25, (c1 - w[k].Char) * 0.09));
                if (pos < t1 || k == w.Length - 1)
                    return (float)(w[k].Char + (c1 - w[k].Char) * Math.Clamp((pos - w[k].At) / Math.Max(0.05, t1 - w[k].At), 0, 1));
            }
            return n;
        }
        // about 12 letters a second, but finished a little before the next line
        double dur = Math.Clamp(n * 0.085, 0.6, Math.Max(0.2, gap * 0.92));
        return (float)(n * Math.Clamp((pos - l.At) / dur, 0, 1));
    }

    /// The lines around the one being sung now: `before` lines before it, it, `after` lines after.
    /// Index of the current line in the result (or -1 when it hasn't started / isn't synced).
    public static (List<string> lines, int current) Around(int before, int after, double offset)
    {
        var all = lines;
        if (all.Count == 0) return (new(), -1);
        if (!synced) return (all.Take(before + after + 1).Select(l => l.Text).ToList(), -1);
        double pos = Media.Position + offset;
        int cur = -1;
        for (int i = 0; i < all.Count; i++) { if (all[i].At <= pos) cur = i; else break; }
        int from = Math.Max(0, cur - before), to = Math.Min(all.Count - 1, Math.Max(cur, 0) + after);
        var shown = new List<string>();
        for (int i = from; i <= to; i++) shown.Add(all[i].Text);
        return (shown, cur < 0 ? -1 : cur - from);
    }

    /// Seconds until the next line starts (so the widget redraws right then), or -1.
    public static double NextIn(double offset)
    {
        if (!synced || !Media.Playing) return -1;
        double pos = Media.Position + offset;
        foreach (var l in lines) if (l.At > pos) return l.At - pos;
        return -1;
    }
}
