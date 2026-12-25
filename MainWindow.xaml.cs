using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace Pic2Video;

public partial class MainWindow
{
    const string NoTransition = "無轉場", OriginalResolution = "原始解析度", OriginalRatio = "原始比例", Wide = "16:9", Standard = "4:3", Tall = "9:16";
    const string AudioFilter = "音訊檔|*.mp3;*.wav;*.ogg";

    static readonly Dictionary<string, string> FontColors = new()
    {
        ["白色"] = "white", ["黃色"] = "yellow", ["淡綠色"] = "lightgreen", ["粉紅色"] = "pink",
    };
    static readonly Dictionary<string, string> BoxColors = new()
    {
        ["黑色"] = "black", ["藍色"] = "blue", ["深灰色"] = "darkgray", ["紅色"] = "red",
    };
    static readonly Dictionary<string, string?> Transitions = new()
    {
        [NoTransition] = null, ["重疊混合轉場"] = "fade", ["向左滑入轉場"] = "slideleft", ["擦除左側轉場"] = "wipeleft",
        ["圓形展開轉場"] = "circleopen", ["像素化轉場"] = "pixelize", ["黑色淡出"] = "fadeblack", ["白色淡出"] = "fadewhite",
        ["向上滑入"] = "slideup", ["向下滑入"] = "slidedown", ["擦除右側"] = "wiperight",
    };
    static readonly Dictionary<string, ((int W, int H) Wide, (int W, int H) Standard)> Resolutions = new()
    {
        ["480P"] = ((854, 480), (640, 480)), ["720P"] = ((1280, 720), (960, 720)), ["1080P"] = ((1920, 1080), (1440, 1080)),
        ["2K"] = ((2560, 1440), (2048, 1536)), ["4K"] = ((3840, 2160), (2560, 1920)),
    };

    readonly ObservableCollection<MediaItem> media = [];
    readonly ObservableCollection<MusicItem> music = [];
    Process? musicPlayer;
    bool loading;
    string savedProject = "";
    string outputPath = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "output_video.mp4");

    public MainWindow()
    {
        InitializeComponent();
        Native.TintTitleBar(this);
        Title = App.Title;
        FontColorBox.ItemsSource = FontColors.Keys;
        BoxColorBox.ItemsSource = BoxColors.Keys;
        ResolutionBox.ItemsSource = new[] { OriginalResolution }.Concat(Resolutions.Keys);
        TransitionBox.ItemsSource = Transitions.Keys;
        MediaList.ItemsSource = media;
        MusicList.ItemsSource = music;
        _ = new ListReorder(MediaList);
        _ = new ListReorder(MusicList);
        media.CollectionChanged += (_, _) =>
        {
            for (var i = 0; i < media.Count; i++) media[i].Seq = i + 1;
            MediaHint.Visibility = media.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        };
        music.CollectionChanged += (_, _) => MusicHint.Visibility = music.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SubtitlePosBox.SelectionChanged += OnSubtitlePosChanged;
        FontSizeBox.ValueChanged += (_, _) => ApplyFontSize();
        Closed += (_, _) => StopMusic();
    }

    /// <summary>目前轉場的 ffmpeg xfade 名稱，無轉場為 null。</summary>
    string? XfadeEffect => Transitions[(string)TransitionBox.SelectedItem];

    string Ratio => Ratio169.IsChecked == true ? Wide : Ratio43.IsChecked == true ? Standard : Ratio916.IsChecked == true ? Tall : OriginalRatio;

    /// <summary>依比例與解析度決定輸出尺寸；source 為第一個素材的尺寸，解析度名稱代表短邊像素。</summary>
    public static (int W, int H) OutputSize((int W, int H)? source, string ratio, string resolution)
    {
        var (w, h) = source ?? (1280, 720);
        if (Resolutions.TryGetValue(resolution, out var size))
        {
            if (ratio == Wide) return size.Wide;
            if (ratio == Standard) return size.Standard;
            if (ratio == Tall) return (size.Wide.H, size.Wide.W);
        }
        else if (ratio == OriginalRatio) return (w, h);

        double shortSide = size.Wide.H > 0 ? size.Wide.H : Math.Min(w, h);
        var aspect = ratio switch { Wide => 16 / 9.0, Standard => 4 / 3.0, Tall => 9 / 16.0, _ => (double)w / h };
        static int Even(double v) => (int)Math.Round(v / 2) * 2;
        return aspect >= 1 ? (Even(shortSide * aspect), Even(shortSide)) : (Even(shortSide), Even(shortSide / aspect));
    }

    // ── 素材清單 ─────────────────────────────────────────────

    /// <summary>套用目前的全域設定（轉場、字幕開關）後加入清單。</summary>
    void AddMedia(MediaItem item, int index)
    {
        item.Transition = XfadeEffect != null;
        item.SubtitleEnabled = SubtitleOn.IsChecked == true;
        media.Insert(index, item);
    }

    void OnImportMedia(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "選擇圖片/影片", Multiselect = true, Filter = "圖片/影片|*.png;*.jpg;*.jpeg;*.bmp;*.mp4;*.avi;*.mov;*.mkv" };
        if (dialog.ShowDialog(this) == true) ImportMedia(dialog.FileNames);
    }

    public void ImportMedia(IEnumerable<string> paths) => Busy(() =>
    {
        foreach (var path in paths)
        {
            AddMedia(new MediaItem(path) { SubtitlePos = (string)SubtitlePosBox.SelectedItem, SubtitleSize = FontSizeBox.Value }, media.Count);
        }
    });

    /// <summary>讀取媒體資訊期間顯示等待游標。</summary>
    static void Busy(Action action)
    {
        Mouse.OverrideCursor = Cursors.Wait;
        try { action(); }
        finally { Mouse.OverrideCursor = null; }
    }

    static T ItemOf<T>(object sender) => (T)((FrameworkElement)sender).DataContext;

    void OnRemoveMedia(object sender, RoutedEventArgs e) => media.Remove(ItemOf<MediaItem>(sender));

    void OnSetAllDurations(object sender, RoutedEventArgs e)
    {
        foreach (var item in media.Where(m => m.CanEditDuration)) item.BaseDuration = AllDuration.Value;
    }

    void OnToggleAudio(object sender, RoutedEventArgs e)
    {
        var item = ItemOf<MediaItem>(sender);
        if (item.HasAudio)
        {
            item.AudioPath = null;
            return;
        }
        var dialog = new OpenFileDialog { Title = "選擇圖片專屬音訊檔", Filter = AudioFilter };
        if (dialog.ShowDialog(this) != true) return;
        if (Media.Duration(dialog.FileName) is not { } seconds)
        {
            MessageDialog.Show(this, "錯誤", "無法取得音訊長度！");
            return;
        }
        item.AudioPath = dialog.FileName;
        item.BaseDuration = Media.CeilSeconds(seconds);
    }

    void OnTransitionChanged(object sender, SelectionChangedEventArgs e)
    {
        foreach (var item in media) item.Transition = XfadeEffect != null;
    }

    // ── 影片剪輯 ─────────────────────────────────────────────

    void OnMediaDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || ListReorder.ItemAt(MediaList, e.OriginalSource) is not MediaItem { IsVideo: true } item) return;
        var dialog = new VideoEditWindow(item) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (dialog.SplitTime is not { } split)
        {
            item.SetTrim(dialog.TrimStart, dialog.TrimEnd);
            return;
        }
        SplitMedia(item, dialog.TrimStart, split, dialog.TrimEnd);
        MessageDialog.Show(this, "分割完成", $"影片已在 {Media.FormatTime(split)} 處分割為兩段標記！\n（兩段皆指向原檔，僅調整裁切起點與終點）");
    }

    public void SplitMedia(MediaItem item, double start, double split, double end)
    {
        var index = media.IndexOf(item);
        media.RemoveAt(index);
        foreach (var (from, to) in new[] { (start, split), (split, end) })
        {
            AddMedia(new MediaItem(item.FilePath, trimStart: from, trimEnd: to)
            {
                Subtitle = item.Subtitle, SubtitlePos = item.SubtitlePos, SubtitleSize = item.SubtitleSize,
            }, index++);
        }
    }

    // ── 背景音樂 ─────────────────────────────────────────────

    void OnImportMusic(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "選擇背景音樂檔", Multiselect = true, Filter = AudioFilter };
        if (dialog.ShowDialog(this) == true) ImportMusic(dialog.FileNames);
    }

    public void ImportMusic(IEnumerable<string> paths) => Busy(() =>
    {
        foreach (var path in paths) music.Add(new MusicItem(path));
    });

    void OnRemoveMusic(object sender, RoutedEventArgs e)
    {
        StopMusic();
        music.Remove(ItemOf<MusicItem>(sender));
    }

    void OnPreviewMusic(object sender, RoutedEventArgs e)
    {
        StopMusic();
        var item = ItemOf<MusicItem>(sender);
        musicPlayer = Media.Play("-nodisp", "-autoexit", "-vn", "-ss", $"{item.Start}", "-t", $"{item.End - item.Start}", item.FilePath);
    }

    void OnStopMusic(object sender, RoutedEventArgs e) => StopMusic();

    void StopMusic()
    {
        Media.Kill(musicPlayer);
        musicPlayer = null;
    }

    // ── 字幕（一次套用到全部素材） ───────────────────────────

    void OnSubtitleToggled(object sender, RoutedEventArgs e)
    {
        foreach (var item in media) item.SubtitleEnabled = SubtitleOn.IsChecked == true;
    }

    void OnSubtitlePosChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loading) return;
        var position = (string)SubtitlePosBox.SelectedItem;
        foreach (var item in media) item.SubtitlePos = position;
        FontSizeBox.Value = position == MediaItem.Center ? 200 : 70;
        ApplyFontSize();
    }

    void ApplyFontSize()
    {
        if (loading) return;
        foreach (var item in media) item.SubtitleSize = FontSizeBox.Value;
    }

    void OnHelp(object sender, RoutedEventArgs e)
    {
        // 說明視窗可與主畫面同時操作，只開一個
        if (OwnedWindows.OfType<HelpWindow>().FirstOrDefault() is { } help) help.Activate();
        else new HelpWindow { Owner = this }.Show();
    }

    // ── 專案檔 ───────────────────────────────────────────────

    void OnNew(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        StopMusic();
        media.Clear();
        music.Clear();
        AllDuration.Value = 7;
        Volume.Value = 100;
        FadeIn.Value = 1;
        FadeOut.Value = 2;
        Ratio169.IsChecked = true;
        ResolutionBox.SelectedItem = "480P";
        TransitionBox.SelectedItem = NoTransition;
    }

    void OnSave(object sender, RoutedEventArgs e) => Save();

    /// <returns>是否已成功存檔。</returns>
    bool Save()
    {
        var dialog = new SaveFileDialog { Title = "另存新檔", Filter = "專案檔|*.json", DefaultExt = ".json" };
        if (dialog.ShowDialog(this) != true) return false;
        try
        {
            SaveProject(dialog.FileName);
            MessageDialog.Show(this, "存檔完成", $"專案已儲存至 {dialog.FileName}");
            return true;
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "存檔錯誤", ex.Message);
            return false;
        }
    }

    public void SaveProject(string path)
    {
        var json = CurrentProject().ToJson();
        File.WriteAllText(path, json);
        savedProject = json;
    }

    /// <summary>有未存檔的內容時先詢問；回傳 false 表示使用者取消動作。</summary>
    bool ConfirmDiscard()
    {
        Keyboard.ClearFocus(); // 讓輸入到一半的數字先生效
        if (media.Count + music.Count == 0 || CurrentProject().ToJson() == savedProject) return true;
        return MessageDialog.AskSave(this, "目前的專案有尚未存檔的變更，要先存檔嗎？") switch { true => Save(), false => true, null => false };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = !ConfirmDiscard();
        base.OnClosing(e);
    }

    Project CurrentProject() => new()
    {
        Images = [.. media.Select(m => new Project.ImageEntry
        {
            FilePath = m.FilePath, Duration = m.Duration, BaseDuration = m.BaseDuration, ImageAudioPath = m.AudioPath,
            ManualSubtitle = m.Subtitle, TrimStart = m.TrimStart, TrimEnd = m.TrimEnd, SubtitlePos = m.SubtitlePos, SubtitleSize = m.SubtitleSize,
        })],
        Music = [.. music.Select(m => new Project.MusicEntry { MusicPath = m.FilePath, Start = m.Start, End = m.End })],
        Settings = new()
        {
            Ratio = Ratio,
            Resolution = (string)ResolutionBox.SelectedItem,
            Volume = (int)Volume.Value,
            MusicFadeIn = FadeIn.Value,
            MusicFadeOut = FadeOut.Value,
            Transition = (string)TransitionBox.SelectedItem,
            VideoTransition = VideoTransition.IsChecked == true,
            ImagePan = ImagePan.IsChecked == true,
            SubBox = BoxOn.IsChecked == true,
            SubBoxColor = (string)BoxColorBox.SelectedItem,
            SubBoxOpacity = BoxOpacity.Value,
            SubtitleEnabled = SubtitleOn.IsChecked == true,
            SubtitleColor = (string)FontColorBox.SelectedItem,
            SubtitlePos = (string)SubtitlePosBox.SelectedItem,
            SubtitleSize = FontSizeBox.Value,
        },
    };

    void OnOpen(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        var dialog = new OpenFileDialog { Title = "開啟舊檔", Filter = "專案檔|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            Busy(() => OpenProject(dialog.FileName));
            MessageDialog.Show(this, "開檔完成", $"專案已載入 {dialog.FileName}");
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "開檔錯誤", ex.Message);
        }
    }

    public void OpenProject(string path)
    {
        var project = Project.Load(path);
        StopMusic();
        media.Clear();
        music.Clear();
        loading = true; // 還原全域字幕設定時，不要覆寫個別素材的設定
        try { ApplySettings(project.Settings); }
        finally { loading = false; }

        foreach (var entry in project.Images)
        {
            // duration 含轉場多出的 1 秒，換算回素材本身的秒數
            var seconds = entry.Duration > 0 ? Math.Max(1, entry.Duration - (XfadeEffect != null ? 1 : 0)) : entry.BaseDuration;
            AddMedia(new MediaItem(entry.FilePath, seconds, entry.TrimStart, entry.TrimEnd)
            {
                AudioPath = string.IsNullOrEmpty(entry.ImageAudioPath) ? null : entry.ImageAudioPath,
                Subtitle = entry.ManualSubtitle ?? "", SubtitlePos = entry.SubtitlePos, SubtitleSize = entry.SubtitleSize,
            }, media.Count);
        }
        foreach (var entry in project.Music)
        {
            var item = new MusicItem(entry.MusicPath) { Start = entry.Start };
            item.End = entry.End ?? item.TotalSeconds;
            music.Add(item);
        }
        savedProject = CurrentProject().ToJson();
    }

    void ApplySettings(Project.SettingsEntry s)
    {
        static void Select(ComboBox box, string? value)
        {
            if (value != null && box.Items.Contains(value)) box.SelectedItem = value;
        }

        (s.Ratio switch { Wide => Ratio169, Tall => Ratio916, OriginalRatio => RatioOriginal, _ => Ratio43 }).IsChecked = true;
        Select(ResolutionBox, s.Resolution);
        Volume.Value = s.Volume;
        FadeIn.Value = s.MusicFadeIn;
        FadeOut.Value = s.MusicFadeOut;
        Select(TransitionBox, s.Transition);
        VideoTransition.IsChecked = s.VideoTransition;
        ImagePan.IsChecked = s.ImagePan;
        BoxOn.IsChecked = s.SubBox;
        Select(BoxColorBox, s.SubBoxColor);
        BoxOpacity.Value = s.SubBoxOpacity;
        SubtitleOn.IsChecked = s.SubtitleEnabled ?? SubtitleOn.IsChecked;
        Select(FontColorBox, s.SubtitleColor);
        Select(SubtitlePosBox, s.SubtitlePos);
        FontSizeBox.Value = s.SubtitleSize ?? FontSizeBox.Value;
    }

    // ── 匯出 ─────────────────────────────────────────────────

    async void OnExport(object sender, RoutedEventArgs e)
    {
        if (media.Count == 0)
        {
            MessageDialog.Show(this, "警告", "請先匯入至少一個圖片/影片。");
            return;
        }
        StopMusic();

        var dialog = new SaveFileDialog
        {
            Title = "匯出影片", Filter = "MP4 影片|*.mp4", DefaultExt = ".mp4",
            InitialDirectory = Path.GetDirectoryName(outputPath), FileName = Path.GetFileName(outputPath),
        };
        if (dialog.ShowDialog(this) != true) return;
        if (media.Select(m => m.FilePath).Any(p => string.Equals(Path.GetFullPath(p), dialog.FileName, StringComparison.OrdinalIgnoreCase)))
        {
            MessageDialog.Show(this, "警告", "輸出檔不能與清單中的素材相同，請改用其他檔名。");
            return;
        }
        var output = outputPath = dialog.FileName;

        var first = Media.Dimensions(media[0].FilePath);
        var (width, height) = OutputSize(first, Ratio, (string)ResolutionBox.SelectedItem);
        var ratio = Ratio != OriginalRatio ? Ratio : first is { } r ? $"原始 ({r.W}:{r.H})" : "原始 (未知，改用 16:9)";
        var job = new ExportJob(
            [.. media.Select(m => new ExportItem(m.FilePath, m.IsVideo, m.Duration, m.TrimStart, m.TrimEnd, m.AudioPath,
                m.EffectiveSubtitle, m.SubtitlePos == MediaItem.Center, m.SubtitleSize))],
            [.. music.Select(m => new ExportMusic(m.FilePath, m.Start, m.End))],
            width, height, SubtitleOn.IsChecked == true, FontColors[(string)FontColorBox.SelectedItem],
            BoxOn.IsChecked == true, BoxColors[(string)BoxColorBox.SelectedItem], BoxOpacity.Value / 100.0,
            XfadeEffect, VideoTransition.IsChecked == true, ImagePan.IsChecked == true, Volume.Value / 100, FadeIn.Value, FadeOut.Value, output);
        try
        {
            await ProgressWindow.Run(this, (progress, ct) => Exporter.RunAsync(job, progress, ct));
        }
        catch (OperationCanceledException)
        {
            MessageDialog.Show(this, "取消", "影片匯出已取消。");
            return;
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "匯出失敗", ex.Message);
            return;
        }

        var details = string.Join('\n', media.Select(m => $"{m.FileName}：{m.Duration}秒"
            + (m.IsVideo ? $" [裁切 {Media.FormatTime(m.TrimStart)}～{Media.FormatTime(m.TrimEnd)}]" : "")));
        var songs = music.Count == 0 ? "(無背景音樂)" : "背景音樂：\n" + string.Join('\n', music.Select(m => m.FileName));
        MessageDialog.Show(this, "匯出完成",
            $"影片已成功輸出！\n\n檔案路徑：{output}\n輸出比例：{ratio}\n解析度：{width}x{height}\n"
            + $"總影片時長：{Media.Duration(output):0.0} 秒\n\n圖片/影片細節：\n{details}\n\n{songs}",
            ("播放影片", () => OpenWithShell(output)),
            ("開啟資料夾", () => OpenWithShell(Path.GetDirectoryName(output)!)));
    }

    static void OpenWithShell(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { MessageDialog.Show(null, "錯誤", $"無法開啟：{ex.Message}"); }
    }
}
