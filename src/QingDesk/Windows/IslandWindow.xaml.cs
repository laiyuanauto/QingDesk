using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GestureFlow.App;
using QingDesk.Models;
using QingDesk.Native;
using QingDesk.Services;

namespace QingDesk.Windows;

public partial class IslandWindow : Window
{
    private readonly AppConfig _config;
    private readonly QQMusicSession _player = new();
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _leave = new() { Interval = TimeSpan.FromMilliseconds(850) };
    private TurnNotifications _notifications = new(DateTimeOffset.Now);
    private IReadOnlyList<AiTurn> _turns = [];
    private IReadOnlyList<QuotaReading> _quota = [];
    private QQMusicPlayback? _track;
    private bool _expanded, _enabled, _fullscreen, _reading, _readingMusic, _sending;
    private DateTimeOffset _nextQuota, _nextTasks, _nextMusic, _dismissAt;
    private DateTimeOffset _musicErrorUntil;
    private bool _retryingMusic;
    private int _musicCommandVersion;
    private readonly List<AiTurn> _finished = [];
    private int _generation;
    internal event Action? HideRequested;
    internal bool AllowClose { get; set; }
    internal bool ShouldBeTopmost => _config.IslandOnTop || _finished.Count > 0 || _expanded;

    internal IslandWindow(AppConfig config)
    {
        _config = config;
        InitializeComponent();
        _tick.Tick += (_, _) => Tick();
        _leave.Tick += (_, _) => { _leave.Stop(); if (!IsMouseOver) Expand(false); };
        MouseLeave += (_, _) => { if (_expanded) _leave.Start(); };
        MouseEnter += (_, _) => _leave.Stop();
        Loaded += (_, _) => { ApplyLayer(); Position(); };
        SizeChanged += (_, _) => Position();
        Closed += (_, _) => Stop();
        var hide = new MenuItem { Header = "隐藏灵动岛" };
        hide.Click += (_, _) => HideRequested?.Invoke();
        ContextMenu = new ContextMenu { Items = { hide } };
        Render(DateTimeOffset.Now);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!AllowClose) e.Cancel = true;
    }

    internal void Enable(bool enabled)
    {
        if (!enabled)
        {
            Stop();
            Hide();
            return;
        }
        if (_enabled) return;
        _enabled = true;
        _notifications = new(DateTimeOffset.Now);
        _nextQuota = _nextTasks = _nextMusic = default;
        _tick.Start();
        Tick();
    }

    private void Stop()
    {
        _generation++;
        _enabled = false;
        _tick.Stop();
        _leave.Stop();
        _finished.Clear();
        _track = null;
        _musicErrorUntil = default;
        _retryingMusic = false;
        _turns = [];
        _quota = [];
        _expanded = false;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(WindowMessage);
        ApplyLayer();
        Position();
    }

    private nint WindowMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == 0x0021) { handled = true; return 3; } // WM_MOUSEACTIVATE → MA_NOACTIVATE
        return 0;
    }

    internal void Position()
    {
        var work = SystemParameters.WorkArea;
        Fit.MaxWidth = Math.Max(1, work.Width - 8);
        Fit.MaxHeight = Math.Max(1, work.Height - 8);
        Left = Math.Round(work.Left + (work.Width - ActualWidth) / 2);
        Top = work.Top + 3;
    }

    internal void ApplyLayer()
    {
        if (new WindowInteropHelper(this).Handle == 0) return;
        if (ShouldBeTopmost)
        {
            DesktopInterop.MarkToolWindow(this, noActivate: true);
            Topmost = true;
        }
        else
        {
            Topmost = false;
            DesktopInterop.AttachToDesktopLayer(this);
        }
    }

    private void Tick()
    {
        if (!_enabled) return;
        var now = DateTimeOffset.Now;
        var full = GestureHost.IsForegroundFullscreenOnPrimary();
        if (_fullscreen != full)
        {
            _fullscreen = full;
            if (full)
            {
                _leave.Stop();
                _expanded = false;
                Hide();
            }
            else if (_finished.Count > 0) _dismissAt = now.AddSeconds(8);
        }
        if (!full && !IsVisible)
        {
            Render(now);
            Show();
            ApplyLayer();
        }
        if (!full && _finished.Count > 0 && now >= _dismissAt)
        {
            _finished.Clear();
            Render(now);
            ApplyLayer();
        }
        if (!_reading && now >= _nextTasks) _ = ReadActivityAsync(now);
        if (_musicErrorUntil != default && now >= _musicErrorUntil) RenderMusic(now);
        if (!full && !_readingMusic && !_sending && now >= _nextMusic) _ = ReadMusicAsync();
    }

    internal void Refresh()
    {
        _nextQuota = _nextTasks = _nextMusic = default;
        if (_enabled) Tick();
    }

    private async Task ReadActivityAsync(DateTimeOffset now)
    {
        _reading = true;
        var generation = _generation;
        bool refreshQuota = now >= _nextQuota;
        _nextTasks = now.AddSeconds(3);
        try
        {
            var tasks = await Task.Run(() => IslandActivity.Read(now));
            if (!_enabled || generation != _generation) return;
            if (UpdateTasks(tasks, DateTimeOffset.Now) || refreshQuota)
            {
                var quota = await Task.Run(() => IslandQuota.Read(DateTimeOffset.Now));
                if (!_enabled || generation != _generation) return;
                _nextQuota = DateTimeOffset.Now.AddSeconds(20);
                UpdateQuota(quota, DateTimeOffset.Now);
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.GetType().Name); }
        finally { _reading = false; }
    }

    internal bool UpdateTasks(IReadOnlyList<AiTurn> tasks, DateTimeOffset now)
    {
        var ended = _notifications.Observe(tasks, now);
        bool changed = !_turns.SequenceEqual(tasks);
        _turns = tasks;
        if (_config.NotifyAiFinished && ended.Count > 0)
        {
            _finished.AddRange(ended);
            _dismissAt = now.AddSeconds(8);
            _expanded = false;
            _leave.Stop();
            ApplyLayer();
            if (SystemParameters.ClientAreaAnimation)
                Surface.BeginAnimation(OpacityProperty, new DoubleAnimation(.35, 1, TimeSpan.FromMilliseconds(240)));
            changed = true;
        }
        if (changed) Render(now);
        return ended.Count > 0;
    }

    internal void UpdateQuota(IReadOnlyList<QuotaReading> quota, DateTimeOffset now)
    {
        _quota = quota;
        Render(now);
    }

    internal static string DescribeEnd(IReadOnlyList<AiTurn> ended) =>
        ended.Count == 1 ? $"{ended[0].Source} 任务{ended[0].Label}   ·   {ended[0].LocalTime}"
        : $"{ended.Count} 个 AI 任务已结束" + (ended.Any(t => t.Status == "failed") ? "   ·   有失败任务" : "");

    private async Task ReadMusicAsync()
    {
        _readingMusic = true;
        var generation = _generation;
        var commandVersion = _musicCommandVersion;
        try
        {
            var (song, retry) = await _player.ReadAsync();
            if (!_enabled || generation != _generation || commandVersion != _musicCommandVersion) return;
            UpdateMusic(song, retry, DateTimeOffset.Now);
        }
        finally { _readingMusic = false; }
    }

    internal void UpdateMusic(QQMusicPlayback? song, bool retry, DateTimeOffset now)
    {
        var keepPrevious = retry && !_retryingMusic;
        _retryingMusic = retry;
        _nextMusic = now.AddSeconds(keepPrevious ? 2 : song == null ? 15 : 3);
        if (keepPrevious || _track == song) return;
        _track = song;
        RenderMusic(now);
    }

    private async void Music_Click(object sender, RoutedEventArgs e)
    {
        if (_sending || _track == null) return;
        _sending = true;
        _musicCommandVersion++;
        var generation = _generation;
        try
        {
            var command = sender == Previous ? QQMusicCommand.Previous :
                sender == Next ? QQMusicCommand.Next : QQMusicCommand.Toggle;
            var sent = await _player.TryCommandAsync(command);
            if (_enabled && generation == _generation) MusicCommandCompleted(sent, DateTimeOffset.Now);
        }
        finally { _sending = false; }
    }

    internal void MusicCommandCompleted(bool sent, DateTimeOffset now)
    {
        _musicErrorUntil = sent ? default : now.AddSeconds(3);
        _nextMusic = default;
        RenderMusic(now);
    }

    private void RenderMusic(DateTimeOffset now)
    {
        if (_track == null || _musicErrorUntil <= now) _musicErrorUntil = default;
        Music.Visibility = _track == null ? Visibility.Collapsed : Visibility.Visible;
        MusicMark.Visibility = _track is { IsPlaying: true } && _finished.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_track == null) { Cover.Background = null; return; }
        Track.Text = _track.Title;
        Artist.Text = _musicErrorUntil > now ? "QQ 音乐暂时无法控制"
            : "QQ 音乐" + (_track.Artist.Length == 0 ? "" : "  ·  " + _track.Artist);
        Cover.Background = _track.Cover == null ? null : new ImageBrush(_track.Cover) { Stretch = Stretch.UniformToFill };
        Previous.IsEnabled = _track.CanPrevious;
        Next.IsEnabled = _track.CanNext;
        PlayPause.IsEnabled = _track.CanToggle;
        PlayPause.Content = _track.IsPlaying ? "\uE769" : "\uE768";
        PlayPause.ToolTip = _track.IsPlaying ? "暂停" : "播放";
    }

    internal sealed record QuotaRow(string Name, string Value, string Color, double Fill, string Reset, string Detail);

    private static QuotaRow Row(QuotaReading q, DateTimeOffset now)
    {
        var usable = q.IsCurrent(now);
        var color = !usable ? "#8C929E" : q.Remaining <= 10 ? "#FF9484" :
            q.Provider switch { "Codex" => "#63EABF", "Gemini" => "#B9A6FF", _ => "#FFC27C" };
        var value = usable ? $"{q.Remaining:0.#}%" : "待更新";
        var reset = usable && q.ResetAt.HasValue ? q.ResetAt.Value.ToLocalTime().ToString("M/d HH:mm") + " 重置" : "";
        var label = q.Provider + " " + q.Period;
        var source = q.Provider == "Codex" ? "Codex" : "反重力 · " + q.Provider;
        return new(label, value, color, usable ? q.Remaining * 1.17 : 0, reset,
            $"{source}   {q.Period}剩余 {value}\n采样于 {q.SampledAt.ToLocalTime():M/d HH:mm}   {reset}");
    }

    internal void Render(DateTimeOffset now)
    {
        var brief = _quota.Where(q => q.Minutes == 10080 && (q.Provider is "Codex" or "Gemini") && q.IsCurrent(now))
            .DistinctBy(q => q.Provider)
            .Select(q => Row(q, now)).ToList();
        var count = _turns.Count(t => t.Status == "running");
        var notice = _finished.Count > 0;
        Compact.Visibility = _expanded ? Visibility.Collapsed : Visibility.Visible;
        Details.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
        Summary.ItemsSource = brief;
        Summary.Visibility = notice || brief.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SummaryHint.Visibility = Summary.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        SummaryHint.Text = notice ? DescribeEnd(_finished) : count == 0 ? "周额度待更新" : "AI 任务";
        Running.Visibility = notice || count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Running.Text = $"{count} 项运行中";
        Pulse.Visibility = notice ? Visibility.Collapsed : Visibility.Visible;
        Outcome.Visibility = notice ? Visibility.Visible : Visibility.Collapsed;
        bool failed = _finished.Any(t => t.Status == "failed");
        bool success = _finished.All(t => t.Status == "completed");
        Outcome.Text = failed ? "\uE783" : success ? "\uE73E" : "\uE946";
        Outcome.Foreground = failed ? Brushes.Salmon : success ? (Brush)FindResource("Mint") : Brushes.LightSteelBlue;
        Pin.Content = _config.IslandOnTop ? "\uE77A" : "\uE718";
        Pin.Foreground = _config.IslandOnTop ? (Brush)FindResource("Mint") : Brushes.White;
        Pin.ToolTip = _config.IslandOnTop ? "取消置顶，仅桌面显示" : "始终置顶，全屏时隐藏";
        Alerts.Content = _config.NotifyAiFinished ? "结束提醒  开" : "结束提醒  关";
        SyncTime.Text = _quota.Count > 0 ? $"最近采样  {_quota.Max(q => q.SampledAt).ToLocalTime():HH:mm}" : "";
        QuotaRows.ItemsSource = _quota.Select(q => Row(q, now)).ToList();
        NoQuota.Visibility = _quota.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Tasks.ItemsSource = _turns.Take(3).ToList();
        NoTasks.Visibility = _turns.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderMusic(now);
    }

    private void Toggle_Click(object sender, RoutedEventArgs e) => Expand(!_expanded);

    private void Orca_Click(object sender, RoutedEventArgs e)
    {
        Expand(false);
        ConversationsWidget.OpenOrca();
    }

    private void Expand(bool expanded)
    {
        _leave.Stop();
        _expanded = expanded;
        _finished.Clear();
        Render(DateTimeOffset.Now);
        ApplyLayer();
        if (expanded) _nextTasks = _nextQuota = default;
        if (!SystemParameters.ClientAreaAnimation) return;

        var scale = new ScaleTransform();
        Surface.RenderTransform = scale;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(expanded ? 215 : 155);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(expanded ? .77 : 1.08, 1, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(expanded ? .72 : 1.06, 1, duration) { EasingFunction = ease });
        Surface.BeginAnimation(OpacityProperty, new DoubleAnimation(.55, 1, duration));
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        _config.IslandOnTop = !_config.IslandOnTop;
        SaveSettings();
    }

    private void Alerts_Click(object sender, RoutedEventArgs e)
    {
        _config.NotifyAiFinished = !_config.NotifyAiFinished;
        SaveSettings();
    }

    internal void SaveSettings()
    {
        if (!_config.Save(forceOverwriteAfterLoadFailure: true))
            MessageBox.Show("设置本次生效，无法写入清桌配置文件。", "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (!_config.NotifyAiFinished) _finished.Clear();
        Enable(_config.ShowIsland);
        Render(DateTimeOffset.Now);
        if (_enabled) ApplyLayer();
    }
}
