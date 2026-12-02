using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LyricIsland;

/// <summary>一个"可高亮单元"：TTML 里是音节/字，LRC 里是合成出来的字或词。</summary>
public sealed record Syllable(string Text, long Ms, long EndMs);

public sealed class LyricLine
{
    public long Ms { get; set; }
    public long EndMs { get; set; }
    public string Text { get; set; } = "";

    /// <summary>逐字时间轴；为 null 表示只有行级时间（LRC）。</summary>
    public IReadOnlyList<Syllable>? Syllables { get; set; }
}

/// <summary>一份排好序的歌词。</summary>
public sealed class LyricTrack
{
    public IReadOnlyList<LyricLine> Lines { get; }
    public string Source { get; }

    /// <summary>实际匹配到的曲目（"歌名 / 艺人"），用来排查配错歌。</summary>
    public string MatchedAs { get; set; } = "";

    public LyricTrack(IReadOnlyList<LyricLine> lines, string source)
    {
        Lines = lines;
        Source = source;
    }

    /// <summary>当前行下标；还没到第一行时返回 -1。</summary>
    public int IndexAt(long ms)
    {
        var lo = 0;
        var hi = Lines.Count - 1;
        var found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (Lines[mid].Ms <= ms) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }
}

public static partial class LrcParser
{
    [GeneratedRegex(@"^\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled)]
    private static partial Regex TimeTag();

    [GeneratedRegex(@"\[offset:\s*([+-]?\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex OffsetTag();

    public static LyricTrack? Parse(string? lrc, string source = "LRCLIB")
    {
        if (string.IsNullOrWhiteSpace(lrc)) return null;

        var offset = 0L;
        var m0 = OffsetTag().Match(lrc);
        // LRC 约定：[offset:+n] 让歌词整体更晚出现，[offset:-n] 更早
        if (m0.Success && long.TryParse(m0.Groups[1].Value, out var off)) offset = off;

        var entries = new List<(long Ms, string Text)>();
        foreach (var raw in lrc.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            // 一行可以带多个时间戳：[00:12.00][00:45.00]歌词
            var cursor = 0;
            var stamps = new List<long>();
            while (true)
            {
                var m = TimeTag().Match(line[cursor..]);
                if (!m.Success) break;

                var min = int.Parse(m.Groups[1].Value);
                var sec = int.Parse(m.Groups[2].Value);
                var ms = 0;
                if (m.Groups[3].Success)
                {
                    var frac = m.Groups[3].Value;
                    ms = frac.Length switch
                    {
                        1 => int.Parse(frac) * 100,
                        2 => int.Parse(frac) * 10,
                        _ => int.Parse(frac[..3]),
                    };
                }

                stamps.Add(min * 60_000L + sec * 1000L + ms + offset);
                cursor += m.Length;
            }

            if (stamps.Count == 0) continue;   // [ar:] [ti:] 之类

            var text = line[cursor..].Trim();
            foreach (var s in stamps) entries.Add((s, text));
        }

        if (entries.Count == 0) return null;

        entries.Sort((a, b) => a.Ms.CompareTo(b.Ms));

        // 只有起始时间：用下一行起点当本行终点，最后一行给 5s 余量
        var lines = new List<LyricLine>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var end = i + 1 < entries.Count ? entries[i + 1].Ms : entries[i].Ms + 5000;
            lines.Add(new LyricLine
            {
                Ms = entries[i].Ms,
                EndMs = Math.Max(end, entries[i].Ms + 200),
                Text = entries[i].Text,
            });
        }

        return new LyricTrack(lines, source);
    }
}

/// <summary>LRCLIB：免注册、免 token，按曲目信息取同步歌词。</summary>
public static class Lrclib
{
    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LyricIsland/0.1 (personal use)");
        return http;
    }

    public static async Task<LyricTrack?> FetchAsync(TrackInfo track, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(track.Title)) return null;

        // 只打 3 个请求：精确 get -> 歌名+主艺人搜索 -> 只搜歌名。
        // 之前是 3 种标题 x 4 种艺人逐个试，最坏 12 个请求，这才是"取词慢"的主因。
        var title = Candidates(track.Title).ToArray();
        var artist = ArtistCandidates(track.Artist).ToArray();
        var seconds = (int)Math.Round(track.Duration.TotalSeconds);

        var cleanTitle = title.Length > 0 ? title[^1] : track.Title;
        var mainArtist = artist.Length > 0 ? artist[0] : track.Artist;

        var exact = await TryGetAsync(cleanTitle, mainArtist, track.Album, seconds, ct);
        if (exact is not null) return exact;

        var byName = await TrySearchAsync($"{cleanTitle} {mainArtist}".Trim(), track, ct);
        if (byName is not null) return byName;

        return await TrySearchAsync(cleanTitle, track, ct);
    }
    /// <summary>艺人串的几种拆法："A, B & C" → "A, B & C" / "A" / "B" / "C"。</summary>
    static IEnumerable<string> ArtistCandidates(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) yield break;

        yield return artist.Trim();

        var parts = Regex.Split(artist, @"\s*(?:,|&|/|feat\.?|ft\.?|with)\s*", RegexOptions.IgnoreCase)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToList();

        foreach (var part in parts) yield return part;
    }

    internal static IEnumerable<string> CandidatesForTest(string title) => Candidates(title);

    static IEnumerable<string> Candidates(string title)
    {
        yield return title;

        var stripped = Regex.Replace(title, @"[\(\[（【][^\)\]）】]*[\)\]）】]", " ").Trim();
        if (stripped.Length > 0 && stripped != title) yield return stripped;

        var cut = title.Split(" - ")[0].Trim();
        if (cut.Length > 0 && cut != title) yield return cut;

        var cutStripped = Regex.Replace(cut, @"[\(\[（【][^\)\]）】]*[\)\]）】]", " ").Trim();
        if (cutStripped.Length > 0 && cutStripped != cut) yield return cutStripped;
    }

    static async Task<LyricTrack?> TryGetAsync(string title, string artist, string album, int seconds, CancellationToken ct)
    {
        try
        {
            var url = "https://lrclib.net/api/get"
                      + $"?track_name={Uri.EscapeDataString(title)}"
                      + $"&artist_name={Uri.EscapeDataString(artist)}"
                      + $"&album_name={Uri.EscapeDataString(album)}"
                      + $"&duration={seconds}";

            using var resp = await Http.GetAsync(url, ct);
            if (resp.StatusCode != HttpStatusCode.OK) return null;

            var lyric = await FromResponseAsync(resp, ct);
            if (lyric is null || lyric.Source == "instrumental") return lyric;
            if (!LyricMatch.Plausible(lyric.Lines, TimeSpan.FromSeconds(seconds)))
            {
                IslandWindow.Log($"lrclib get rejected: implausible for {seconds}s");
                return null;
            }
            return lyric;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    static async Task<LyricTrack?> TrySearchAsync(string query, TrackInfo track, CancellationToken ct)
    {
        try
        {
            var url = "https://lrclib.net/api/search?q=" + Uri.EscapeDataString(query);

            using var resp = await Http.GetAsync(url, ct);
            if (resp.StatusCode != HttpStatusCode.OK) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            var candidates = new List<(double Score, JsonElement Item)>();

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("duration", out var d) || d.ValueKind != JsonValueKind.Number) continue;
                if (!item.TryGetProperty("syncedLyrics", out var synced) || synced.ValueKind != JsonValueKind.String) continue;

                var name = item.TryGetProperty("trackName", out var n) ? n.GetString() ?? "" : "";
                var artist = item.TryGetProperty("artistName", out var a) ? a.GetString() ?? "" : "";
                var album = item.TryGetProperty("albumName", out var al) ? al.GetString() ?? "" : "";

                if (!LyricMatch.Acceptable(track, name, artist)) continue;

                candidates.Add((LyricMatch.Score(track, name, artist, (int)(d.GetDouble() * 1000), album), item));
            }

            // 不是只取第一名：按分数试前三个，谁的长度合理用谁
            foreach (var candidate in candidates.OrderByDescending(c => c.Score).Take(3))
            {
                var lyric = FromJson(candidate.Item);
                if (lyric is null) continue;
                if (!LyricMatch.Plausible(lyric.Lines, track.Duration))
                {
                    IslandWindow.Log($"lrclib candidate rejected: implausible length");
                    continue;
                }
                return lyric;
            }

            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    static async Task<LyricTrack?> FromResponseAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return FromJson(doc.RootElement);
    }

    static LyricTrack? FromJson(JsonElement e)
    {
        if (e.TryGetProperty("instrumental", out var inst) && inst.ValueKind == JsonValueKind.True)
            return new LyricTrack(Array.Empty<LyricLine>(), "instrumental");

        var synced = e.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String
            ? s.GetString()
            : null;

        var track = LrcParser.Parse(synced);
        if (track is not null)
        {
            var name = e.TryGetProperty("trackName", out var n) ? n.GetString() ?? "" : "";
            var artist = e.TryGetProperty("artistName", out var a) ? a.GetString() ?? "" : "";
            track.MatchedAs = $"{name} / {artist}";
        }

        return track;
    }
}
