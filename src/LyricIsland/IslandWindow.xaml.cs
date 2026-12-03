using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LyricIsland;

public partial class IslandWindow : Window
{
    const double MiniW = 320, MiniH = 40;
    const double FullW = 440, FullH = 104;
    const int CollapseDelayMs = 300;

    /// <summary>开场大图标的边长（和 XAML 里 IntroIcon 的 Width/Height 一致）。</summary>
    const double IntroIconSize = 88;

    /// <summary>开场动画：大图标在屏幕正中停多久、滑到顶部用多久（毫秒）。</summary>
    const int IntroHoldMs = 600, IntroMoveMs = 800;

    /// <summary>
    /// 内置歌词提前量（毫秒）。Apple 通过 SMTC 上报的播放位置本身滞后约 1 秒，
    /// 这是实测校准出的固定补偿（2026-12-02 再提前 150ms），直接烧进同步逻辑；
    /// 设置里的"歌词偏移"是在此之上的额外微调。
    /// </summary>
    const long LyricBiasMs = 1200;

    /// <summary>只有 Apple Music 需要补偿；其它播放器先按 0 处理。</summary>
    long CurrentBiasMs =>
        _player.SessionAppId?.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase) == true ? LyricBiasMs : 0;

    static readonly Color DimColor = Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF);
    static readonly Color LitColor = Colors.White;

    readonly Player _player = new();
    readonly Settings _settings = Settings.Load();
    readonly DispatcherTimer _hoverWatch;
    readonly DispatcherTimer _peekTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    AppleMusic? _apple;
    LyricTrack? _lyric;
    CancellationTokenSource? _lyricCts;

    // 首选源后到的结果，等当前这句唱完再换上去（见 QueueUpgrade）
    LyricTrack? _pendingUpgrade;
    long _pendingUpgradeAtMs = long.MaxValue;
    TrackInfo? _pendingUpgradeTrack;
    string? _pendingUpgradeSource;
    string _pendingUpgradeTag = "";
    CancellationTokenSource? _pendingUpgradeCts;

    // 固定大小的 TextBlock 池：换行只改文字，不增删控件，避免闪一下
    readonly List<TextBlock> _pool = new();
    readonly List<SolidColorBrush> _brushes = new();
    readonly List<Syllable> _syls = new();
    string _lineKey = "";
    string _appliedKey = "";   // 上一次真正处理过的曲目（Title|Artist|Album），用来挡 SMTC 的重复通知
    string _appliedTag = "";   // 上一次用的歌词源分区（apple/qq/netease/other）
    int _activeSyl = -1;
    int _lineIndex = -1;
    string _fallbackText = "等待 Apple Music…";

    double _w = MiniW, _h = MiniH, _targetW = MiniW, _targetH = MiniH;
    double _miniW = MiniW;
    double _maxMiniW = 460;   // 收起态最大宽度，Reposition 时按工作区宽度重算
    long _lastFrameTick;
    bool _expanded;
    bool _closing;
    bool _introStarted;   // 开场动画只演一次
    bool _introDone;
    long _introTick;      // 开场动画起点；0 = 还没开始
    double _introFromY, _introToY;
    long _outsideSince;
    long _rawPos;
    long _nullLineTick;
    SettingsWindow? _settingsWindow;

    public IslandWindow()
    {
        InitializeComponent();

        Pill.Opacity = 0;                        // 开场只有大图标，胶囊在动画里淡入
        IntroIcon.Visibility = Visibility.Collapsed;

        // 首屏是"等待 Apple Music…"：先按这句话量一次宽度，不能顶着 XAML 里的默认 320，
        // 否则文字和右边波形之间会空一截。
        UpdateMiniWidth(_fallbackText);
        _w = _targetW = _miniW;
        Pill.Width = _w;

        _hoverWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _hoverWatch.Tick += (_, _) => WatchHover();

        Loaded += async (_, _) =>
        {
            Reposition();
            CompositionTarget.Rendering += OnFrame;

            Pill.MouseEnter += (_, _) => SetExpanded(true);
            PlayBtn.MouseLeftButtonUp += async (_, _) => await _player.TogglePlayPauseAsync();
            NextBtn.MouseLeftButtonUp += async (_, _) => await _player.NextAsync();
            PrevBtn.MouseLeftButtonUp += async (_, _) => await _player.PreviousAsync();

            // 悬停直接出文字，不做气泡
            PrevBtn.MouseEnter += (_, _) => ShowHint(PrevBtn, "上一首");
            NextBtn.MouseEnter += (_, _) => ShowHint(NextBtn, "下一首");
            PlayBtn.MouseEnter += (_, _) => ShowHint(PlayBtn, _player.IsPlaying ? "暂停" : "播放");
            PrevBtn.MouseLeave += (_, _) => HideHint();
            NextBtn.MouseLeave += (_, _) => HideHint();
            PlayBtn.MouseLeave += (_, _) => HideHint();

            QuitItem.Click += (_, _) => Close();
            ReloadItem.Click += (_, _) =>
            {
                var track = _player.Track;
                if (track is not null) _ = LoadLyricsAsync(track, forceReload: true);
            };
            SettingsItem.Click += (_, _) => OpenSettings();

            _player.TrackChanged += OnTrackChanged;
            _player.StateChanged += OnStateChanged;
            await _player.StartAsync();

            if (_player.Track is null) _peekTimer.Start();
        };

        _peekTimer.Tick += async (_, _) =>
        {
            if (_player.Track is not null) { _peekTimer.Stop(); return; }
            await _player.StartAsync();
        };

        Closed += (_, _) =>
        {
            _closing = true;
            CompositionTarget.Rendering -= OnFrame;
            _hoverWatch.Stop();
            _lyricCts?.Cancel();
            _player.Dispose();
        };
    }

    void OpenSettings()
    {
        if (_settingsWindow is not null) { _settingsWindow.Activate(); return; }

        _settingsWindow = new SettingsWindow(_settings, () =>
        {
            _apple = null;   // token 变了，重建客户端
            var track = _player.Track;
            if (track is not null) _ = LoadLyricsAsync(track, forceReload: true);
        });
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    // ---------- 尺寸 / 展开收起 ----------

    /// <summary>Hover 提示：在岛下方直接写一行字，横向对齐到鼠标指着的那个键。</summary>
    void ShowHint(FrameworkElement anchor, string text)
    {
        if (!_expanded) return;

        HoverHint.Text = text;
        HoverHint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var w = HoverHint.DesiredSize.Width;
        var cx = anchor.TranslatePoint(new Point(anchor.ActualWidth / 2, 0), this).X;
        var x = Math.Clamp(cx - w / 2, 8, Math.Max(8, Width - w - 8));

        HoverHint.Margin = new Thickness(x, FullH + 18, 0, 0);
        HoverHint.Visibility = Visibility.Visible;
    }

    void HideHint() => HoverHint.Visibility = Visibility.Collapsed;


    void WatchHover()
    {
        if (!_expanded)
        {
            _hoverWatch.Stop();
            return;
        }

        if (Native.CursorInside(Pill))
        {
            _outsideSince = 0;
            return;
        }

        if (_outsideSince == 0)
        {
            _outsideSince = Environment.TickCount64;
            return;
        }

        if (Environment.TickCount64 - _outsideSince >= CollapseDelayMs)
        {
            _outsideSince = 0;
            SetExpanded(false);
        }
    }

    void SetExpanded(bool on)
    {
        if (_expanded == on || _closing) return;
        _expanded = on;
        // 收起时回到"当前文字量出来的宽度"，不能退回常量：否则悬停一下再离开，
        // 短文本（比如"未在播放"）会被撑成 320。
        _targetW = on ? FullW : _miniW;
        _targetH = on ? FullH : MiniH;

        if (on)
        {
            _outsideSince = 0;
            _hoverWatch.Start();
        }
        else
        {
            HideHint();
        }
    }

    void StepSize(double dt)
    {
        if (_w == _targetW && _h == _targetH && Math.Abs(Pill.Width - _w) < 0.01) return;

        var k = 1 - Math.Exp(-dt / 0.045);
        _w += (_targetW - _w) * k;
        _h += (_targetH - _h) * k;

        if (Math.Abs(_targetW - _w) < 0.4 && Math.Abs(_targetH - _h) < 0.4)
        {
            _w = _targetW;
            _h = _targetH;
        }

        Pill.Width = _w;
        Pill.Height = _h;

        var p = Math.Clamp((_h - MiniH) / (FullH - MiniH), 0, 1);

        // 封面衔接：收起态的正圆边长大边淡出，展开态的圆角封面从 0.42 倍涨到原尺寸，
        // 两者顶边都在岛的上沿，视觉上就是同一张封面在变形。
        var ease = p * p * (3 - 2 * p);
        ArtMiniScale.ScaleX = ArtMiniScale.ScaleY = 1 + 1.5 * ease;
        ArtFullScale.ScaleX = ArtFullScale.ScaleY = 0.42 + 0.58 * ease;

        Full.Opacity = p;
        Mini.Opacity = 1 - p;
        Full.Visibility = p > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        Mini.Visibility = p < 0.99 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- 位置 ----------

    /// <summary>收起态宽度跟着歌词长度走（封顶，太长就截断）。</summary>
    void UpdateMiniWidth(string text)
    {
        double target;
        try
        {
            // 用真实的 TextBlock 量：FormattedText 对中文字体回退的宽度算不准，
            // 算小了就会把右边的波形挤出画布（看起来像"图标消失"）。
            var probe = new TextBlock
            {
                Text = text,
                FontFamily = MiniLyric.FontFamily,
                FontSize = MiniLyric.FontSize,
                FontWeight = MiniLyric.FontWeight,
                FontStyle = MiniLyric.FontStyle,
            };
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            // 26 封面 + 10 间距 + 20 左右边距 + 12 波形外边距 + 18 波形 + 6 余量
            // 上限跟着窗口宽度走：一句歌词尽量整句显示，只有真的超过屏幕才截断
            target = Math.Clamp(probe.DesiredSize.Width + 92, 140, _maxMiniW);
        }
        catch
        {
            target = MiniW;
        }

        if (Math.Abs(target - _miniW) < 4) return;

        _miniW = target;
        if (!_expanded) _targetW = _miniW;
    }
    void Reposition()
    {
        var (waLeft, waTop, waWidth, waHeight) = Native.WorkAreaDip(this);

        // 窗口铺满整条工作区：收起态的胶囊要能完整显示一句长歌词，而窗口宽度就是它的上限。
        // 透明像素本来就不接收鼠标（分层窗口按 alpha 命中测试），铺宽不会挡住下面的窗口。
        Width = waWidth;
        Left = waLeft;
        _maxMiniW = Math.Max(160, waWidth - 48);

        if (!_introStarted)
        {
            _introStarted = true;
            StartIntro(waTop, waHeight);
            return;
        }

        // 开场之后的每次重定位（DPI 变化）都直接落在顶部；动画途中被重定位就让终点跟着换
        _introToY = waTop;
        if (_introDone) Top = waTop;
    }

    /// <summary>开场大图标（贴窗口顶边）竖直居中时，窗口该放的 Top。</summary>
    static double IntroTop(double waTop, double waHeight) =>
        waTop + Math.Max(0, (waHeight - IntroIconSize) / 2);

    /// <summary>
    /// 开场动画：一枚放大的 App 图标先在屏幕正中停一下，再滑向顶部，同时在移动途中缩小淡出、
    /// 换成正常的胶囊——刚启动时顶部那一条太不起眼。
    /// 只动 Window.Top、Pill.Opacity 和图标的缩放，不碰布局，所以不会和展开/尺寸动画打架。
    /// 推进挂在已有的逐帧回调里（见 StepIntro），不用 WPF 时间轴：
    /// BeginTime 的等待期内动画不生效，窗口会先停在顶部、再跳回中间。
    /// </summary>
    void StartIntro(double waTop, double waHeight)
    {
        _introFromY = IntroTop(waTop, waHeight);
        _introToY = waTop;
        Top = _introFromY;
        Pill.Opacity = 0;
        IntroIcon.Opacity = 1;
        IntroIcon.Visibility = Visibility.Visible;
        _introTick = Stopwatch.GetTimestamp();

        // 工作区太矮（竖屏小窗）就别演了，省得一闪而过
        if (_introFromY - waTop < 40) FinishIntro();
    }

    void StepIntro(long now)
    {
        if (_introDone) return;

        var ms = (now - _introTick) / (double)Stopwatch.Frequency * 1000;
        var p = Math.Clamp((ms - IntroHoldMs) / IntroMoveMs, 0, 1);

        Top = _introFromY + (_introToY - _introFromY) * EaseInOutCubic(p);

        // 移动的前 50%：图标缩到 30%、往上让 16px、淡出；30%~75% 之间胶囊淡入。
        // 两段重叠着走，看起来就是"图标变成了胶囊"，不是硬切。
        var k = EaseInOutCubic(Math.Clamp(p / 0.5, 0, 1));
        IntroIconScale.ScaleX = IntroIconScale.ScaleY = 1 - 0.7 * k;
        IntroIconShift.Y = -16 * k;
        IntroIcon.Opacity = 1 - k;
        Pill.Opacity = Math.Clamp((p - 0.3) / 0.45, 0, 1);

        if (p >= 1) FinishIntro();
    }

    void FinishIntro()
    {
        _introDone = true;
        Top = _introToY;
        Pill.Opacity = 1;
        IntroIcon.Opacity = 0;
        IntroIcon.Visibility = Visibility.Collapsed;
    }

    static double EaseInOutCubic(double p) =>
        p < 0.5 ? 4 * p * p * p : 1 - Math.Pow(-2 * p + 2, 3) / 2;

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Reposition();
    }

    // ---------- 曲目 ----------

    void OnTrackChanged(TrackInfo? track) => Dispatcher.BeginInvoke(() => ApplyTrack(track));

    void OnStateChanged() => Dispatcher.BeginInvoke(UpdatePlayIcon);

    void ApplyTrack(TrackInfo? t)
    {
        var art = ToImage(t?.Art);
        SetArt(ArtMiniHost, art);
        SetArt(ArtFullHost, art);

        // SMTC 切歌时会连发多次 MediaPropertiesChanged（实测 2 次，间隔 1~70ms）。
        // 同一首歌的重复通知只刷新封面，不重启取词、不把进度拨回 0。
        var key = t is null ? "" : $"{t.Title}|{t.Artist}|{t.Album}";
        var tag = LyricSourceOrder.Tag(_player.SessionAppId);
        if (key == _appliedKey)
        {
            // 歌没变但跟随的播放器换了（比如从 Apple Music 切到网易云）：换一家歌词再取一次
            if (tag != _appliedTag)
            {
                _appliedTag = tag;
                if (_player.Track is { } now) _ = LoadLyricsAsync(now);
            }
            return;
        }
        _appliedKey = key;
        _appliedTag = tag;

        _fallbackText = string.IsNullOrWhiteSpace(t?.Title) ? "等待 Apple Music…" : t!.Title;
        TitleFull.Text = t?.Title ?? "";
        ArtistFull.Text = t?.Artist ?? "";
        MiniLyric.Text = _fallbackText;
        UpdateMiniWidth(_fallbackText);

        _lyric = null;
        _lineKey = "";
        _lineIndex = -1;
        _pendingUpgrade = null;
        _pendingUpgradeAtMs = long.MaxValue;
        _player.ResetClock();                 // 进度条回零，不停在上首歌结尾
        ProgScale.ScaleX = 0;
        TimeText.Text = "0:00 / 0:00";
        ShowLine(null);

        if (t is not null) _peekTimer.Stop();
        UpdatePlayIcon();
        if (t is not null) _ = LoadLyricsAsync(t);
    }

    async Task LoadLyricsAsync(TrackInfo track, bool forceReload = false)
    {
        // 火忘任务里的异常会被静默吞掉，所以这里必须自己兜住并留痕
        try
        {
            _lyricCts?.Cancel();
            var cts = new CancellationTokenSource();
            _lyricCts = cts;
            await LoadLyricsCoreAsync(track, forceReload, cts);
        }
        catch (Exception ex)
        {
            Log($"lyrics load crashed: {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 首选源的等待窗口（毫秒）。0 = 不等：所有源一起抢，谁先到先显示，首选后到再换。
    /// 想让"对版的词一上来就是对的"（代价是开头最多等这么久），把它调成 2500 左右：
    /// Apple 官方词实测 1.3~2.0s 才回，窗口内基本都能先拿到，不用换词。
    /// </summary>
    static readonly int PreferredGraceMs = 0;

    async Task LoadLyricsCoreAsync(TrackInfo track, bool forceReload, CancellationTokenSource cts)
    {
        var order = LyricSourceOrder.For(_player.SessionAppId);
        var pref = order[0];
        var prefLabel = LyricSourceOrder.Label(pref);
        var tag = LyricSourceOrder.Tag(_player.SessionAppId);

        _apple ??= new AppleMusic(_settings);
        Log($"lyrics load start: {track.MatchKey} force={forceReload} app={_player.SessionAppId} "
            + $"prefer={prefLabel}");

        // 缓存优先（按播放器分区：同一首歌在不同平台可能是不同版本，不能混用）
        if (!forceReload)
        {
            var cached = LyricCache.TryGet(track, tag);
            if (cached is not null && cached.Lines.Count >= 4)
            {
                Log($"lyrics[{track.Title}] cache lines={cached.Lines.Count} src={cached.Source}");
                _ = Dispatcher.BeginInvoke(() => ApplyLyric(track, cached, cts));

                // 缓存里不是首选源的词：先显示着，后台把对版的那份换上来
                if (!cached.Source.Contains(prefLabel, StringComparison.OrdinalIgnoreCase))
                    _ = UpgradeAsync(track, tag, FetchAsync(pref, track, cts), cts);

                return;
            }
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                try { await Task.Delay(1500, cts.Token); }
                catch (OperationCanceledException) { return; }
            }

            // 不留空：所有源同时开跑，谁先给出能用的词就先上屏（默认不设等待窗口）
            var prefTask = FetchAsync(pref, track, cts);
            var pending = new List<Task<(LyricTrack? Track, string Source)>> { prefTask };

            if (PreferredGraceMs > 0)
            {
                // 先让首选源单独跑一会儿，避免别的源一上来就占位（见 PreferredGraceMs 注释）
                var early = await Task.WhenAny(prefTask, Task.Delay(PreferredGraceMs, cts.Token));
                if (ReferenceEquals(early, prefTask))
                {
                    var (earlyFound, earlySource) = await prefTask;
                    if (earlyFound is not null)
                    {
                        Publish(track, earlyFound, cts, earlySource, tag);
                        return;
                    }
                }
            }

            pending.AddRange(order.Skip(1).Select(source => FetchAsync(source, track, cts)));
            string? shown = null;

            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending);
                pending.Remove(done);

                var (found, source) = await done;
                if (found is null) continue;

                Publish(track, found, cts, source, tag);
                shown = source;
                break;
            }

            if (shown is null) continue;   // 一个都没词：等 1.5 秒重试一轮

            // 先上屏的不是首选源：它回来后原地替换成对版的（最终一定是首选）
            if (shown != prefLabel) _ = UpgradeAsync(track, tag, prefTask, cts);
            return;
        }

        Publish(track, null, cts, null, tag);
    }

    /// <summary>
    /// 后到的首选源结果：不立刻硬切，等当前这句唱完再换（换行本来就是换文字，看不出来）。
    /// 还没到第一句词、或这句已经快结束，就直接换。
    /// </summary>
    async Task UpgradeAsync(TrackInfo track, string tag, Task<(LyricTrack? Track, string Source)> task,
        CancellationTokenSource cts)
    {
        try
        {
            var (found, source) = await task;
            if (found is null || cts.IsCancellationRequested) return;
            QueueUpgrade(track, found, source, tag, cts);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log($"upgrade failed: {ex.GetType().Name} {ex.Message}");
        }
    }

    void QueueUpgrade(TrackInfo track, LyricTrack found, string source, string tag, CancellationTokenSource cts)
    {
        if (cts.IsCancellationRequested) return;

        var pos = _player.PositionMs + CurrentBiasMs + _settings.OffsetMs;
        var index = _lyric?.IndexAt(pos) ?? -1;
        var line = index >= 0 && _lyric is not null ? _lyric.Lines[index] : null;

        // 正在唱、且这句还有一会儿才完 → 记下来，等这句结束的那一刻再换
        if (line is not null && line.EndMs > pos + 120)
        {
            _pendingUpgrade = found;
            _pendingUpgradeAtMs = line.EndMs;
            _pendingUpgradeTrack = track;
            _pendingUpgradeSource = source;
            _pendingUpgradeTag = tag;
            _pendingUpgradeCts = cts;
            Log($"upgrade queued: at={line.EndMs}ms pos={pos}ms src={source}");
            return;
        }

        Publish(track, found, cts, source, tag, upgrade: true);
    }

    void ApplyPendingUpgrade()
    {
        var lyric = _pendingUpgrade;
        var track = _pendingUpgradeTrack;
        var cts = _pendingUpgradeCts;
        var source = _pendingUpgradeSource;
        var tag = _pendingUpgradeTag;

        _pendingUpgrade = null;
        _pendingUpgradeAtMs = long.MaxValue;

        if (lyric is null || track is null || cts is null || cts.IsCancellationRequested) return;

        Log($"upgrade applied at line end: src={source}");
        Publish(track, lyric, cts, source, tag, upgrade: true);
    }

    /// <summary>写缓存并上屏。upgrade=true 表示这是后到的首选源结果，替换时保留当前画面。</summary>
    void Publish(TrackInfo track, LyricTrack? found, CancellationTokenSource cts, string? source, string tag,
        bool upgrade = false)
    {
        if (cts.IsCancellationRequested) return;
        if (found is not null) LyricCache.Save(track, found, tag);

        Log($"lyrics[{track.Title}/{track.Artist}] {source ?? found?.Source ?? "none"}{(upgrade ? "(upgrade)" : "")} "
            + $"matched=[{found?.MatchedAs}] lines={found?.Lines.Count.ToString() ?? "null"} "
            + $"syll={found?.Lines.Count(l => l.Syllables is { Count: > 0 })}");

        _ = Dispatcher.BeginInvoke(() => ApplyLyric(track, found, cts, upgrade));
    }

    async Task<LyricTrack?> TryAppleAsync(TrackInfo track, CancellationTokenSource cts)
    {
        if (_apple is not { HasUserToken: true }) return null;
        try
        {
            var apple = await _apple.FetchAsync(track, cts.Token);
            if (apple is not null && apple.Lines.Count < 4) { Log($"apple rejected: only {apple.Lines.Count} lines"); return null; }
            return apple;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            Log($"apple failed: {ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    /// <summary>按源抓一次：统一做行数校验和失败留痕，任何异常都不会打断别的源。</summary>
    async Task<(LyricTrack? Track, string Source)> FetchAsync(LyricSource source, TrackInfo track,
        CancellationTokenSource cts)
    {
        var label = LyricSourceOrder.Label(source);
        try
        {
            LyricTrack? found = source switch
            {
                LyricSource.AppleMusic => await TryAppleAsync(track, cts),
                LyricSource.Lrclib => await Lrclib.FetchAsync(track, cts.Token),
                LyricSource.QQMusic => await QQMusic.FetchAsync(track, cts.Token),
                LyricSource.NetEase => await NetEase.FetchAsync(track, cts.Token),
                _ => null,
            };

            if (found is not null && found.Lines.Count < 4)
            {
                Log($"{label} rejected: only {found.Lines.Count} lines");
                return (null, label);
            }

            return (found, label);
        }
        catch (OperationCanceledException) { return (null, label); }
        catch (Exception ex)
        {
            Log($"{label} failed: {ex.GetType().Name} {ex.Message}");
            return (null, label);
        }
    }

    void ApplyLyric(TrackInfo track, LyricTrack? found, CancellationTokenSource cts, bool upgrade = false)
    {
        Log($"apply: {track.MatchKey} found={found?.Lines.Count.ToString() ?? "null"} "
            + $"cancelled={cts.IsCancellationRequested} upgrade={upgrade}");
        if (cts.IsCancellationRequested) return;
        var current = _player.Track;
        if (current is null || current.MatchKey != track.MatchKey)
        {
            Log($"lyric dropped: track changed ({track.MatchKey} -> {current?.MatchKey})");
            return;
        }

        _lyric = found;
        _lineKey = "";
        _lineIndex = -1;
        _activeSyl = -1;

        // 升级时不要先切成占位符：下一帧直接按新时间轴画出当前位置该显示的那行，
        // 中间不出现 "♪"/"无歌词" 的闪烁，也不会把进度拨回开头。
        if (upgrade) return;

        if (found is null) ShowSingle("无同步歌词");
        else if (found.Source == "instrumental") ShowSingle("纯音乐");
        else ShowSingle("♪");
    }

    void UpdatePlayIcon()
    {
        PlayBtn.Text = _player.IsPlaying ? "\uE769" : "\uE768";
        PlayBtn.ToolTip = _player.IsPlaying ? "暂停" : "播放";
        Wave.Opacity = _player.IsPlaying ? 1 : 0.35;
    }

    // ---------- 每帧 ----------

    void OnFrame(object? sender, EventArgs e)
    {
        if (_closing) return;

        var now = Stopwatch.GetTimestamp();
        if (_lastFrameTick == 0) _lastFrameTick = now;
        var dt = Math.Clamp((now - _lastFrameTick) / (double)Stopwatch.Frequency, 0, 0.1);
        _lastFrameTick = now;

        StepIntro(now);
        StepSize(dt);
        SyncShape();
        AnimateWave();

        // 时长以 Player 校准出来的为准（TrackInfo.Duration 在切歌瞬间经常是 0）
        var dur = _player.DurationMs > 0
            ? _player.DurationMs
            : (long)(_player.Track?.Duration.TotalMilliseconds ?? 0);

        var pos = Math.Max(0, _player.PositionMs);

        // 歌词只依赖播放头，不依赖时长（有些歌 SMTC 不报时长，不能因此不渲染歌词）
        _rawPos = pos;
        UpdateLyric(pos + CurrentBiasMs + _settings.OffsetMs);

        if (dur <= 0)
        {
            TimeText.Text = $"{Fmt(pos)} / --:--";
            return;
        }

        ProgScale.ScaleX = Math.Clamp(pos / (double)dur, 0, 1);
        TimeText.Text = $"{Fmt(pos)} / {Fmt(dur)}";
    }

    void UpdateLyric(long pos)
    {
        // 首选源后到：等当前这句唱完再换，避免句子中间硬切
        if (_pendingUpgrade is not null && pos >= _pendingUpgradeAtMs)
        {
            ApplyPendingUpgrade();
            return;
        }

        var track = _lyric;
        if (track is null || track.Lines.Count == 0)
        {
            if (MiniLyric.Text != _fallbackText)
            {
                MiniLyric.Text = _fallbackText;
                UpdateMiniWidth(_fallbackText);   // 从歌词行退回歌名/占位符时，宽度也得跟着重算
            }
            return;
        }

        var i = track.IndexAt(pos);

        // 歌词被换掉（切歌/缓存晚到）时 _lineIndex 可能指向旧列表的越界位置
        if (_lineIndex >= track.Lines.Count) _lineIndex = -1;

        // 迟滞：行边界附近 pos 有几十毫秒抖动时不要来回切行（切行=重绘整行，看起来就是闪）
        if (_lineIndex >= 0 && _lineIndex < track.Lines.Count && i >= 0 && i != _lineIndex)
        {
            var currentMs = track.Lines[_lineIndex].Ms;
            if (i > _lineIndex && pos < track.Lines[i].Ms + 120) i = _lineIndex;
            else if (i < _lineIndex && pos > currentMs - 120) i = _lineIndex;
        }
        _lineIndex = i;

        var line = i >= 0 ? track.Lines[i] : null;
        if (line is null)
        {
            var now = Environment.TickCount64;
            if (now - _nullLineTick > 2000)
            {
                _nullLineTick = now;
                Log($"no line: pos={pos} lines={track.Lines.Count} first={(track.Lines.Count > 0 ? track.Lines[0].Ms : -1)} check={i}");
            }
        }

        var lineText = line is null || line.Text.Length == 0 ? "" : line.Text;
        var shown = lineText.Length > 0 ? lineText : _fallbackText;
        if (MiniLyric.Text != shown)
        {
            MiniLyric.Text = shown;
            UpdateMiniWidth(shown);
        }

        var key = line is null ? "" : $"{line.Ms}|{line.Text}";
        if (key != _lineKey)
        {
            _lineKey = key;
            IslandWindow.Log($"line {i} @{pos} raw={_rawPos} off={_settings.OffsetMs}");
            ShowLine(line);
        }

        Highlight(pos);
    }

    // ---------- 逐字渲染 ----------

    void EnsurePool(int count)
    {
        while (_pool.Count < count)
        {
            var brush = new SolidColorBrush(DimColor);
            var block = new TextBlock
            {
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = brush,
                Visibility = Visibility.Collapsed,
            };
            SyllableHost.Children.Add(block);
            _pool.Add(block);
            _brushes.Add(brush);
        }
    }

    /// <summary>换行只改文字和颜色，控件不增删，所以不会闪。</summary>
    void ShowLine(LyricLine? line)
    {
        _syls.Clear();
        _activeSyl = -1;

        if (line is null || line.Text.Length == 0)
        {
            ShowSingle("♪");
            return;
        }

        var syls = line.Syllables is { Count: > 0 } explicitSyl ? explicitSyl : SplitSynthetic(line);
        if (syls.Count == 0)
        {
            ShowSingle("♪");
            return;
        }

        EnsurePool(syls.Count);

        for (var i = 0; i < _pool.Count; i++)
        {
            if (i >= syls.Count)
            {
                _pool[i].Visibility = Visibility.Collapsed;
                continue;
            }

            _pool[i].Text = syls[i].Text;
            _pool[i].Visibility = Visibility.Visible;
            _brushes[i].Color = DimColor;
            _syls.Add(syls[i]);
        }
    }

    void ShowSingle(string text)
    {
        _syls.Clear();
        _activeSyl = -1;
        EnsurePool(1);

        _pool[0].Text = text;
        _pool[0].Visibility = Visibility.Visible;
        _brushes[0].Color = DimColor;

        for (var i = 1; i < _pool.Count; i++) _pool[i].Visibility = Visibility.Collapsed;
    }

    /// <summary>已唱完的直接亮，未唱的是暗色，当前这个按行内进度平滑过渡。</summary>
    void Highlight(long pos)
    {
        if (_syls.Count == 0) return;

        var idx = -1;
        if (pos >= _syls[0].Ms)
        {
            idx = 0;
            while (idx + 1 < _syls.Count && _syls[idx].EndMs <= pos) idx++;
        }

        if (idx != _activeSyl)
        {
            for (var i = 0; i < _syls.Count; i++)
                _brushes[i].Color = i < idx ? LitColor : DimColor;
            _activeSyl = idx;
        }

        if (idx < 0) return;

        var syllable = _syls[idx];
        var t = syllable.EndMs > syllable.Ms
            ? Math.Clamp((pos - syllable.Ms) / (double)(syllable.EndMs - syllable.Ms), 0, 1)
            : 1;
        _brushes[idx].Color = Lerp(DimColor, LitColor, t);
    }

    static Color Lerp(Color from, Color to, double t) => Color.FromArgb(
        (byte)(from.A + (to.A - from.A) * t),
        (byte)(from.R + (to.R - from.R) * t),
        (byte)(from.G + (to.G - from.G) * t),
        (byte)(from.B + (to.B - from.B) * t));

    /// <summary>LRC 只有行级时间：按字/词等分本行时长，做出"扫过"的逐字效果。</summary>
    static List<Syllable> SplitSynthetic(LyricLine line)
    {
        var tokens = new List<string>();
        var cur = new StringBuilder();

        foreach (var ch in line.Text)
        {
            var isCjk = ch >= 0x2E80;
            if (isCjk || char.IsWhiteSpace(ch))
            {
                if (cur.Length > 0) { tokens.Add(cur.ToString()); cur.Clear(); }
                if (isCjk) tokens.Add(ch.ToString());
                else if (tokens.Count > 0) tokens[^1] += ch;
            }
            else
            {
                cur.Append(ch);
            }
        }
        if (cur.Length > 0) tokens.Add(cur.ToString());
        if (tokens.Count == 0) return new List<Syllable>();

        var total = tokens.Sum(t => Math.Max(1, t.Length));
        var span = Math.Max(400, line.EndMs - line.Ms);
        var ms = line.Ms;
        var result = new List<Syllable>(tokens.Count);

        foreach (var token in tokens)
        {
            var weight = Math.Max(1, token.Length);
            var len = (long)Math.Round(span * (double)weight / total);
            result.Add(new Syllable(token, ms, ms + len));
            ms += len;
        }

        return result;
    }

    // ---------- 杂项 ----------

    void SyncShape()
    {
        var h = Pill.ActualHeight;
        if (h <= 0) return;
        var r = Math.Min(h / 2, 24);
        if (Math.Abs(Pill.CornerRadius.TopLeft - r) > 0.2)
            Pill.CornerRadius = new CornerRadius(r);
    }

    /// <summary>
    /// 歌词右边 4 根小波浪：同一条波按相位差错开，看起来是从左往右淌。
    ///
    /// 之前是 |sin(t)| 叠 |sin(1.32t)|：两个频率不成整数比会互相拍频（偶尔整排一起跳或一起停），
    /// 而且 abs 在过零点有折角，到底部会"顿"一下。现在改成 1× + 0.35×2× 的整数倍谐波、
    /// 去掉 abs，再用很慢的包络让整体幅度自然起伏。
    /// </summary>
    void AnimateWave()
    {
        if (!_player.IsPlaying) return;

        var t = Environment.TickCount64 / 1000.0 * WaveSpeed;
        var bars = new[] { Bar0, Bar1, Bar2, Bar3 };
        var norm = 1 + WaveHarmonic;

        for (var i = 0; i < bars.Length; i++)
        {
            var phase = t - i * WavePhaseStep;
            var s = Math.Sin(phase) + WaveHarmonic * Math.Sin(phase * 2 + 0.6);
            var v = (s + norm) / (2 * norm);                // 归一到 0..1
            var env = 0.78 + 0.22 * Math.Sin(t * WaveBreath); // 约 6.6 秒一次的缓慢起伏
            bars[i].Height = 4 + 14 * v * env;
        }
    }

    /// <summary>波浪速度（弧度/秒，越大越快）。基准 5.6。</summary>
    const double WaveSpeed = 5.6;

    /// <summary>相邻两根条的相位差，决定波纹从左往右淌的快慢。</summary>
    const double WavePhaseStep = 1.0;

    /// <summary>
    /// 二次谐波的权重。越大细节越"碎"（看着更活也更躁），0.35 在 5.6 的速度下偏吵，
    /// 现在压到 0.2：整体节奏还是 5.6，但高频那层淡了。
    /// </summary>
    const double WaveHarmonic = 0.2;

    /// <summary>整体幅度呼吸的频率（相对 t）。0.23 配 5.6 是 3.2 秒一次，偏快；0.17 约 6.6 秒一次。</summary>
    const double WaveBreath = 0.17;

    static string Fmt(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes}:{ts.Seconds:00}";
    }

    static readonly SolidColorBrush ArtPlaceholder = MakePlaceholder();

    static SolidColorBrush MakePlaceholder()
    {
        var b = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        b.Freeze();
        return b;
    }

    /// <summary>
    /// 封面画在 Border 的 Background 上：CornerRadius 只裁剪 Background/边框，
    /// 放在里面的 Image 子元素会顶出圆角（收起态就变不成正圆了）。
    /// </summary>
    static void SetArt(Border host, BitmapImage? bmp)
    {
        if (bmp is null)
        {
            host.Background = ArtPlaceholder;
            return;
        }

        var brush = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
        brush.Freeze();
        host.Background = brush;
    }

    static BitmapImage? ToImage(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    static bool _logRotated;

    internal static void Log(string msg)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "diag.log");

            // 日志别无限长：超过 1MB 就从头开始
            if (!_logRotated)
            {
                _logRotated = true;
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 1_000_000) File.Delete(path);
            }

            File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {msg}\r\n");
        }
        catch
        {
            // ignore
        }
    }
}
