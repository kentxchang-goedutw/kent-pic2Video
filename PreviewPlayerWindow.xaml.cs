using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Pic2Video;

/// <summary>帶時間軸的播放控制視窗；畫面由無邊框的 ffplay 播放並貼合在本視窗上方。</summary>
public partial class PreviewPlayerWindow
{
    const int VideoWidth = 640, VideoHeight = 360;

    readonly string path;
    readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromMilliseconds(100) };
    readonly DispatcherTimer follow = new() { Interval = TimeSpan.FromMilliseconds(15) };
    readonly Stopwatch clock = new();
    Process? process;
    string windowTitle = "";
    double start, end, playedFrom, position;
    bool dragging, showing;

    public event Action<double>? SetStart, SetEnd;

    public PreviewPlayerWindow(string path, double total)
    {
        InitializeComponent();
        Native.TintTitleBar(this);
        this.path = path;
        Title = $"▶ 預覽播放 — {Path.GetFileName(path)}";
        TotalText.Text = Media.FormatTime(total);
        Timeline.Maximum = Math.Max(1, Math.Floor(total * 10));
        Timeline.AddHandler(PreviewMouseLeftButtonDownEvent, new RoutedEventHandler((_, _) => dragging = true), true);
        Timeline.AddHandler(PreviewMouseLeftButtonUpEvent, new RoutedEventHandler((_, _) => Seek()), true);
        Timeline.ValueChanged += (_, _) =>
        {
            CurrentText.Text = Media.FormatTime(Timeline.Value / 10);
            // 鍵盤操作立即跳轉；滑鼠拖曳則等放開後才跳轉
            if (!showing && Mouse.LeftButton == MouseButtonState.Released) Play(Timeline.Value / 10);
        };
        tick.Tick += (_, _) => OnTick();
        follow.Tick += (_, _) => FollowWindow();
        // 上方預留影片畫面的空間（需等置中定位完成後才調整）
        ContentRendered += (_, _) => Top = Math.Max(Top, SystemParameters.WorkArea.Top + VideoHeight);
        Closed += (_, _) => Halt();
    }

    public void PlayRange(double from, double to, double at)
    {
        (start, end) = (from, to);
        Progress.Maximum = end - start;
        Play(at);
    }

    void Play(double from)
    {
        Halt();
        from = Math.Max(start, Math.Min(from, end - 0.1));
        windowTitle = $"Pic2Video_{Guid.NewGuid():N}";
        process = Media.Play("-noborder", "-ss", Media.Num(from), "-t", Media.Num(end - from),
            "-x", $"{VideoWidth}", "-y", $"{VideoHeight}", "-window_title", windowTitle, "-autoexit", path);
        playedFrom = from;
        clock.Restart();
        ShowPosition(from);
        tick.Start();
        follow.Start();
        SetButtons(playing: true, canStop: true);
    }

    void Halt()
    {
        tick.Stop();
        follow.Stop();
        Media.Kill(process);
        process = null;
    }

    void SetButtons(bool playing, bool canStop) =>
        (PlayButton.IsEnabled, PauseButton.IsEnabled, StopButton.IsEnabled) = (!playing, playing, canStop);

    void ShowPosition(double seconds)
    {
        position = seconds;
        Progress.Value = seconds - start;
        if (dragging) return;
        showing = true;
        Timeline.Value = Math.Floor(seconds * 10 + 1e-6);
        showing = false;
        CurrentText.Text = Media.FormatTime(seconds);
    }

    void OnTick()
    {
        if (process!.HasExited)
        {
            Halt();
            ShowPosition(end);
            SetButtons(playing: false, canStop: true);
        }
        else ShowPosition(Math.Min(playedFrom + clock.Elapsed.TotalSeconds, end));
    }

    /// <summary>把 ffplay 視窗固定在控制視窗正上方（螢幕像素座標）。</summary>
    void FollowWindow()
    {
        const uint noActivate = 0x10, showWindow = 0x40;
        const nint topmost = -1;
        var video = Native.FindWindowW(null, windowTitle);
        if (video == 0 || !Native.GetWindowRect(new WindowInteropHelper(this).Handle, out var rect)) return;
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int w = (int)(VideoWidth * scale), h = (int)(VideoHeight * scale);
        Native.SetWindowPos(video, topmost, rect.Left + (rect.Right - rect.Left - w) / 2, rect.Top - h, w, h, noActivate | showWindow);
    }

    void Seek()
    {
        if (!dragging) return;
        dragging = false;
        Play(Timeline.Value / 10);
    }

    void OnPlay(object sender, RoutedEventArgs e) => Play(position >= end - 0.1 ? start : position);

    void OnPause(object sender, RoutedEventArgs e)
    {
        Halt();
        SetButtons(playing: false, canStop: true);
    }

    void OnStop(object sender, RoutedEventArgs e)
    {
        Halt();
        ShowPosition(start);
        SetButtons(playing: false, canStop: false);
    }

    void OnSetStart(object sender, RoutedEventArgs e) => Set(SetStart, "起點");
    void OnSetEnd(object sender, RoutedEventArgs e) => Set(SetEnd, "終點");

    void Set(Action<double>? action, string name)
    {
        var at = position;
        action?.Invoke(at);
        MessageDialog.Show(this, "已設定", $"已將 {Media.FormatTime(at)} 設為{name}。");
    }

    void OnClose(object sender, RoutedEventArgs e) => Close();
}
