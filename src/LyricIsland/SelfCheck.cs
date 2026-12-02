using System.IO;
using System.Text;

namespace LyricIsland;

/// <summary>
/// 无窗口自检（`LyricIsland.exe --selfcheck`）。歌词解析是不可见的逻辑，
/// 出错只会表现为"词不对齐"，所以留一个能跑的检查，比手点靠谱。
/// </summary>
internal static class SelfCheck
{
    public static int Run()
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch (IOException) { /* 输出被重定向时不允许改编码 */ }
        var failures = 0;
        var log = new StringBuilder();

        void Check(string name, bool ok, string detail = "")
        {
            log.AppendLine($"{(ok ? "PASS" : "FAIL")}  {name}{(ok ? "" : "  ← " + detail)}");
            if (!ok) failures++;
        }

        // 1) 多时间戳 + 元信息 + 行尾空白
        var lrc = """
                  [ar:Someone]
                  [ti:Test]
                  [offset:-500]
                  [00:12.50][00:45.00]hello
                  [00:20.00]world
                  """;
        var track = LrcParser.Parse(lrc);
        Check("解析成功", track is not null);
        if (track is null) return Report(log, failures);

        Check("行数=3（元信息被忽略）", track.Lines.Count == 3, $"实际 {track.Lines.Count}");
        Check("offset 生效：12500-500=12000", track.Lines[0].Ms == 12000, $"实际 {track.Lines[0].Ms}");
        Check("第二行 19500", track.Lines[1].Ms == 19500, $"实际 {track.Lines[1].Ms}");
        Check("第三行 44500", track.Lines[2].Ms == 44500, $"实际 {track.Lines[2].Ms}");
        Check("首行终点=次行起点", track.Lines[0].EndMs == 19500, $"实际 {track.Lines[0].EndMs}");
        Check("末行终点=起点+5000", track.Lines[2].EndMs == 49500, $"实际 {track.Lines[2].EndMs}");
        Check("IndexAt(0) = -1（未开始）", track.IndexAt(0) == -1, $"实际 {track.IndexAt(0)}");
        Check("IndexAt(20000) = 1", track.IndexAt(20000) == 1, $"实际 {track.IndexAt(20000)}");
        Check("IndexAt(999999) = 2（最后一行）", track.IndexAt(999999) == 2, $"实际 {track.IndexAt(999999)}");

        // 2) 空/无时间戳的输入不能炸
        Check("空输入返回 null", LrcParser.Parse("") is null);
        Check("纯元信息返回 null", LrcParser.Parse("[ar:x]\n[ti:y]") is null);

        // 3) 标题清洗
        var cands = Lrclib.CandidatesForTest("Song Name (feat. Other) - Remastered 2011").ToList();
        Check("标题清洗产生了更多候选", cands.Count > 1, string.Join(" | ", cands));

        // 3b) 专辑相似度：用来区分同名不同版本
        Check("专辑：单曲后缀被忽略",
            LyricMatch.AlbumSimilarity("梦见你 (电影《时间之子》主题曲) - Single", "梦见你 (电影《时间之子》主题曲)") > 0.9,
            LyricMatch.AlbumSimilarity("梦见你 (电影《时间之子》主题曲) - Single", "梦见你 (电影《时间之子》主题曲)").ToString());
        Check("专辑：Live 版能分开",
            LyricMatch.AlbumSimilarity("我好吗?-太阳如常升起", "歌手2026 (第10期 Live典藏版)") < 0.2,
            LyricMatch.AlbumSimilarity("我好吗?-太阳如常升起", "歌手2026 (第10期 Live典藏版)").ToString());

        // 3c) Apple 的 SMTC 把专辑塞在艺人串里，要拆出来
        var (aa1, aa2) = Player.SplitArtistAlbum("周深 — 有我 - Single", "", true);
        Check("Apple：艺人串拆出专辑", aa1 == "周深" && aa2 == "有我 - Single", $"{aa1} / {aa2}");
        var (ba1, ba2) = Player.SplitArtistAlbum("A & B", "", false);
        Check("非 Apple 播放器：不动艺人串", ba1 == "A & B" && ba2 == "", $"{ba1} / {ba2}");

        // 3d) 合理性判定要宽容：上报时长会错（《冬眠》269s 被报成 ~200s，正版词被判"太长"）
        var longTail = Enumerable.Range(0, 5)
            .Select(i => new LyricLine { Ms = 200_000 + i * 10_000, EndMs = 210_000 + i * 10_000, Text = "x" }).ToList();
        Check("合理性：比上报时长长一点也接受", LyricMatch.Plausible(longTail, TimeSpan.FromSeconds(200)));
        Check("合理性：明显更长仍拒绝", !LyricMatch.Plausible(longTail, TimeSpan.FromSeconds(90)));
        var headOnly = Enumerable.Range(0, 5)
            .Select(i => new LyricLine { Ms = i * 2000, EndMs = i * 2000 + 1000, Text = "x" }).ToList();
        Check("合理性：只覆盖开头仍拒绝", !LyricMatch.Plausible(headOnly, TimeSpan.FromSeconds(269)));

        // 4) Apple TTML：逐字 span、背景和声跳过、翻译段跳过、多种时间格式
        const string ttml = """
            <tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttm="http://www.w3.org/ns/ttml#metadata" xml:lang="zh-Hans">
              <body>
                <div>
                  <p begin="1.5s" end="4s"><span begin="1.5s" end="2.2s">你好</span><span begin="2.2s" end="4s">世界</span></p>
                  <p begin="4s" end="6s"><span begin="4s" end="5s">主唱</span><span ttm:role="x-bg" begin="5s" end="6s">和声</span></p>
                  <p begin="00:06.500" end="8"><span>行级</span></p>
                </div>
                <div ttm:role="x-translation">
                  <p begin="1.5" end="4">这是翻译，不该出现</p>
                </div>
              </body>
            </tt>
            """;
        var lines = TtmlParser.Parse(ttml);
        Check("TTML 行数=3（翻译段被排除）", lines.Count == 3, $"实际 {lines.Count}");
        if (lines.Count == 3)
        {
            Check("首行是逐字（2 个音节）", lines[0].Syllables?.Count == 2, $"实际 {lines[0].Syllables?.Count}");
            Check("首行文本=你好世界", lines[0].Text == "你好世界", lines[0].Text);
            Check("首行起点 1500ms", lines[0].Ms == 1500, $"实际 {lines[0].Ms}");
            Check("背景和声被跳过", lines[1].Text == "主唱", lines[1].Text);
            Check("末行起点 6500ms", lines[2].Ms == 6500, $"实际 {lines[2].Ms}");
        }
        Check("时间解析 00:06.500 = 6500", TtmlParser.ParseTime("00:06.500") == 6500, $"{TtmlParser.ParseTime("00:06.500")}");
        Check("时间解析 12.5 = 12500", TtmlParser.ParseTime("12.5") == 12500, $"{TtmlParser.ParseTime("12.5")}");

        // 4) 播放器 → 首选歌词源 / 缓存分区
        const string AppleId = "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App";
        Check("Apple Music 首选官方词",
            LyricSourceOrder.For(AppleId)[0] == LyricSource.AppleMusic);
        Check("网易云首选网易云",
            LyricSourceOrder.For("cloudmusic.exe")[0] == LyricSource.NetEase);
        Check("QQ 音乐首选 QQ",
            LyricSourceOrder.For("QQMusic.exe")[0] == LyricSource.QQMusic);
        Check("未知播放器首选 LRCLIB",
            LyricSourceOrder.For("Spotify.exe")[0] == LyricSource.Lrclib);
        Check("播放器为空也不炸",
            LyricSourceOrder.For(null).Length == 4);
        Check("缓存分区：Apple",
            LyricSourceOrder.Tag(AppleId) == "apple");
        Check("缓存分区：网易云",
            LyricSourceOrder.Tag("CloudMusic.exe") == "netease");
        Check("缓存分区：未知",
            LyricSourceOrder.Tag("foobar2000.exe") == "other");

        return Report(log, failures);
    }

    static int Report(StringBuilder log, int failures)
    {
        Console.WriteLine(log.ToString());
        Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
        return failures == 0 ? 0 : 1;
    }
}
