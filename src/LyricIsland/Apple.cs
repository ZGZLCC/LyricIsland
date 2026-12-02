using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace LyricIsland;

/// <summary>
/// Apple Music 官方歌词。移植自 Lyricify-Lyrics-Helper（Apache-2.0）的做法：
///   - Access Token：抓 music.apple.com 首页的 index*.js，从中取 JWT，按 kid=WebPlayKid / iss=AMPWebPlay 打分
///   - Media User Token：用户自己从浏览器 cookie 复制，用来换 storefront / language
///   - 歌词接口：/v1/catalog/{sf}/songs/{id}?include[songs]=syllable-lyrics&extend=ttmlLocalizations
///     这是逐字（syllable）歌词，返回 TTML
/// </summary>
public sealed partial class AppleMusic
{
    const string Home = "https://music.apple.com/us/browse";
    const string ApiRoot = "https://amp-api.music.apple.com";

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    static string? _accessToken;
    static DateTime _accessTokenExpiry = DateTime.MinValue;

    // dev token 有效期约 52 天，落盘缓存，避免每次启动都去抓 3MB 的 index*.js
    static string TokenFile => Path.Combine(LyricCache.Dir, "apple-token.json");

    static void LoadCachedToken()
    {
        try
        {
            if (!File.Exists(TokenFile)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(TokenFile));
            var token = doc.RootElement.GetProperty("token").GetString();
            var exp = doc.RootElement.GetProperty("exp").GetInt64();
            if (string.IsNullOrWhiteSpace(token)) return;

            var expiry = DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime;
            if (expiry < DateTime.UtcNow.AddHours(1)) return;

            _accessToken = token;
            _accessTokenExpiry = expiry;
        }
        catch
        {
            // 缓存坏了就重新抓
        }
    }

    static void SaveCachedToken(string token, DateTime expiry)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TokenFile)!);
            File.WriteAllText(TokenFile, JsonSerializer.Serialize(new
            {
                token,
                exp = new DateTimeOffset(expiry).ToUnixTimeSeconds(),
            }));
        }
        catch
        {
            // 存不下就下次再抓
        }
    }

    readonly Settings _settings;
    string _storefront;
    string _language = "en-US";
    bool _storefrontResolved;

    public AppleMusic(Settings settings)
    {
        _settings = settings;
        _storefront = string.IsNullOrWhiteSpace(settings.Storefront) ? "us" : settings.Storefront;
    }

    public bool HasUserToken => !string.IsNullOrWhiteSpace(_settings.MediaUserToken);

    public string Storefront => _storefront;

    // ---------------- Access Token ----------------

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+")]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"assets/index(?!-legacy)[^""'<>\s]*?\.js", RegexOptions.IgnoreCase)]
    private static partial Regex IndexJsRegex();

    static async Task<string?> GetAccessTokenAsync(CancellationToken ct)
    {
        if (_accessToken is null) LoadCachedToken();
        if (_accessToken is not null && DateTime.UtcNow < _accessTokenExpiry) return _accessToken;

        var html = await Http.GetStringAsync(Home, ct);
        foreach (Match m in IndexJsRegex().Matches(html))
        {
            var url = m.Value.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? m.Value
                : "https://music.apple.com" + (m.Value.StartsWith('/') ? "" : "/") + m.Value;

            string js;
            try { js = await Http.GetStringAsync(url, ct); }
            catch { continue; }

            var best = JwtRegex().Matches(js)
                .Select(x => x.Value)
                .Distinct(StringComparer.Ordinal)
                .Select(t => (Token: t, Score: ScoreJwt(t)))
                .Where(x => x.Score >= 0)
                .OrderByDescending(x => x.Score)
                .FirstOrDefault();

            if (!string.IsNullOrEmpty(best.Token))
            {
                _accessToken = best.Token;
                _accessTokenExpiry = ReadExpiry(best.Token);
                SaveCachedToken(_accessToken, _accessTokenExpiry);
                return _accessToken;
            }
        }

        return null;
    }

    /// <summary>kid=WebPlayKid / iss=AMPWebPlay 的是 Web 播放器用的 token，其他 JWT 不要。</summary>
    static int ScoreJwt(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 3) return -1;

            using var header = JsonDocument.Parse(Base64Url(parts[0]));
            using var payload = JsonDocument.Parse(Base64Url(parts[1]));

            if (payload.RootElement.TryGetProperty("exp", out var exp)
                && DateTimeOffset.UtcNow >= DateTimeOffset.FromUnixTimeSeconds(exp.GetInt64()))
                return -1;

            var score = 0;
            if (header.RootElement.TryGetProperty("kid", out var kid) && kid.GetString() == "WebPlayKid") score += 100;
            if (payload.RootElement.TryGetProperty("iss", out var iss) && iss.GetString() == "AMPWebPlay") score += 100;
            if (payload.RootElement.TryGetProperty("root_https_origin", out _)) score += 10;
            return score;
        }
        catch
        {
            return -1;
        }
    }

    static DateTime ReadExpiry(string token)
    {
        try
        {
            using var payload = JsonDocument.Parse(Base64Url(token.Split('.')[1]));
            if (payload.RootElement.TryGetProperty("exp", out var exp))
                return DateTimeOffset.FromUnixTimeSeconds(exp.GetInt64()).UtcDateTime.AddMinutes(-5);
        }
        catch
        {
            // ignore
        }
        return DateTime.UtcNow.AddMinutes(10);
    }

    static byte[] Base64Url(string value)
    {
        value = value.Replace('-', '+').Replace('_', '/');
        value = value.PadRight(value.Length + (4 - value.Length % 4) % 4, '=');
        return Convert.FromBase64String(value);
    }

    // ---------------- 请求 ----------------

    async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct, bool retryOnAuth = true)
    {
        var token = await GetAccessTokenAsync(ct);
        if (token is null) return null;

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        req.Headers.TryAddWithoutValidation("Origin", "https://music.apple.com");
        req.Headers.TryAddWithoutValidation("Referer", "https://music.apple.com/");
        req.Headers.TryAddWithoutValidation("Accept-Language", _language + ",en;q=0.9");
        if (HasUserToken)
            req.Headers.TryAddWithoutValidation("media-user-token", _settings.MediaUserToken);

        using var resp = await Http.SendAsync(req, ct);

        if (!resp.IsSuccessStatusCode && retryOnAuth && (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden))
        {
            _accessToken = null;   // token 过期/被拒，强制刷新一次
            return await GetJsonAsync(url, ct, retryOnAuth: false);
        }

        if (!resp.IsSuccessStatusCode) return null;

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        return JsonDocument.Parse(bytes);
    }

    /// <summary>用 media-user-token 换 storefront / 语言；失败就退回 us / en-US。</summary>
    public async Task ResolveStorefrontAsync(CancellationToken ct)
    {
        if (_storefrontResolved || !HasUserToken) return;
        try
        {
            using var doc = await GetJsonAsync(ApiRoot + "/v1/me/storefront", ct);
            var data = doc?.RootElement.GetProperty("data");
            if (data is { ValueKind: JsonValueKind.Array } arr && arr.GetArrayLength() > 0)
            {
                var first = arr[0];
                if (first.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } sf)
                    _storefront = sf;
                if (first.TryGetProperty("attributes", out var attr) && attr.TryGetProperty("defaultLanguageTag", out var lang)
                    && lang.GetString() is { Length: > 0 } l)
                    _language = l;
            }
        }
        catch
        {
            // 保持默认
        }
        _storefrontResolved = true;
    }

    // ---------------- 搜索 + 取词 ----------------

    public sealed record Hit(string Id, string Name, string Artist, string Album, int DurationMs, int Score);

    public async Task<List<Hit>> SearchAsync(string term, CancellationToken ct, int limit = 10)
    {
        await ResolveStorefrontAsync(ct);
        var url = $"{ApiRoot}/v1/catalog/{_storefront}/search?term={WebUtility.UrlEncode(term)}"
                  + $"&types=songs&limit={limit}&l={WebUtility.UrlEncode(_language)}";

        using var doc = await GetJsonAsync(url, ct);
        var hits = new List<Hit>();
        if (doc is null) return hits;

        if (!doc.RootElement.TryGetProperty("results", out var results)
            || !results.TryGetProperty("songs", out var songs)
            || !songs.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
            return hits;

        foreach (var s in data.EnumerateArray())
        {
            var a = s.GetProperty("attributes");
            hits.Add(new Hit(
                s.GetProperty("id").GetString() ?? "",
                a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                a.TryGetProperty("artistName", out var ar) ? ar.GetString() ?? "" : "",
                a.TryGetProperty("albumName", out var al) ? al.GetString() ?? "" : "",
                a.TryGetProperty("durationInMillis", out var d) ? d.GetInt32() : 0,
                0));
        }
        return hits;
    }

    /// <summary>按标题/艺人/时长挑最像的一条。权重照搬 Lyricify：名字和时长最要紧。</summary>
    public static (Hit? Hit, double Score) PickBest(IEnumerable<Hit> hits, TrackInfo track)
    {
        Hit? best = null;
        var bestScore = double.MinValue;

        foreach (var hit in hits)
        {
            var score = 0d;
            score += NameSimilarity(track.Title, hit.Name) * 100;          // 0..100
            score += NameSimilarity(track.Artist, hit.Artist) * 60;
            if (track.Album.Length > 0) score += NameSimilarity(track.Album, hit.Album) * 20;

            var diff = Math.Abs(hit.DurationMs - (int)track.Duration.TotalMilliseconds);
            score += diff switch
            {
                < 300 => 100,
                < 700 => 80,
                < 1500 => 50,
                < 3500 => 20,
                _ => -200,          // 差太多直接排除
            };

            if (score > bestScore) { bestScore = score; best = hit; }
        }

        return (bestScore > 0 ? best : null, bestScore);
    }

    /// <summary>粗粒度相似度：小写、去括号内容、去标点，再看词元重合。</summary>
    public static double NameSimilarity(string a, string b)
    {
        static string Norm(string s)
        {
            s = s.ToLowerInvariant();
            s = Regex.Replace(s, @"[\(\[（【][^\)\]）】]*[\)\]）】]", " ");
            s = Regex.Replace(s, @"[\p{P}\p{S}]", " ");
            return Regex.Replace(s, @"\s+", " ").Trim();
        }

        var x = Norm(a);
        var y = Norm(b);
        if (x.Length == 0 || y.Length == 0) return x.Length == y.Length ? 1 : 0;
        if (x == y) return 1;

        var xs = x.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var ys = y.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var inter = xs.Intersect(ys).Count();
        var union = xs.Union(ys).Count();
        return union == 0 ? 0 : (double)inter / union;
    }

    /// <summary>取逐字歌词（TTML）。没有 media-user-token 时 Apple 会返回 404/空。</summary>
    public async Task<string?> GetTtmlAsync(string songId, CancellationToken ct)
    {
        await ResolveStorefrontAsync(ct);
        var url = $"{ApiRoot}/v1/catalog/{_storefront}/songs/{songId}"
                  + "?include[songs]=syllable-lyrics&l=zh-hans-cn&extend=ttmlLocalizations";

        using var doc = await GetJsonAsync(url, ct);
        if (doc is null) return null;

        try
        {
            var rel = doc.RootElement.GetProperty("data")[0].GetProperty("relationships");
            foreach (var key in new[] { "syllable-lyrics", "lyrics" })
            {
                if (!rel.TryGetProperty(key, out var container)) continue;
                if (!container.TryGetProperty("data", out var items) || items.GetArrayLength() == 0) continue;

                var attrs = items[0].GetProperty("attributes");
                foreach (var field in new[] { "ttmlLocalizations", "ttml" })
                {
                    if (attrs.TryGetProperty(field, out var t) && t.GetString() is { Length: > 20 } text
                        && text.Contains("begin=") && text.Contains("end="))
                        return text;
                }
            }
        }
        catch
        {
            // 结构不符
        }
        return null;
    }

    public async Task<LyricTrack?> FetchAsync(TrackInfo track, CancellationToken ct)
    {
        if (!HasUserToken || string.IsNullOrWhiteSpace(track.Title)) return null;

        // 先"歌名 + 艺人"，搜不到再只搜歌名（Apple 的搜索对长串艺人名很敏感）
        var terms = new[]
        {
            $"{track.Title} {track.Artist}".Trim(),
            track.Title.Trim(),
        };

        foreach (var term in terms)
        {
            var hits = await SearchAsync(term, ct);
            if (hits.Count == 0) continue;

            // 关键：歌名必须像（旧逻辑只看总分，同艺人不同歌也能过线，配到别的歌就是这样来的）。
            // 排序里带上专辑：同名不同版本（Live / 精选集）靠专辑名区分，时长不可靠时这是唯一依据。
            var candidates = hits
                .Where(h => LyricMatch.Acceptable(track, h.Name, h.Artist))
                .OrderByDescending(h => LyricMatch.Score(track, h.Name, h.Artist, h.DurationMs, h.Album))
                .Take(3);

            foreach (var hit in candidates)
            {
                var ttml = await GetTtmlAsync(hit.Id, ct);
                if (ttml is null) continue;

                var lines = TtmlParser.Parse(ttml);
                if (lines.Count == 0) continue;

                // 不做"歌词长度是否合理"的判定：这是按 song id 取的官方词，长度天然属于这一版；
                // 而播放器上报的时长会错，之前就是拿它把正版词否掉，换上了时间轴不对的降级源。

                var trackMs = (long)track.Duration.TotalMilliseconds;
                IslandWindow.Log($"apple: '{term}' -> {hit.Name} / {hit.Artist} / {hit.Album} id={hit.Id} "
                    + $"dur={hit.DurationMs}/{trackMs} albumSim={LyricMatch.AlbumSimilarity(track.Album, hit.Album):F2} "
                    + $"playedAlbum='{track.Album}' "
                    + $"lines={lines.Count} syll={lines.Count(l => l.Syllables is { Count: > 0 })}");
                return new LyricTrack(lines, "AppleMusic") { MatchedAs = $"{hit.Name} / {hit.Artist}" };
            }
        }

        return null;
    }
}

/// <summary>Apple Music TTML 解析（只取我们渲染需要的那部分：行、逐字 span、背景和声）。</summary>
public static partial class TtmlParser
{
    static readonly XNamespace Ttml = "http://www.w3.org/ns/ttml";
    static readonly XNamespace Ttm = "http://www.w3.org/ns/ttml#metadata";

    public static List<LyricLine> Parse(string? ttml)
    {
        var result = new List<LyricLine>();
        if (string.IsNullOrWhiteSpace(ttml)) return result;

        XDocument doc;
        try { doc = XDocument.Parse(ttml, LoadOptions.PreserveWhitespace); }
        catch { return result; }

        foreach (var p in doc.Descendants(Ttml + "p"))
        {
            // 翻译段不是正文
            if (p.Ancestors(Ttml + "div").Any(d =>
                    ((string?)d.Attribute(Ttm + "role"))?.Contains("translation", StringComparison.OrdinalIgnoreCase) == true))
                continue;

            var syllables = new List<Syllable>();
            Collect(p.Nodes(), syllables, inBackground: false);

            if (syllables.Count > 0)
            {
                var text = string.Concat(syllables.Select(s => s.Text)).Trim();
                if (text.Length == 0) continue;
                result.Add(new LyricLine
                {
                    Ms = syllables[0].Ms,
                    EndMs = syllables[^1].EndMs,
                    Text = text,
                    Syllables = syllables,
                });
                continue;
            }

            var begin = ParseTime((string?)p.Attribute("begin"));
            var end = ParseTime((string?)p.Attribute("end"));
            var plain = PlainText(p);
            if (plain.Length == 0 || begin is null) continue;

            result.Add(new LyricLine
            {
                Ms = begin.Value,
                EndMs = end ?? begin.Value,
                Text = plain,
            });
        }

        result.Sort((a, b) => a.Ms.CompareTo(b.Ms));

        // 行终点缺失时用下一行起点补
        for (var i = 0; i < result.Count; i++)
        {
            if (result[i].EndMs <= result[i].Ms)
                result[i].EndMs = i + 1 < result.Count ? result[i + 1].Ms : result[i].Ms + 4000;
        }

        return result;
    }

    static void Collect(IEnumerable<XNode> nodes, List<Syllable> sink, bool inBackground)
    {
        foreach (var node in nodes)
        {
            if (node is XText text)
            {
                AppendToPrevious(text.Value, sink);
                continue;
            }

            if (node is not XElement el) continue;

            if (el.Name != Ttml + "span")
            {
                Collect(el.Nodes(), sink, inBackground);
                continue;
            }

            var role = (string?)el.Attribute(Ttm + "role") ?? (string?)el.Attribute("role");
            var isBg = inBackground || string.Equals(role, "x-bg", StringComparison.OrdinalIgnoreCase);

            var begin = ParseTime((string?)el.Attribute("begin"));
            if (begin is null)
            {
                Collect(el.Nodes(), sink, isBg);   // 容器 span
                continue;
            }

            if (isBg) continue;                      // 和声/背景人声先不渲染

            var raw = Normalize(el.Value);
            if (raw.Length == 0) continue;

            var end = ParseTime((string?)el.Attribute("end")) ?? begin.Value;
            sink.Add(new Syllable(raw, begin.Value, Math.Max(end, begin.Value + 50)));
        }
    }

    /// <summary>整行纯文本（跳过背景和声 span）。</summary>
    static string PlainText(XElement p)
    {
        var sb = new StringBuilder();
        Walk(p.Nodes());

        void Walk(IEnumerable<XNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node is XText t)
                {
                    sb.Append(t.Value);
                }
                else if (node is XElement el)
                {
                    if (el.Name == Ttml + "span")
                    {
                        var role = (string?)el.Attribute(Ttm + "role") ?? (string?)el.Attribute("role");
                        if (string.Equals(role, "x-bg", StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    Walk(el.Nodes());
                }
            }
        }

        return Normalize(sb.ToString()).Trim();
    }

    static void AppendToPrevious(string text, List<Syllable> sink)    {
        var t = Normalize(text);
        if (t.Length == 0 || sink.Count == 0) return;
        var last = sink[^1];
        sink[^1] = last with { Text = last.Text + t };
    }

    static string Normalize(string s) => s.Replace("\r", "").Replace("\n", "");

    /// <summary>支持 "12.5" / "12.5s" / "00:12.500" / "1:02:03.5"。</summary>
    public static long? ParseTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (value.EndsWith('s')) value = value[..^1];

        try
        {
            double seconds;
            if (value.Contains(':'))
            {
                var parts = value.Split(':');
                seconds = parts.Length switch
                {
                    2 => double.Parse(parts[0], CultureInfo.InvariantCulture) * 60 + double.Parse(parts[1], CultureInfo.InvariantCulture),
                    3 => double.Parse(parts[0], CultureInfo.InvariantCulture) * 3600
                         + double.Parse(parts[1], CultureInfo.InvariantCulture) * 60
                         + double.Parse(parts[2], CultureInfo.InvariantCulture),
                    _ => double.Parse(value.Replace(':', '.'), CultureInfo.InvariantCulture),
                };
            }
            else
            {
                seconds = double.Parse(value, CultureInfo.InvariantCulture);
            }
            return (long)Math.Round(seconds * 1000);
        }
        catch
        {
            return null;
        }
    }
}
