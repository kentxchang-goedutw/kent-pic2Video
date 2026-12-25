using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Pic2Video;

/// <summary>影片剪輯：抽幀預覽、裁切起點/終點、分割成兩段。滑桿單位為 0.1 秒。</summary>
public partial class VideoEditWindow
{
    readonly string path;
    readonly double total;
    readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    CancellationTokenSource? extracting;
    PreviewPlayerWindow? player;

    public double TrimStart { get; private set; }
    public double TrimEnd { get; private set; }
    public double? SplitTime { get; private set; }

    public VideoEditWindow(MediaItem item)
    {
        InitializeComponent();
        Native.TintTitleBar(this);
        path = item.FilePath;
        total = Media.Duration(path) ?? 1;
        TrimStart = item.TrimStart;
        TrimEnd = Math.Min(item.TrimEnd, total);
        Title = $"影片剪輯 — {item.FileName}";
        TotalText.Text = $"總長：{Media.FormatTime(total)}";

        foreach (var (slider, box, value) in new[]
        {
            (SeekSlider, SeekBox, TrimStart), (StartSlider, StartBox, TrimStart),
            (EndSlider, EndBox, TrimEnd), (SplitSlider, SplitBox, (TrimStart + TrimEnd) / 2),
        })
        {
            slider.Maximum = Math.Max(1, Tenths(total));
            slider.Value = Tenths(value);
            slider.ValueChanged += (_, _) => ShowTime(slider, box);
            ShowTime(slider, box);
            box.Tag = slider;
        }
        PreviewText.Text = $"預覽：{SeekBox.Text}";

        SeekSlider.ValueChanged += (_, _) =>
        {
            PreviewText.Text = $"預覽：{SeekBox.Text}";
            debounce.Stop();
            debounce.Start();
        };
        StartSlider.ValueChanged += (_, _) =>
        {
            var limit = Math.Max(0, EndSlider.Value - 1);
            if (StartSlider.Value > limit) StartSlider.Value = limit; // 起點不可超過終點
            else TrimStart = StartSlider.Value / 10;
        };
        EndSlider.ValueChanged += (_, _) =>
        {
            var limit = Math.Min(EndSlider.Maximum, StartSlider.Value + 1);
            if (EndSlider.Value < limit) EndSlider.Value = limit;
            // 拉到最右邊代表影片真正的結尾
            else TrimEnd = EndSlider.Value == EndSlider.Maximum ? total : EndSlider.Value / 10;
        };
        debounce.Tick += (_, _) => ShowFrame();
        Loaded += (_, _) => ShowFrame();
        Closed += (_, _) =>
        {
            debounce.Stop();
            extracting?.Cancel();
            player?.Close();
        };
    }

    static double Tenths(double seconds) => Math.Floor(seconds * 10 + 1e-6);

    static void ShowTime(Slider slider, TextBox box) => box.Text = Media.FormatTime(slider.Value / 10);

    double Preview => SeekSlider.Value / 10;

    async void ShowFrame()
    {
        debounce.Stop();
        extracting?.Cancel();
        var current = extracting = new CancellationTokenSource();
        try
        {
            // 最後一刻可能已沒有畫面，稍微往前取
            var at = Math.Max(0, Math.Min(Preview, total - 0.1));
            var image = await Media.FrameAsync(path, at, 630, current.Token);
            if (!current.IsCancellationRequested) Frame.Source = image;
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is FFmpegException or IOException or NotSupportedException)
        {
            Frame.Source = null;
            FrameText.Text = "抽幀失敗";
        }
    }

    void OnTimeLostFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitTime((TextBox)sender);

    void OnTimeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) CommitTime((TextBox)sender);
    }

    /// <summary>套用手動輸入的時間；格式錯誤則還原。</summary>
    void CommitTime(TextBox box)
    {
        var slider = (Slider)box.Tag;
        if (Media.ParseTime(box.Text) is { } t) slider.Value = Tenths(Math.Min(t, total));
        ShowTime(slider, box);
    }

    void OnStartToPreview(object sender, RoutedEventArgs e) => StartSlider.Value = SeekSlider.Value;
    void OnEndToPreview(object sender, RoutedEventArgs e) => EndSlider.Value = SeekSlider.Value;
    void OnSplitToPreview(object sender, RoutedEventArgs e) => SplitSlider.Value = SeekSlider.Value;

    void OnPlay(object sender, RoutedEventArgs e)
    {
        if (player == null)
        {
            player = new PreviewPlayerWindow(path, total) { Owner = this };
            player.SetStart += t => StartSlider.Value = Tenths(t);
            player.SetEnd += t => EndSlider.Value = Tenths(t);
            player.Closed += (_, _) => player = null;
            player.Show();
        }
        player.Activate();
        player.PlayRange(TrimStart, TrimEnd, Preview);
    }

    void OnSplit(object sender, RoutedEventArgs e)
    {
        var t = SplitSlider.Value / 10;
        if (t < TrimStart + 0.5 || t > TrimEnd - 0.5)
        {
            MessageDialog.Show(this, "分割失敗", "分割點必須在裁切區間內，且距頭尾至少需要 0.5 秒，請重新選擇。");
            return;
        }
        SplitTime = t;
        DialogResult = true;
    }

    void OnApply(object sender, RoutedEventArgs e) => DialogResult = true;
}
