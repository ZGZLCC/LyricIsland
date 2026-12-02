using System.Net.Http;
using System.Text.Json;

namespace LyricIsland;

/// <summary>
/// QQ 音乐歌词源。免登录：搜索用 client_search_cp，歌词用 fcg_query_lyric_new，
/// 只要带 Referer: https://y.qq.com/ 就能用。中文曲库覆盖比 LRCLIB 好得多。
/// </summary>
public static class QQMusic
{
    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.Referrer = new Uri("https://y.qq.com/");
        return http;
    }

    sealed record Hit(string Mid, string Name, string Artist, string Album, int Seconds);

    public static async Task<LyricTrack?> FetchAsync(TrackInfo track, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(track.Title)) return null;

        var query = $"{track.Title} {track.Artist}".Trim();
        var hits = await SearchAsync(query, ct);
        if (hits.Count == 0) return null;

        // 按 歌名+艺人+时长 排序，试前三个候选；每个都用"长度是否合理"校验，不合格就换下一个
        var candidates = hits
            .Where(h => LyricMatch.Acceptable(track, h.Name, h.Artist))
            .OrderByDescending(h => LyricMatch.Score(track, h.Name, h.Artist, h.Seconds * 1000, h.Album))
            .Take(3);

        foreach (var hit in candidates)
        {
            var lrc = await GetLyricAsync(hit.Mid, ct);
            var lyric = LrcParser.Parse(lrc, "QQMusic");
            if (lyric is null) continue;

            if (!LyricMatch.Plausible(lyric.Lines, track.Duration))
            {
                IslandWindow.Log($"qq rejected: implausible ({hit.Name})");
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
            var url = "https://c.y.qq.com/soso/fcgi-bin/client_search_cp"
                      + $"?p=1&n=10&w={Uri.EscapeDataString(query)}&format=json&cr=1&new_json=1";

            var body = await Http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(Trim(body));

            if (!doc.RootElement.TryGetProperty("data", out var data)) return hits;
            if (!data.TryGetProperty("song", out var song)) return hits;
            if (!song.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array) return hits;

            foreach (var item in list.EnumerateArray())
            {
                var mid = item.TryGetProperty("mid", out var m) ? m.GetString() ?? "" : "";
                if (mid.Length == 0) continue;

                var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";

                var artist = "";
                if (item.TryGetProperty("singer", out var singers) && singers.ValueKind == JsonValueKind.Array)
                    artist = string.Join(" ", singers.EnumerateArray()
                        .Select(s => s.TryGetProperty("name", out var sn) ? sn.GetString() ?? "" : ""));

                var album = item.TryGetProperty("album", out var alb) && alb.ValueKind == JsonValueKind.Object
                            && alb.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";

                var seconds = item.TryGetProperty("interval", out var i) && i.ValueKind == JsonValueKind.Number
                    ? i.GetInt32()
                    : 0;

                hits.Add(new Hit(mid, name, artist, album, seconds));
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

            if (hit.Seconds > 0)
            {
                var diff = Math.Abs(hit.Seconds - track.Duration.TotalSeconds);
                score -= Math.Min(diff, 120) * 0.4;
            }

            if (score > bestScore) { bestScore = score; best = hit; }
        }

        return best;
    }

    static async Task<string?> GetLyricAsync(string mid, CancellationToken ct)
    {
        try
        {
            var url = "https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg"
                      + $"?songmid={Uri.EscapeDataString(mid)}&format=json&nobase64=1&g_tk=5381";

            var body = await Http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(Trim(body));

            if (doc.RootElement.TryGetProperty("lyric", out var lyric) && lyric.ValueKind == JsonValueKind.String)
            {
                var text = lyric.GetString();
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // ignore
        }
        return null;
    }

    /// <summary>QQ 的响应有时带 JSONP 外壳，截取第一个 '{' 到最后一个 '}'。</summary>
    static string Trim(string body)
    {
        var start = body.IndexOf('{');
        var end = body.LastIndexOf('}');
        return start >= 0 && end > start ? body[start..(end + 1)] : "{}";
    }
}
