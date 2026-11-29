using Windows.Media.Control;

namespace Glyph.Data;

/// What's playing (Spotify, browsers, media players…) via Windows' media sessions, plus the
/// play/pause/next/previous controls. Starts listening only when something shows media.
internal static class Media
{
    static GlobalSystemMediaTransportControlsSessionManager? manager;
    static GlobalSystemMediaTransportControlsSession? session;
    static volatile bool started;
    static readonly object Gate = new();

    public static volatile string Title = "", Artist = "", Album = "", App = "";
    public static volatile bool Playing, HasSession;
    static double posSeconds, lenSeconds; static DateTime posAt;
    /// Album art (or null), and a counter that changes when it does.
    public static volatile Bitmap? Art;
    public static volatile int ArtVersion, Version;

    public static void Use()
    {
        if (started) return;
        lock (Gate)
        {
            if (started) return;
            started = true;
            // testing (snapshots): GLYPH_TEST_MEDIA="Title|Artist|seconds" pretends that song is playing from there
            if (Environment.GetEnvironmentVariable("GLYPH_TEST_MEDIA") is { Length: > 0 } test)
            {
                var bits = test.Split('|');
                Title = bits[0]; Artist = bits.Length > 1 ? bits[1] : "";
                posSeconds = bits.Length > 2 && double.TryParse(bits[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var at) ? at : 0;
                lenSeconds = 600; posAt = DateTime.UtcNow; HasSession = Playing = true; Version++;
                return;
            }
            Task.Run(async () =>
            {
                try
                {
                    manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                    manager.CurrentSessionChanged += (_, _) => Attach();
                    Attach();
                }
                catch (Exception e) { Log.Write("media: " + e.Message); }
            });
        }
    }

    static void Attach()
    {
        try
        {
            var s = manager?.GetCurrentSession();
            if (session != null && !ReferenceEquals(s, session))
            {
                session.MediaPropertiesChanged -= OnProps; session.PlaybackInfoChanged -= OnPlayback; session.TimelinePropertiesChanged -= OnTimeline;
            }
            session = s;
            HasSession = s != null;
            if (s == null) { Title = Artist = Album = App = ""; Playing = false; Art = null; ArtVersion++; Version++; return; }
            App = s.SourceAppUserModelId ?? "";
            s.MediaPropertiesChanged += OnProps; s.PlaybackInfoChanged += OnPlayback; s.TimelinePropertiesChanged += OnTimeline;
            OnProps(s, null); OnPlayback(s, null); OnTimeline(s, null);
        }
        catch (Exception e) { Log.Write("media attach: " + e.Message); }
    }

    static async void OnProps(GlobalSystemMediaTransportControlsSession s, object? _)
    {
        try
        {
            var p = await s.TryGetMediaPropertiesAsync();
            var newTitle = p.Title ?? ""; var newArtist = p.Artist ?? "";
            // a change from one song to another: its timeline hasn't been seen yet (the first song's was read on attach)
            if (Title.Length > 0 && (newTitle != Title || newArtist != Artist)) track++;
            Title = newTitle; Artist = newArtist; Album = p.AlbumTitle ?? "";
            Version++;
            Bitmap? art = null;
            if (p.Thumbnail != null)
            {
                using var stream = await p.Thumbnail.OpenReadAsync();
                using var net = System.IO.WindowsRuntimeStreamExtensions.AsStreamForRead(stream);
                using var ms = new MemoryStream();
                await net.CopyToAsync(ms);
                ms.Position = 0;
                using var img = Image.FromStream(ms);
                art = new Bitmap(img);
            }
            Art = art; ArtVersion++; Version++;
        }
        catch (Exception e) { Log.Write("media props: " + e.Message); }
    }

    static void OnPlayback(GlobalSystemMediaTransportControlsSession s, object? _)
    {
        try { Playing = s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; Version++; } catch { }
    }

    static void OnTimeline(GlobalSystemMediaTransportControlsSession s, object? _)
    {
        try
        {
            var t = s.GetTimelineProperties();
            posSeconds = t.Position.TotalSeconds; lenSeconds = (t.EndTime - t.StartTime).TotalSeconds; posAt = DateTime.UtcNow;
            timelineTrack = track;
            Version++;
        }
        catch { }
    }

    public static double Length => lenSeconds;
    /// The song's length once a timeline has arrived for it (after its title did), else 0: right after a change of song
    /// `Length` can still be the last song's.
    public static double TrackLength => timelineTrack == track ? lenSeconds : 0;
    static volatile int track, timelineTrack;
    public static double Position => Playing ? Math.Min(lenSeconds, posSeconds + (DateTime.UtcNow - posAt).TotalSeconds) : posSeconds;
    public static float Progress { get { Use(); return lenSeconds > 0 ? (float)Math.Clamp(Position / lenSeconds, 0, 1) : 0f; } }

    public static string? Value(string name, string spec)
    {
        Use();
        if (!HasSession && name != "media") return "";
        return name switch
        {
            "media" or "media_title" => Fmt.Trunc(Title, spec),
            "media_artist" => Fmt.Trunc(Artist, spec),
            "media_album" => Fmt.Trunc(Album, spec),
            "media_app" => App.Split('!')[0].Replace(".exe", "", StringComparison.OrdinalIgnoreCase),
            "media_state" => Playing ? "playing" : "paused",
            "media_icon" => Playing ? "▶" : "❚❚",
            "media_position" => Fmt.Clock(TimeSpan.FromSeconds(Position)),
            "media_length" => lenSeconds > 0 ? Fmt.Clock(TimeSpan.FromSeconds(lenSeconds)) : "",
            _ => null,
        };
    }

    public static void Control(string what)
    {
        Use();
        var s = session;
        if (s == null) return;
        _ = what switch
        {
            "next" => s.TrySkipNextAsync().AsTask(),
            "prev" or "previous" => s.TrySkipPreviousAsync().AsTask(),
            "play" => s.TryPlayAsync().AsTask(),
            "pause" => s.TryPauseAsync().AsTask(),
            _ => s.TryTogglePlayPauseAsync().AsTask(),
        };
    }
}
