using System.Net.Http;
using System.Text.Json;

namespace LyricIsland;

/// <summary>
/// 网易云音乐歌词源。免登录：搜索用 /api/search/get，歌词用 /api/song/lyric，
/// 带 Referer 即可。华语曲库覆盖好，作为 QQ 音乐之外的第二个兜底。
/// </summary>
public static class NetEase
{
    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.Referrer = new Uri("https://music.163.com/");
        return http;
    }

    sealed record Hit(long Id, string Name, string Artist, string Album, int DurationMs);

    public static async Task<LyricTrack?> FetchAsync(TrackInfo track, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(track.Title)) return null;

        var query = $"{track.Title} {track.Artist}".Trim();
        var hits = await SearchAsync(query, ct);
        if (hits.Count == 0) return null;

        var candidates = hits
            .Where(h => LyricMatch.Acceptable(track, h.Name, h.Artist))
            .OrderByDescending(h => LyricMatch.Score(track, h.Name, h.Artist, h.DurationMs, h.Album))
            .Take(3);

        foreach (var hit in candidates)
        {
            var lrc = await GetLyricAsync(hit.Id, ct);
            var lyric = LrcParser.Parse(lrc, "NetEase");
            if (lyric is null) continue;

            if (!LyricMatch.Plausible(lyric.Lines, track.Duration))
            {
                IslandWindow.Log($"netease rejected: implausible ({hit.Name})");
                continue;
            }

            lyric.MatchedAs = $"{hit.Name} / {hit.Artist}";
            return lyric;
        }

        return null;
    }

    static async Task<List<Hit>> SearchAsync(string query, CancellationToken ct)
    {
        var hits = new List<Hit>();
        try
        {
            var url = "https://music.163.com/api/search/get"
                      + $"?s={Uri.EscapeDataString(query)}&type=1&limit=10";

            var body = await Http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(body);

            if (!doc.RootElement.TryGetProperty("result", out var result)) return hits;
            if (!result.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array) return hits;

            foreach (var item in songs.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number) continue;

                var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";

                var artist = "";
                if (item.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array)
                    artist = string.Join(" ", artists.EnumerateArray()
                        .Select(a => a.TryGetProperty("name", out var an) ? an.GetString() ?? "" : ""));

                var album = item.TryGetProperty("album", out var alb) && alb.ValueKind == JsonValueKind.Object
                            && alb.TryGetProperty("name", out var an2) ? an2.GetString() ?? "" : "";

                var duration = item.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number
                    ? d.GetInt32()
                    : 0;

                hits.Add(new Hit(id.GetInt64(), name, artist, album, duration));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // 接口变了就当没有
        }
        return hits;
    }

    static Hit? PickBest(List<Hit> hits, TrackInfo track)
    {
        Hit? best = null;
        var bestScore = double.MinValue;

        foreach (var hit in hits)
        {
            var score = AppleMusic.NameSimilarity(track.Title, hit.Name) * 100;
            score += AppleMusic.NameSimilarity(track.Artist, hit.Artist) * 20;

            if (hit.DurationMs > 0)
            {
                var diff = Math.Abs(hit.DurationMs - (double)track.Duration.TotalMilliseconds);
                score -= Math.Min(diff / 1000.0, 120) * 0.4;
            }

            if (score > bestScore) { bestScore = score; best = hit; }
        }

        return best;
    }

    static async Task<string?> GetLyricAsync(long id, CancellationToken ct)
    {
        try
        {
            var url = $"https://music.163.com/api/song/lyric?id={id}&lv=1&tv=-1";
            var body = await Http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(body);

            if (doc.RootElement.TryGetProperty("lrc", out var lrc)
                && lrc.TryGetProperty("lyric", out var text)
                && text.ValueKind == JsonValueKind.String)
            {
                var value = text.GetString();
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // ignore
        }
        return null;
    }
}
