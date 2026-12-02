using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LyricIsland;

/// <summary>
/// 歌词缓存：按 曲名|艺人|专辑|时长 存一份已解析好的歌词，切歌不用再等网络。
/// 存的是解析结果（含逐字时间轴），所以离线也能用。
/// </summary>
public static class LyricCache
{
    public sealed class DtoLine
    {
        [JsonPropertyName("m")] public long Ms { get; set; }
        [JsonPropertyName("e")] public long EndMs { get; set; }
        [JsonPropertyName("t")] public string Text { get; set; } = "";
        [JsonPropertyName("s")] public List<DtoSyl>? Syl { get; set; }
    }

    public sealed class DtoSyl
    {
        [JsonPropertyName("t")] public string Text { get; set; } = "";
        [JsonPropertyName("m")] public long Ms { get; set; }
        [JsonPropertyName("e")] public long EndMs { get; set; }
    }

    public sealed class Dto
    {
        [JsonPropertyName("src")] public string Source { get; set; } = "";
        [JsonPropertyName("lines")] public List<DtoLine> Lines { get; set; } = new();
    }

    static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    static string _dir = "";

    /// <summary>
    /// 优先放 %LOCALAPPDATA%；这台机器上程序进程建不了那个子目录（pwsh 可以），
    /// 所以失败就退回 exe 同目录。
    /// </summary>
    public static string Dir => _dir.Length > 0 ? _dir : (_dir = ResolveDir());

    static string ResolveDir()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LyricIsland", "cache"),
            Path.Combine(AppContext.BaseDirectory, "cache"),
        };

        foreach (var candidate in candidates)
        {
            // 光能建目录不算数，得真写一个文件才算可用
            try
            {
                Directory.CreateDirectory(candidate);
                var probe = Path.Combine(candidate, ".probe");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                return candidate;
            }
            catch
            {
                // 换下一个
            }
        }

        return Path.Combine(AppContext.BaseDirectory, "cache");
    }

    static string PathFor(TrackInfo track, string tag)
    {
        // tag = 播放器分区（apple/qq/netease/other），见 LyricSourceOrder.Tag
        var key = $"{track.Title}|{track.Artist}|{track.Album}|{tag}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        return Path.Combine(Dir, hash + ".json");
    }

    public static LyricTrack? TryGet(TrackInfo track, string tag = "")
    {
        try
        {
            var path = PathFor(track, tag);
            if (!File.Exists(path)) return null;

            var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(path), Json);
            if (dto is null || dto.Lines.Count == 0) return null;

            var lines = dto.Lines.Select(l => new LyricLine
            {
                Ms = l.Ms,
                EndMs = l.EndMs,
                Text = l.Text,
                Syllables = l.Syl?.Select(s => new Syllable(s.Text, s.Ms, s.EndMs)).ToList(),
            }).ToList();

            return new LyricTrack(lines, "cache:" + dto.Source);
        }
        catch (Exception ex)
        {
            IslandWindow.Log($"cache read failed: {ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    public static void Save(TrackInfo track, LyricTrack lyric, string tag = "")
    {
        try
        {
            if (lyric.Lines.Count == 0) return;

            Directory.CreateDirectory(Dir);
            var dto = new Dto
            {
                Source = lyric.Source,
                Lines = lyric.Lines.Select(l => new DtoLine
                {
                    Ms = l.Ms,
                    EndMs = l.EndMs,
                    Text = l.Text,
                    Syl = l.Syllables?.Select(s => new DtoSyl { Text = s.Text, Ms = s.Ms, EndMs = s.EndMs }).ToList(),
                }).ToList(),
            };

            File.WriteAllText(PathFor(track, tag), JsonSerializer.Serialize(dto, Json));
        }
        catch (Exception ex)
        {
            IslandWindow.Log($"cache write failed: {ex.GetType().Name} {ex.Message}");
        }
    }

    public static (int Files, long Bytes) Stats()
    {
        try
        {
            if (!Directory.Exists(Dir)) return (0, 0);
            var files = Directory.GetFiles(Dir, "*.json");
            return (files.Length, files.Sum(f => new FileInfo(f).Length));
        }
        catch
        {
            return (0, 0);
        }
    }

    public static void Clear()
    {
        try
        {
            if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true);
        }
        catch
        {
            // 有些文件被占用就下次再说
        }
    }
}
