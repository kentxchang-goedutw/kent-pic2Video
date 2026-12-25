using System.ComponentModel;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace Pic2Video;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>項目欄位少，任何變動都通知全部屬性更新。</summary>
    protected void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}

public class MediaItem : Observable
{
    public const string Bottom = "下方", Center = "畫面中央";
    const int DefaultDuration = 5;
    static readonly SemaphoreSlim ThumbnailSlots = new(3);

    public static string[] Positions { get; } = [Bottom, Center];

    int baseDuration, seq, subtitleSize = 70;
    bool transition, subtitleEnabled;
    string subtitle = "", subtitlePos = Bottom;
    string? audioPath;

    public MediaItem(string path, int? duration = null, double trimStart = 0, double? trimEnd = null)
    {
        FilePath = path;
        IsVideo = Media.IsVideo(path);
        baseDuration = duration ?? DefaultDuration;
        if (IsVideo)
        {
            TrimStart = trimStart;
            TrimEnd = trimEnd ?? Media.Duration(path) ?? baseDuration;
            baseDuration = Media.CeilSeconds(TrimEnd - TrimStart);
        }
        else
        {
            TrimEnd = trimEnd ?? baseDuration;
        }
        LoadThumbnail();
    }

    public string FilePath { get; }
    public bool IsVideo { get; }
    public ImageSource? Thumbnail { get; private set; }
    public string FileName => Path.GetFileName(FilePath);
    public double TrimStart { get; private set; }
    public double TrimEnd { get; private set; }
    public string TrimText => $"裁切：{Media.FormatTime(TrimStart)} ～ {Media.FormatTime(TrimEnd)}";

    public int Seq { get => seq; set { seq = value; Changed(); } }

    public int BaseDuration { get => baseDuration; set { baseDuration = Math.Max(1, value); Changed(); } }

    /// <summary>啟用轉場時，每個素材多 1 秒供畫面重疊。</summary>
    public bool Transition { get => transition; set { transition = value; Changed(); } }

    public int Duration { get => baseDuration + (transition ? 1 : 0); set => BaseDuration = value - (transition ? 1 : 0); }

    public bool CanEditDuration => !IsVideo && audioPath == null;

    public bool SubtitleEnabled { get => subtitleEnabled; set { subtitleEnabled = value; Changed(); } }
    public string Subtitle { get => subtitle; set => subtitle = value; }
    public string SubtitlePos { get => subtitlePos; set { subtitlePos = value; Changed(); } }
    public int SubtitleSize { get => subtitleSize; set { subtitleSize = value; Changed(); } }

    public string? AudioPath { get => audioPath; set { audioPath = value; Changed(); } }
    public string AudioName => Path.GetFileName(audioPath) ?? "";
    public bool HasAudio => audioPath != null;
    public string AudioButtonText => IsVideo ? "影片不支援" : HasAudio ? "移除音訊" : "上傳音訊";
    public bool ShowSubtitleEdit => !HasAudio && subtitleEnabled;
    public bool ShowSubtitleOptions => HasAudio || subtitleEnabled;

    /// <summary>有專屬音訊時，字幕使用音訊檔名。</summary>
    public string EffectiveSubtitle => HasAudio ? Path.GetFileNameWithoutExtension(audioPath)! : subtitle.Trim();

    public void SetTrim(double start, double end)
    {
        (TrimStart, TrimEnd) = (start, end);
        BaseDuration = Media.CeilSeconds(end - start);
        LoadThumbnail();
    }

    /// <summary>背景載入縮圖；影片取裁切起點的畫面，讀不到時保留佔位圖示。</summary>
    async void LoadThumbnail()
    {
        await ThumbnailSlots.WaitAsync();
        try
        {
            Thumbnail = await Media.FrameAsync(FilePath, TrimStart, 160);
            Changed();
        }
        catch (Exception e) when (e is FFmpegException or IOException or NotSupportedException) { }
        finally
        {
            ThumbnailSlots.Release();
        }
    }
}

public class MusicItem : Observable
{
    int start, end;

    public MusicItem(string path)
    {
        FilePath = path;
        TotalSeconds = Media.CeilSeconds(Media.Duration(path) ?? 0);
        end = TotalSeconds;
    }

    public string FilePath { get; }
    public string FileName => Path.GetFileName(FilePath);
    public int TotalSeconds { get; }
    public int MaxStart => TotalSeconds - 1;
    public int MinEnd => start + 1;
    public string TotalText => $"總長：{TotalSeconds} 秒";

    public int Start
    {
        get => start;
        set { start = Math.Clamp(value, 0, MaxStart); end = Math.Max(end, MinEnd); Changed(); }
    }

    public int End { get => end; set { end = Math.Clamp(value, MinEnd, TotalSeconds); Changed(); } }
}

/// <summary>專案檔格式，與 V5 的 .json 相容。</summary>
public class Project
{
    public List<ImageEntry> Images { get; set; } = [];
    public List<MusicEntry> Music { get; set; } = [];
    public SettingsEntry Settings { get; set; } = new();

    public class ImageEntry
    {
        public string FilePath { get; set; } = "";
        public int Duration { get; set; }
        public string? ImageAudioPath { get; set; }
        public int? BaseDuration { get; set; }
        public string? ManualSubtitle { get; set; }
        public double TrimStart { get; set; }
        public double? TrimEnd { get; set; }
        public string SubtitlePos { get; set; } = MediaItem.Bottom;
        public int SubtitleSize { get; set; } = 70;
    }

    public class MusicEntry
    {
        public string MusicPath { get; set; } = "";
        public int Start { get; set; }
        public int? End { get; set; }
    }

    public class SettingsEntry
    {
        public string Ratio { get; set; } = "16:9";
        public string Resolution { get; set; } = "480P";
        public int Volume { get; set; } = 100;
        public string Transition { get; set; } = "無轉場";
        public bool VideoTransition { get; set; } = true;
        public bool SubBox { get; set; }
        public string SubBoxColor { get; set; } = "黑色";
        public int SubBoxOpacity { get; set; } = 50;
        // 以下為 V6 新增，V5 專案檔沒有這些欄位
        public bool ImagePan { get; set; }
        public int MusicFadeIn { get; set; }
        public int MusicFadeOut { get; set; }
        public bool? SubtitleEnabled { get; set; }
        public string? SubtitleColor { get; set; }
        public string? SubtitlePos { get; set; }
        public int? SubtitleSize { get; set; }
    }

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = true,
    };

    public static Project Load(string path) =>
        JsonSerializer.Deserialize<Project>(File.ReadAllText(path), Options) ?? throw new InvalidDataException("專案檔內容是空的。");

    public string ToJson() => JsonSerializer.Serialize(this, Options);
}
