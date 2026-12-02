namespace LyricIsland;

/// <summary>歌词源。</summary>
public enum LyricSource
{
    AppleMusic,
    Lrclib,
    QQMusic,
    NetEase,
}

/// <summary>
/// 按"当前是哪个播放器"决定歌词源的优先级。
///
/// 同一首歌在不同平台的版本（时长、剪辑、Live）经常不一样，用别的平台的词就会整体错位。
/// 所以在哪个播放器里放，就优先用哪家的词：Apple Music → 官方 TTML，网易云 → 网易云，
/// QQ 音乐 → QQ，其余（Spotify 等没有公开歌词接口的）走 LRCLIB。
/// </summary>
public static class LyricSourceOrder
{
    public static string Label(LyricSource source) => source switch
    {
        LyricSource.AppleMusic => "AppleMusic",
        LyricSource.Lrclib => "LRCLIB",
        LyricSource.QQMusic => "QQMusic",
        LyricSource.NetEase => "NetEase",
        _ => "?",
    };

    /// <summary>当前播放器最可能给出"对版"歌词的源排在最前，后面是兜底顺序。</summary>
    public static LyricSource[] For(string? appId)
    {
        var id = appId ?? "";

        if (Has(id, "AppleMusic"))
            return new[] { LyricSource.AppleMusic, LyricSource.Lrclib, LyricSource.QQMusic, LyricSource.NetEase };

        if (Has(id, "QQMusic"))
            return new[] { LyricSource.QQMusic, LyricSource.Lrclib, LyricSource.NetEase, LyricSource.AppleMusic };

        if (Has(id, "cloudmusic") || Has(id, "NetEase"))
            return new[] { LyricSource.NetEase, LyricSource.Lrclib, LyricSource.QQMusic, LyricSource.AppleMusic };

        // 未知播放器 / Spotify：没有公开歌词接口，LRCLIB 覆盖最好
        return new[] { LyricSource.Lrclib, LyricSource.QQMusic, LyricSource.NetEase, LyricSource.AppleMusic };
    }

    /// <summary>
    /// 缓存分区。不同播放器各存一份：同一首歌在网易云和 Apple Music 里
    /// 可能对应不同版本，缓存不能混用。
    /// </summary>
    public static string Tag(string? appId)
    {
        var id = appId ?? "";
        if (Has(id, "AppleMusic")) return "apple";
        if (Has(id, "QQMusic")) return "qq";
        if (Has(id, "cloudmusic") || Has(id, "NetEase")) return "netease";
        return "other";
    }

    static bool Has(string id, string token)
        => id.Contains(token, StringComparison.OrdinalIgnoreCase);
}
