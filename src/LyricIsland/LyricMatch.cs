using System.Text.RegularExpressions;

namespace LyricIsland;

/// <summary>
/// 歌词匹配的打分与校验。之前各源各写一套打分、而且只看第一名、没有下限，
/// 结果就是"同名不同歌/翻唱/Live 版"照样被采用、时间轴完全对不上。
/// 这里统一成：先按 歌名+艺人+时长 打分，再对拿到手的歌词做时长合理性校验。
/// </summary>
public static class LyricMatch
{
    /// <summary>歌名相似度低于这个值，直接认为不是同一首。</summary>
    const double MinTitleSimilarity = 0.45;

    /// <summary>艺人相似度下限（艺人信息缺失时不判）。</summary>
    const double MinArtistSimilarity = 0.30;

    public static double TitleSimilarity(string wanted, string candidate) =>
        AppleMusic.NameSimilarity(wanted, candidate);

    /// <summary>
    /// 专辑相似度：用来分"同名但不同版本"（Live / 精选集 / 单曲版）。
    /// 播放器给的专辑名常带 " - Single"/" - EP" 后缀，Apple 目录里没有，先抹掉再比。
    /// </summary>
    public static double AlbumSimilarity(string? wanted, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(wanted) || string.IsNullOrWhiteSpace(candidate)) return 0;
        return AppleMusic.NameSimilarity(TrimAlbum(wanted), TrimAlbum(candidate));
    }

    static string TrimAlbum(string album) =>
        Regex.Replace(album, @"\s*[-–—]\s*(single|ep)$", "", RegexOptions.IgnoreCase).Trim();

    public static double Score(TrackInfo track, string name, string artist, int durationMs, string? album = null)
    {
        var title = TitleSimilarity(track.Title, name);

        var artistSimilarity = string.IsNullOrWhiteSpace(track.Artist)
            ? 0.6
            : AppleMusic.NameSimilarity(track.Artist, artist);

        var score = title * 100 + artistSimilarity * 60;

        // 专辑不像就只是拿不到这 30 分，不直接否掉：精选集/再版常常同名同曲不同专辑
        score += AlbumSimilarity(track.Album, album) * 30;

        if (track.Duration.TotalMilliseconds > 1000 && durationMs > 0)
        {
            var diffSeconds = Math.Abs(durationMs - track.Duration.TotalMilliseconds) / 1000.0;
            score -= Math.Min(diffSeconds, 120) * 0.5;
        }

        return score;
    }

    /// <summary>候选是否够格：歌名要像，艺人也不能太离谱。</summary>
    public static bool Acceptable(TrackInfo track, string name, string artist)
    {
        if (TitleSimilarity(track.Title, name) < MinTitleSimilarity) return false;
        if (!ArtistIsInformative(track.Artist)) return true;
        return AppleMusic.NameSimilarity(track.Artist, artist) >= MinArtistSimilarity;
    }

    /// <summary>"群星""未知"这类艺人名没有区分度，不能用来否掉候选。</summary>
    static bool ArtistIsInformative(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return false;
        var normalized = artist.Trim().ToLowerInvariant();
        return normalized is not ("群星" or "未知" or "various artists" or "unknown" or "unknown artist");
    }

    /// <summary>
    /// 歌词本身是否像这首歌。只挡明显离谱的：播放器上报的时长本身会错（实测 269s 的歌
    /// 报过 200s 左右），卡太紧会把正版词误杀，反而让时间轴错误的版本上位。
    /// 版本选谁，交给 专辑+时长 的打分去决定。
    /// </summary>
    public static bool Plausible(IReadOnlyList<LyricLine> lines, TimeSpan duration)
    {
        if (lines.Count < 4) return false;

        var totalMs = duration.TotalMilliseconds;
        if (totalMs < 30_000) return true;      // 时长不可信时不做判断

        var last = lines[^1].Ms;
        if (last > totalMs * 1.8 + 20_000) return false;   // 明显是另一个更长的版本
        if (last < totalMs * 0.15) return false;           // 只覆盖了个开头

        return true;
    }
}
