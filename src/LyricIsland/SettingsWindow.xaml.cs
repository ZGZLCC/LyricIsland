using System.Windows;

namespace LyricIsland;

public partial class SettingsWindow : Window
{
    readonly Settings _settings;
    readonly Action _onSaved;

    public SettingsWindow(Settings settings, Action onSaved)
    {
        InitializeComponent();

        _settings = settings;
        _onSaved = onSaved;

        TokenBox.Text = settings.MediaUserToken ?? "";
        OffsetSlider.Value = Math.Clamp(settings.OffsetMs, (int)OffsetSlider.Minimum, (int)OffsetSlider.Maximum);
        UpdateOffsetText();

        // 拖动即时生效：岛每帧都读 settings.OffsetMs，所以能边听边对
        OffsetSlider.ValueChanged += (_, e) =>
        {
            _settings.OffsetMs = (int)e.NewValue;
            UpdateOffsetText();
        };

        SaveBtn.Click += (_, _) => Save();
        CloseBtn.Click += (_, _) => Close();

        ClearBtn.Click += (_, _) =>
        {
            LyricCache.Clear();
            RefreshCacheText();
            CacheText.Text = "已清空";
        };

        PathText.Text = "配置文件：" + Settings.FilePath;
        RefreshCacheText();

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove();
        };
    }

    void UpdateOffsetText()
    {
        var value = (int)OffsetSlider.Value;
        OffsetText.Text = value == 0
            ? "0 ms"
            : $"{value:+0;-0} ms（{(value > 0 ? "提前" : "延后")}）";
    }

    void Save()
    {
        _settings.MediaUserToken = string.IsNullOrWhiteSpace(TokenBox.Text) ? null : TokenBox.Text.Trim();
        _settings.OffsetMs = (int)OffsetSlider.Value;
        _settings.Save();
        _onSaved();
        Close();
    }

    void RefreshCacheText()
    {
        var (files, bytes) = LyricCache.Stats();
        CacheText.Text = $"{files} 首 / {bytes / 1024.0:F0} KB";
    }
}
