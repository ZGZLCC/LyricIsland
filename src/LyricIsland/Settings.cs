using System.IO;
using System.Text.Json;

namespace LyricIsland;

/// <summary>
/// 本地配置。
/// 优先 %LOCALAPPDATA%\LyricIsland\settings.json；这个环境里程序进程写不了用户目录时，
/// 回退到 exe 同目录的 settings.json。
/// </summary>
public sealed class Settings
{
    public string? MediaUserToken { get; set; }

    /// <summary>人工偏移（毫秒）。正数=歌词提前出现。</summary>
    public int OffsetMs { get; set; }

    public string Storefront { get; set; } = "cn";

    static string? _path;

    static IEnumerable<string> Candidates()
    {
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LyricIsland", "settings.json");
        yield return Path.Combine(AppContext.BaseDirectory, "settings.json");
    }

    /// <summary>可写的那个路径（先写探针文件验证）。</summary>
    public static string FilePath => _path ??= ResolvePath();

    static string ResolvePath()
    {
        foreach (var candidate in Candidates())
        {
            try
            {
                var dir = Path.GetDirectoryName(candidate)!;
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, ".probe");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                return candidate;
            }
            catch
            {
                // 下一个
            }
        }

        return Path.Combine(AppContext.BaseDirectory, "settings.json");
    }

    public static Settings Load()
    {
        // 取"最后写入"的那份：程序只能写 exe 目录那份，用户改的也是它，
        // 如果按固定顺序优先读 %LOCALAPPDATA%，用户设置就永远被旧文件盖住。
        var newest = Candidates()
            .Where(File.Exists)
            .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc)
            .FirstOrDefault();

        if (newest is not null)
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<Settings>(File.ReadAllText(newest));
                if (loaded is not null) return loaded;
            }
            catch
            {
                // 落到默认值
            }
        }

        return new Settings();
    }

    public void Save()
    {
        foreach (var candidate in new[] { FilePath }.Concat(Candidates()).Distinct())
        {
            try
            {
                var dir = Path.GetDirectoryName(candidate)!;
                Directory.CreateDirectory(dir);
                File.WriteAllText(candidate,
                    JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
                _path = candidate;
                return;
            }
            catch
            {
                // 下一个
            }
        }
    }
}
