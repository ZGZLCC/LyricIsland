using System.Diagnostics;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace LyricIsland;

public sealed record TrackInfo(string Title, string Artist, string Album, TimeSpan Duration, byte[]? Art)
{
    /// <summary>缓存/匹配用的键（含时长）。</summary>
    public string Key => $"{Title}|{Artist}|{Album}|{(long)Duration.TotalSeconds}";

    /// <summary>只认曲目身份（不含时长）：时长会被 SMTC 后续事件刷新，不能用来判等。</summary>
    public string MatchKey => $"{Title}|{Artist}";
}

/// <summary>
/// Apple Music 的 SMTC 桥。
///
/// 关键点：TimelineProperties.Position 是低频整秒快照。这里用「锚点 + 单调时钟外推」把播放头做成连续量，
/// 并且只在"上报值发生变化"时校准（那一刻才带新信息），避免把取整误差当成漂移、反复把播放头往回拽。
/// </summary>
public sealed class Player : IDisposable
{
    const long SeekThresholdMs = 800;
    const double PollIntervalMs = 50;

    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly System.Threading.Timer _calibrator;

    GlobalSystemMediaTransportControlsSessionManager? _manager;
    GlobalSystemMediaTransportControlsSession? _session;

    long _anchorPos;
    long _anchorMono;
    double _rate = 1.0;
    bool _playing;
    long _lastReportedMs = -1;
    int _calibrating;

    public event Action<TrackInfo?>? TrackChanged;
    public event Action? StateChanged;
    public event Action? DurationChanged;

    public TrackInfo? Track { get; private set; }
    public bool IsPlaying => _playing;

    /// <summary>当前跟随的播放器 AUMID，用来判断是否需要补偿（只有 Apple Music 需要）。</summary>
    public string? SessionAppId { get; private set; }

    /// <summary>
    /// 时长单独维护：切歌瞬间 SMTC 常常还没给 EndTime（拿到 0），而 TrackChanged 不会再触发，
    /// 所以必须在校准时刷新。
    /// </summary>
    public long DurationMs { get; private set; }

    public Player()
    {
        var period = TimeSpan.FromMilliseconds(PollIntervalMs);
        _calibrator = new System.Threading.Timer(_ => Calibrate(), null, period, period);
    }

    public async Task StartAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _manager.SessionsChanged += (_, _) => Pick();
        _manager.CurrentSessionChanged += (_, _) => Pick();
        Pick();
    }

    /// <summary>当前播放头（毫秒），连续、可每帧读。</summary>
    public long PositionMs => _playing
        ? _anchorPos + (long)((_clock.ElapsedMilliseconds - _anchorMono) * _rate)
        : _anchorPos;

    void Reanchor(double posMs)
    {
        _anchorPos = (long)posMs;
        _anchorMono = _clock.ElapsedMilliseconds;
        _rate = 1.0;
    }

    /// <summary>切歌时把播放头清零，避免进度条停在上首歌结尾。</summary>
    public void ResetClock()
    {
        _anchorPos = 0;
        _anchorMono = _clock.ElapsedMilliseconds;
        _rate = 1.0;
        _playing = false;
        _lastReportedMs = -1;
        DurationMs = 0;
    }

    void Calibrate()
    {
        if (Interlocked.Exchange(ref _calibrating, 1) == 1) return;
        try
        {
            var session = _session;
            if (session is null) return;

            var playing = session.GetPlaybackInfo().PlaybackStatus
                == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            if (playing != _playing)
            {
                _playing = playing;
                StateChanged?.Invoke();
            }

            if (!playing)
            {
                // 自己没在放，看看别的播放器是否在放（用户切播放器了）
                var alternative = ChooseSession();
                if (alternative is not null && !ReferenceEquals(alternative, _session) && IsSessionPlaying(alternative))
                {
                    _session = alternative;
                    Pick();
                }
                return;
            }

            var timeline = session.GetTimelineProperties();

            var duration = (long)(timeline.EndTime - timeline.StartTime).TotalMilliseconds;
            if (duration > 0 && duration != DurationMs)
            {
                DurationMs = duration;
                DurationChanged?.Invoke();
            }

            var reported = (long)timeline.Position.TotalMilliseconds;

            // 同一秒的重复读数没有新信息，直接跳过 —— 否则取整误差会被当成漂移
            if (reported == _lastReportedMs) return;
            _lastReportedMs = reported;

            var err = reported - PositionMs;

            // 位置一下子跑很远 = seek / 切歌
            if (Math.Abs(err) > SeekThresholdMs)
            {
                Reanchor(reported);
                return;
            }

            // 正常换值：这一刻真实播放头刚跨过 reported，检测已经晚了半个轮询周期，补回来
            Reanchor(reported + PollIntervalMs / 2.0);
            IslandWindow.Log($"sync err={err:F0}ms");
        }
        catch
        {
            // 切歌/退出时 SMTC 会抛，忽略
        }
        finally
        {
            Interlocked.Exchange(ref _calibrating, 0);
        }
    }

    void Pick()
    {
        try
        {
            var session = ChooseSession();

            if (ReferenceEquals(session, _session)) return;

            if (_session is not null)
            {
                _session.MediaPropertiesChanged -= OnMediaProps;
                _session.TimelinePropertiesChanged -= OnTimeline;
                _session.PlaybackInfoChanged -= OnPlaybackInfo;
            }

            _session = session;

            SessionAppId = session?.SourceAppUserModelId;
            IslandWindow.Log($"session: {SessionAppId ?? "none"}");

            if (session is null)
            {
                Track = null;
                _playing = false;
                TrackChanged?.Invoke(null);
                StateChanged?.Invoke();
                return;
            }

            session.MediaPropertiesChanged += OnMediaProps;
            session.TimelinePropertiesChanged += OnTimeline;
            session.PlaybackInfoChanged += OnPlaybackInfo;
            _ = LoadTrackAsync(session);
        }
        catch
        {
            // ignore
        }
    }

    static bool IsSessionPlaying(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.GetPlaybackInfo().PlaybackStatus
                == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 多个播放器同时存在时怎么选：优先"正在播放"的，其次系统当前会话，最后任意一个。
    /// 这样用户切到 QQ 音乐一按播放，岛就会跟过去。
    /// </summary>
    GlobalSystemMediaTransportControlsSession? ChooseSession()
    {
        try
        {
            var manager = _manager;
            if (manager is null) return null;

            var sessions = manager.GetSessions();
            var current = manager.GetCurrentSession();

            var playing = sessions.Where(IsSessionPlaying).ToList();

            if (playing.Count > 0)
            {
                // 我们正在跟的这个如果还在播，就别乱切
                if (_session is not null && playing.Contains(_session)) return _session;
                if (current is not null && playing.Contains(current)) return current;
                return playing[0];
            }

            return current ?? (_session is not null ? _session : sessions.FirstOrDefault());
        }
        catch
        {
            return _session;
        }
    }
    void OnMediaProps(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        => _ = LoadTrackAsync(sender);

    void OnTimeline(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        if (_playing) return;
        var timeline = sender.GetTimelineProperties();
        Reanchor(timeline.Position.TotalMilliseconds);
    }

    void OnPlaybackInfo(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        var playing = sender.GetPlaybackInfo().PlaybackStatus
            == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        if (playing == _playing) return;

        _playing = playing;
        if (!playing) _anchorPos = PositionMs;   // 冻结在当前值
        StateChanged?.Invoke();
    }

    async Task LoadTrackAsync(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var properties = await session.TryGetMediaPropertiesAsync();
            var timeline = session.GetTimelineProperties();
            var art = await ReadBytesAsync(properties.Thumbnail);

            var apple = session.SourceAppUserModelId?.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase) == true;
            var (artist, album) = SplitArtistAlbum(properties.Artist ?? "", properties.AlbumTitle ?? "", apple);

            Track = new TrackInfo(
                properties.Title ?? "",
                artist,
                album,
                timeline.EndTime - timeline.StartTime,
                art);

            var duration = (long)(timeline.EndTime - timeline.StartTime).TotalMilliseconds;
            if (duration > 0) DurationMs = duration;

            Reanchor(timeline.Position.TotalMilliseconds);
            TrackChanged?.Invoke(Track);
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>
    /// Apple Music 的 SMTC 把专辑塞在艺人字段里（"周深 — 有我 - Single"），AlbumTitle 反而是空的。
    /// 拆开后艺人相似度、专辑判定才有意义；只在 Apple Music 且 AlbumTitle 为空时动，别影响别的播放器。
    /// </summary>
    internal static (string Artist, string Album) SplitArtistAlbum(string artist, string album, bool appleMusic)
    {
        if (!appleMusic) return (artist, album);

        var sep = artist.LastIndexOf(" — ", StringComparison.Ordinal);
        if (sep <= 0) return (artist, album);

        var name = artist[..sep].Trim();
        var disc = artist[(sep + 3)..].Trim();
        if (name.Length == 0 || disc.Length == 0) return (artist, album);

        // 有 AlbumTitle 就用它，没有才用艺人串里那段
        return (name, string.IsNullOrWhiteSpace(album) ? disc : album);
    }

    static async Task<byte[]?> ReadBytesAsync(IRandomAccessStreamReference? reference)
    {
        if (reference is null) return null;
        try
        {
            using var stream = await reference.OpenReadAsync();
            var size = (uint)stream.Size;
            if (size == 0 || size > 8_000_000) return null;

            using var reader = new DataReader(stream);
            await reader.LoadAsync(size);
            var buffer = new byte[size];
            reader.ReadBytes(buffer);
            return buffer;
        }
        catch
        {
            return null;
        }
    }

    public Task TogglePlayPauseAsync() => _session?.TryTogglePlayPauseAsync().AsTask() ?? Task.CompletedTask;

    public Task NextAsync() => _session?.TrySkipNextAsync().AsTask() ?? Task.CompletedTask;

    public Task PreviousAsync() => _session?.TrySkipPreviousAsync().AsTask() ?? Task.CompletedTask;

    public void Dispose()
    {
        _calibrator.Dispose();
        Pick();
    }
}
