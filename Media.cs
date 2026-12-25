using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace Pic2Video;

public class FFmpegException(string message) : Exception(message);

/// <summary>內嵌的 ffmpeg 與字型：首次啟動時解壓到 LocalAppData，之後直接沿用。</summary>
public static class Payload
{
    public static string Dir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pic2Video", "V6.0");

    public static string Tool(string name) => Path.Combine(Dir, "ffmpeg", name + ".exe");
    public static string Font => Path.Combine(Dir, "fonts", "NotoSansTC-Bold.ttf");

    static ZipArchive Open() => new(Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")!);

    static bool IsReady(ZipArchiveEntry entry)
    {
        var file = new FileInfo(Path.Combine(Dir, entry.FullName));
        return file.Exists && file.Length == entry.Length;
    }

    public static bool NeedsExtract()
    {
        using var zip = Open();
        return zip.Entries.Any(e => e.Name != "" && !IsReady(e));
    }

    public static void Extract()
    {
        using var zip = Open();
        foreach (var entry in zip.Entries.Where(e => e.Name != "" && !IsReady(e)))
        {
            var target = Path.Combine(Dir, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // 先寫暫存檔再改名，中途被關閉也不會留下壞檔
            var temp = target + "." + Guid.NewGuid().ToString("N");
            entry.ExtractToFile(temp);
            File.Move(temp, target, overwrite: true);
        }
    }
}

public static class Media
{
    static readonly string[] VideoExts = [".mp4", ".avi", ".mov", ".mkv"];

    public static bool IsVideo(string path) => VideoExts.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static string Num(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    static ProcessStartInfo StartInfo(string tool, IEnumerable<string> args, string? workDir = null) => new(Payload.Tool(tool), args)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        WorkingDirectory = workDir ?? Payload.Dir,
    };

    static async Task<(int Code, string Out, string Err)> RunAsync(string tool, IEnumerable<string> args, string? workDir, CancellationToken ct,
        Action<string>? onLine = null)
    {
        var info = StartInfo(tool, args, workDir);
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardOutputEncoding = info.StandardErrorEncoding = Encoding.UTF8;
        using var process = Process.Start(info)!;
        var stdout = onLine == null ? process.StandardOutput.ReadToEndAsync(CancellationToken.None) : ReadLinesAsync(process.StandardOutput, onLine);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            process.WaitForExit();
            throw;
        }
        return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    static async Task<string> ReadLinesAsync(StreamReader reader, Action<string> onLine)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line) onLine(line);
        return "";
    }

    /// <param name="processed">回報目前已輸出的秒數。</param>
    public static async Task FFmpegAsync(string description, IEnumerable<string> args, string? workDir = null, CancellationToken ct = default,
        Action<double>? processed = null)
    {
        const string timeKey = "out_time_us=";
        string[] all = ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", .. processed == null ? [] : new[] { "-progress", "pipe:1" }, .. args];
        var (code, _, err) = await RunAsync("ffmpeg", all, workDir, ct, processed == null ? null : line =>
        {
            if (line.StartsWith(timeKey) && long.TryParse(line.AsSpan(timeKey.Length), out var us)) processed(us / 1e6);
        }).ConfigureAwait(false);
        if (code == 0) return;
        err = err.Trim();
        if (err.Length > 2000) err = err[^2000..];
        throw new FFmpegException($"{description}失敗。\n\n指令：ffmpeg {string.Join(' ', all)}\n\n錯誤訊息：\n{err}");
    }

    static string? Probe(params string[] args)
    {
        var (code, output, _) = Task.Run(() => RunAsync("ffprobe", ["-v", "error", .. args], null, default)).Result;
        return code == 0 ? output.Trim() : null;
    }

    public static double? Duration(string path) =>
        double.TryParse(Probe("-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", path),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>畫面寬高；手機直拍影片與照片會依旋轉資訊換算成轉正後的尺寸。</summary>
    public static (int W, int H)? Dimensions(string path)
    {
        var json = Probe("-select_streams", "v:0", "-read_intervals", "%+#1",
            "-show_entries", "stream=width,height:frame=width:frame_side_data=rotation", "-of", "json", path);
        if (string.IsNullOrEmpty(json)) return null;
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("streams", out var streams) || streams.GetArrayLength() == 0
            || !streams[0].TryGetProperty("width", out var w) || !streams[0].TryGetProperty("height", out var h)) return null;
        var rotation = 0.0;
        if (doc.RootElement.TryGetProperty("frames", out var frames) && frames.GetArrayLength() > 0
            && frames[0].TryGetProperty("side_data_list", out var sides))
        {
            foreach (var side in sides.EnumerateArray())
                if (side.TryGetProperty("rotation", out var r)) rotation = r.GetDouble();
        }
        return Math.Abs(rotation) % 180 == 90 ? (h.GetInt32(), w.GetInt32()) : (w.GetInt32(), h.GetInt32());
    }

    /// <summary>擷取指定時間的畫面（圖片則為縮圖），已依旋轉資訊轉正。</summary>
    public static async Task<BitmapSource> FrameAsync(string path, double at, int height, CancellationToken ct = default)
    {
        var file = Path.Combine(Path.GetTempPath(), $"Pic2Video_{Guid.NewGuid():N}.png");
        try
        {
            string[] seek = at > 0 ? ["-ss", Num(at)] : [];
            await FFmpegAsync("擷取畫面", [.. seek, "-i", path, "-frames:v", "1", "-vf", $"scale=-2:{height}", file], null, ct).ConfigureAwait(false);
            var image = BitmapFrame.Create(new MemoryStream(await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false)),
                BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            image.Freeze();
            return image;
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>產生把畫面統一成指定影片色彩規格的濾鏡。</summary>
    public static string ColorFilter(string path)
    {
        var json = Probe("-select_streams", "v:0", "-show_entries", "stream=color_range,color_space,color_primaries,color_transfer", "-of", "json", path);
        using var doc = JsonDocument.Parse(json ?? throw new FFmpegException("無法讀取片段的色彩資訊。"));
        var stream = doc.RootElement.GetProperty("streams")[0];
        string Tag(string name) => stream.TryGetProperty(name, out var value) ? value.GetString()! : "unknown";
        var range = Tag("color_range") == "pc" ? "pc" : "tv";
        return $"scale=out_range={range},setparams=range={range}:colorspace={Tag("color_space")}:color_primaries={Tag("color_primaries")}:color_trc={Tag("color_transfer")}";
    }

    public static bool HasAudio(string path) =>
        !string.IsNullOrEmpty(Probe("-select_streams", "a:0", "-show_entries", "stream=codec_type", "-of", "csv=p=0", path));

    public static Process Play(params string[] args) => Process.Start(StartInfo("ffplay", ["-loglevel", "quiet", .. args]))!;

    public static void Kill(Process? process)
    {
        try { process?.Kill(); }
        catch (InvalidOperationException) { } // 已自行結束
    }

    public static int CeilSeconds(double seconds) => Math.Max(1, (int)Math.Ceiling(seconds - 1e-6));

    /// <summary>mm:ss.t</summary>
    public static string FormatTime(double seconds)
    {
        var tenths = (long)(Math.Max(0, seconds) * 10 + 1e-6);
        return $"{tenths / 600:00}:{tenths / 10 % 60:00}.{tenths % 10}";
    }

    /// <summary>支援 mm:ss.t / mm:ss / hh:mm:ss.t / 純秒數，失敗回傳 null。</summary>
    public static double? ParseTime(string text)
    {
        var parts = text.Trim().Replace(',', '.').Split(':');
        if (parts.Length > 3) return null;
        double total = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v)) return null;
            total = total * 60 + v;
        }
        return total;
    }
}
