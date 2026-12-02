using System.IO;
using System.Windows;

namespace LyricIsland;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Contains("--selfcheck"))
        {
            Shutdown(SelfCheck.Run());
            return;
        }

        // 调试：解析一个 TTML 文件，打印行/逐字统计
        var ttmlIndex = Array.IndexOf(e.Args, "--ttml");
        if (ttmlIndex >= 0 && ttmlIndex + 1 < e.Args.Length)
        {
            var lines = TtmlParser.Parse(File.ReadAllText(e.Args[ttmlIndex + 1]));
            Console.WriteLine($"lines={lines.Count} syllableLines={lines.Count(l => l.Syllables is { Count: > 0 })}");
            foreach (var line in lines.Take(3))
                Console.WriteLine($"  {line.Ms} syll={line.Syllables?.Count ?? 0} \"{line.Text}\"");
            Shutdown(0);
            return;
        }

        // 调试：按文件里的 "歌名|艺人" 逐首试各歌词源，用来验证国产播放器场景（不需要真的在播放）
        var lyricFileIndex = Array.IndexOf(e.Args, "--lyricfile");
        if (lyricFileIndex >= 0 && lyricFileIndex + 1 < e.Args.Length)
        {
            // 必须放到线程池跑：在 UI 线程上同步等待会让 async 续体回到不工作的 Dispatcher 而死锁
            var exit = Task.Run(() => RunLyricProbe(e.Args[lyricFileIndex + 1])).GetAwaiter().GetResult();
            Shutdown(exit);
            return;
        }

        // UI 线程上的偶发异常不要整个退出：记录后继续跑（之前就是越界异常直接把程序带走）
        DispatcherUnhandledException += (_, args) =>
        {
            Dump(args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Dump(args.ExceptionObject as Exception);

        try
        {
            var window = new IslandWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            Dump(ex);
            Shutdown(1);
        }
    }

    /// <summary>
    /// 逐首试 LRCLIB / QQ / 网易云，打印谁出了词、多少行。
    /// 文件每行 "歌名|艺人"，UTF-8。
    /// </summary>
    static int RunLyricProbe(string path)
    {
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        catch (IOException)
        {
            // 输出被重定向时不允许改编码
        }

        foreach (var line in File.ReadAllLines(path))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            var parts = trimmed.Split('|');
            var title = parts[0].Trim();
            var artist = parts.Length > 1 ? parts[1].Trim() : "";
            var seconds = parts.Length > 2 && int.TryParse(parts[2].Trim(), out var s) ? s : 0;
            var track = new TrackInfo(title, artist, "", TimeSpan.FromSeconds(seconds), null);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            var lrclib = Probe(Lrclib.FetchAsync(track, cts.Token));
            var qq = Probe(QQMusic.FetchAsync(track, cts.Token));
            var netease = Probe(NetEase.FetchAsync(track, cts.Token));

            Console.WriteLine($"{title} - {artist}");
            Console.WriteLine($"   LRCLIB  {lrclib}");
            Console.WriteLine($"   QQ      {qq}");
            Console.WriteLine($"   NetEase {netease}");
        }

        return 0;
    }

    static string Probe(Task<LyricTrack?> task)
    {
        try
        {
            var result = task.GetAwaiter().GetResult();
            if (result is null) return "null";
            return $"{result.Lines.Count,3} lines  [{result.MatchedAs}]";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    static void Dump(Exception? ex)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(AppContext.BaseDirectory, "crash.log"),
                $"[{DateTime.Now:HH:mm:ss}] {ex}\r\n\r\n");
        }
        catch
        {
            // 不能再抛
        }
    }
}
