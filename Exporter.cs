using System.IO;

namespace Pic2Video;

public record ExportItem(string Path, bool IsVideo, double Duration, double TrimStart, double TrimEnd,
    string? Audio, string Subtitle, bool SubtitleCentered, int FontSize);

public record ExportMusic(string Path, int Start, int End);

public record ExportJob(List<ExportItem> Items, List<ExportMusic> Music, int Width, int Height,
    bool SubtitleEnabled, string FontColor, bool ShowBox, string BoxColor, double BoxOpacity,
    string? Transition, bool VideoTransition, bool ImagePan, double MusicVolume, double MusicFadeIn, double MusicFadeOut, string OutputPath);

public static class Exporter
{
    const int Fps = 30;
    const double PanZoom = 1.1; // 微平移時圖片放大的倍率，多出的部分就是可移動範圍

    public static async Task RunAsync(ExportJob job, IProgress<(double Percent, string Text)> progress, CancellationToken ct)
    {
        // 先確認舊檔可覆寫，避免轉檔完才失敗
        if (File.Exists(job.OutputPath))
        {
            try { using var _ = File.Open(job.OutputPath, FileMode.Open, FileAccess.Write, FileShare.None); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"無法覆蓋舊的輸出檔，請先關閉正在播放的影片。\n\n{e.Message}");
            }
        }

        // 先寫到同資料夾的暫存檔，成功後才取代，失敗或取消時舊檔不受影響
        var partial = Path.Combine(Path.GetDirectoryName(job.OutputPath)!, $"~{Guid.NewGuid():N}.mp4");
        // ffmpeg 一律以此為工作目錄並使用相對檔名，字幕與字型路徑就不需要任何跳脫處理
        var work = Directory.CreateTempSubdirectory("Pic2Video_").FullName;
        try
        {
            await BuildAsync(job, work, partial, progress, ct).ConfigureAwait(false);
            File.Move(partial, job.OutputPath, overwrite: true);
            progress.Report((100, "完成"));
        }
        finally
        {
            File.Delete(partial);
            try { Directory.Delete(work, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    static async Task BuildAsync(ExportJob job, string work, string output, IProgress<(double, string)> progress, CancellationToken ct)
    {
        var items = job.Items;
        if (job.SubtitleEnabled) File.Copy(Payload.Font, Path.Combine(work, "font.ttf"));

        // 未勾選「影片間套用轉場」且清單含影片時，改為直接串接
        var useTransition = job.Transition != null && items.Count > 1 && (job.VideoTransition || !items.Any(i => i.IsVideo));
        var lengths = items.Select((item, i) => SegmentLength(item, useTransition, i == items.Count - 1)).ToArray();
        var total = lengths.Sum() - (useTransition ? items.Count - 1 : 0);

        // 進度依各階段需處理的影片秒數分配；只複製不重新編碼的階段很快，比重較低
        const double copyWeight = 0.05;
        double done = 0, all = lengths.Sum() + total * ((useTransition ? 1 : copyWeight) + copyWeight * 2);
        async Task Stage(string text, double seconds, double weight, Func<Action<double>, Task> run)
        {
            void Report(double processed) => progress.Report(((done + Math.Clamp(processed, 0, seconds) * weight) / all * 100, text));
            Report(0);
            await run(Report).ConfigureAwait(false);
            done += seconds * weight;
        }

        var angle = Random.Shared.NextDouble() * 360;
        for (var i = 0; i < items.Count; i++)
        {
            var index = i;
            angle += Random.Shared.Next(90, 271); // 隨機方向，且與前一張明顯不同
            var pan = job.ImagePan && !items[i].IsVideo ? angle : (double?)null;
            await Stage($"建立第 {i + 1} / {items.Count} 段影片…", lengths[i], 1,
                report => BuildSegmentAsync(job, items[index], lengths[index], index, pan, work, report, ct)).ConfigureAwait(false);
        }
        await Stage(useTransition ? "合成轉場效果…" : "串接所有影片片段…", total, useTransition ? 1 : copyWeight,
            report => useTransition ? CrossfadeAsync(job.Transition!, lengths, work, report, ct) : ConcatAsync(Enumerable.Range(0, items.Count).Select(n => $"segment_{n}.mp4"), work, ct, "-c", "copy")).ConfigureAwait(false);
        if (job.Music.Count > 0)
            await Stage("處理背景音樂…", total, copyWeight, _ => BuildMusicAsync(job.Music, work, ct)).ConfigureAwait(false);
        await Stage("輸出最終影片…", total, copyWeight, report => MixAsync(job, work, output, report, ct)).ConfigureAwait(false);
    }

    static Task MixAsync(ExportJob job, string work, string output, Action<double> report, CancellationToken ct)
    {
        string[] args = ["-i", "combined.mp4", "-c", "copy", output];
        if (job.Music.Count > 0)
        {
            var total = Media.Duration(Path.Combine(work, "combined.mp4"))!.Value;
            double fadeIn = Math.Min(job.MusicFadeIn, total / 2), fadeOut = Math.Min(job.MusicFadeOut, total / 2);
            var music = $"[1:a]volume={Media.Num(job.MusicVolume)}";
            if (fadeIn > 0) music += $",afade=t=in:d={Media.Num(fadeIn)}";
            if (fadeOut > 0) music += $",afade=t=out:st={Media.Num(total - fadeOut)}:d={Media.Num(fadeOut)}";
            // normalize=0 讓旁白維持原音量；限幅器只在兩者相加過大時避免破音
            args = ["-i", "combined.mp4", "-stream_loop", "-1", "-i", "music.m4a",
                "-filter_complex", $"{music}[bgm];[0:a][bgm]amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.95:level=0:latency=1[aout]",
                "-map", "0:v:0", "-map", "[aout]", "-c:v", "copy", "-c:a", "aac", "-shortest", output];
        }
        return Media.FFmpegAsync("輸出最終影片", args, work, ct, report);
    }

    /// <summary>片段實際長度。轉場會重疊 1 秒，因此影片至少 1 秒，且除了最後一段都多留 1 秒。</summary>
    static double SegmentLength(ExportItem item, bool useTransition, bool isLast)
    {
        var length = item.Duration;
        if (item.IsVideo)
        {
            length = item.TrimEnd - item.TrimStart;
            if (useTransition) length = Math.Max(length, 1) + (isLast ? 0 : 1);
        }
        return Math.Max(1, Math.Round(length * Fps)) / Fps;
    }

    static Task BuildSegmentAsync(ExportJob job, ExportItem item, double length, int index, double? pan, string work, Action<double> report, CancellationToken ct)
    {
        var t = Media.Num(length);
        // H.264 / yuv420p 需要偶數寬高
        int w = job.Width + job.Width % 2, h = job.Height + job.Height % 2;
        var fit = $"scale={w}:{h}:force_original_aspect_ratio=decrease";
        if (pan is { } direction) fit = PanFilter(w, h, direction, length);
        var video = $"scale=iw*sar:ih,setsar=1,{fit},pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,setsar=1";
        // 來源不足長度時停留在最後一格，確保片段長度與轉場時間點一致
        if (item.IsVideo) video += $",fps={Fps},tpad=stop=-1:stop_mode=clone";
        if (job.SubtitleEnabled && item.Subtitle != "")
        {
            var (lines, fontSize) = SubtitleLayout.Fit(item.Subtitle, item.FontSize, w, h);
            File.WriteAllText(Path.Combine(work, $"subtitle_{index}.txt"), string.Join('\n', lines));
            // 下方字幕與畫面底部保留一行的距離
            var y = item.SubtitleCentered ? "(h-text_h)/2" : $"h-text_h*{Media.Num(1 + 1.0 / lines.Count)}";
            video += $",drawtext=fontfile=font.ttf:textfile=subtitle_{index}.txt:expansion=none:fontcolor={job.FontColor}:fontsize={fontSize}:text_align=C"
                   + $":borderw=2:bordercolor=black:x=(w-text_w)/2:y={y}";
            if (job.ShowBox) video += $":box=1:boxcolor={job.BoxColor}@{Media.Num(job.BoxOpacity)}:boxborderw=5";
        }

        List<string> args = item.IsVideo
            ? ["-ss", Media.Num(item.TrimStart), "-t", t, "-i", item.Path]
            : ["-loop", "1", "-framerate", $"{Fps}", "-t", t, "-i", item.Path];

        string audio;
        if (item.Audio != null)
        {
            args.AddRange(["-i", item.Audio]);
            // 有轉場時前後各留半秒靜音，聲音才不會被轉場吃掉
            audio = job.Transition != null ? "[1:a:0]aresample=44100,adelay=500:all=1,apad[a]" : "[1:a:0]aresample=44100,apad[a]";
        }
        else if (item.IsVideo && Media.HasAudio(item.Path))
        {
            audio = "[0:a:0]aresample=44100,apad[a]";
        }
        else
        {
            args.AddRange(["-f", "lavfi", "-i", "anullsrc=channel_layout=stereo:sample_rate=44100"]);
            audio = "[1:a]anull[a]";
        }

        args.AddRange(["-filter_complex", $"[0:v:0]{video}[v];{audio}", "-map", "[v]", "-map", "[a]",
            "-c:v", "libx264", "-c:a", "aac", "-ac", "2", "-ar", "44100", "-r", $"{Fps}", "-pix_fmt", "yuv420p",
            "-t", t, $"segment_{index}.mp4"]);
        return Media.FFmpegAsync($"建立第 {index + 1} 段影片", args, work, ct, report);
    }

    /// <summary>
    /// 圖片微平移：放大後沿指定方向（角度）等速移動。perspective 可做次像素位移，慢速移動才不會一格一格抖動。
    /// 在補黑邊與加字幕之前處理，因此黑邊與字幕固定不動。
    /// </summary>
    static string PanFilter(int w, int h, double direction, double length)
    {
        var (dy, dx) = Math.SinCos(direction * Math.PI / 180);
        var max = Math.Max(Math.Abs(dx), Math.Abs(dy));
        var frames = Math.Max(1, length * Fps - 1);
        string Offset(string size, double d) => $"{size}*(1-1/{Media.Num(PanZoom)})*(0.5+{Media.Num(d / max)}*(in/{Media.Num(frames)}-0.5))";
        string x = Offset("W", dx), y = Offset("H", dy), zoom = Media.Num(PanZoom);
        return $"scale={Math.Ceiling(w * PanZoom)}:{Math.Ceiling(h * PanZoom)}:force_original_aspect_ratio=decrease,format=yuv444p"
             + $",perspective=x0='{x}':y0='{y}':x1='W+{x}':y1='{y}':x2='{x}':y2='H+{y}':x3='W+{x}':y3='H+{y}':interpolation=cubic:sense=source:eval=frame"
             + $",crop='min({w},ceil(iw/{zoom}))':'min({h},ceil(ih/{zoom}))':0:0";
    }

    /// <summary>
    /// 分批合成轉場：每批只處理一個片段，以及它與下一段重疊的 1 秒，最後再串接，記憶體用量才不會隨素材數量增加。
    /// 各批的聲音先存成無壓縮格式，接點才不會有空隙。
    /// </summary>
    static async Task CrossfadeAsync(string effect, double[] lengths, string work, Action<double> report, CancellationToken ct)
    {
        var color = Media.ColorFilter(Path.Combine(work, "segment_0.mp4")); // 各批色彩規格一致才能串接
        var parts = new List<string>();
        var done = 0.0;
        for (var i = 0; i < lengths.Length; i++)
        {
            var isLast = i == lengths.Length - 1;
            var skip = i == 0 ? 0 : 1; // 開頭 1 秒已在上一批的轉場中輸出
            var length = lengths[i] - skip;
            if (length < 0.5 / Fps) continue; // 最後一段只有 1 秒時，已全部在轉場中

            string Trim(int input, double start, double end, string label) =>
                $"[{input}:v]trim=start_frame={Math.Round(start * Fps)}:end_frame={Math.Round(end * Fps)},settb=AVTB,setpts=PTS-STARTPTS,fps={Fps},{color},format=yuv420p[v{label}];"
                + $"[{input}:a]apad,atrim=start={Media.Num(start)}:end={Media.Num(end)},asetpts=PTS-STARTPTS[a{label}]";

            string[] inputs = ["-i", $"segment_{i}.mp4"];
            var filter = Trim(0, skip, lengths[i], isLast ? "" : "0");
            if (!isLast)
            {
                inputs = [.. inputs, "-t", "1", "-i", $"segment_{i + 1}.mp4"];
                filter += $";{Trim(1, 0, 1, "1")};[v0][v1]xfade=transition={effect}:duration=1:offset={Media.Num(length - 1)}[v];[a0][a1]acrossfade=d=1[a]";
            }
            var before = done;
            await Media.FFmpegAsync($"合成第 {i + 1} 段轉場", [.. inputs, "-filter_complex", filter, "-map", "[v]", "-map", "[a]",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "pcm_s16le", $"part_{i}.mov"], work, ct, processed => report(before + processed)).ConfigureAwait(false);
            parts.Add($"part_{i}.mov");
            done += length;
        }
        await ConcatAsync(parts, work, ct, "-c:v", "copy", "-c:a", "aac").ConfigureAwait(false);
    }

    static Task ConcatAsync(IEnumerable<string> files, string work, CancellationToken ct, params string[] codec)
    {
        File.WriteAllLines(Path.Combine(work, "segments.txt"), files.Select(f => $"file '{f}'"));
        return Media.FFmpegAsync("串接所有影片片段",
            ["-f", "concat", "-safe", "0", "-i", "segments.txt", .. codec, "combined.mp4"], work, ct);
    }

    static Task BuildMusicAsync(List<ExportMusic> music, string work, CancellationToken ct)
    {
        var args = new List<string>();
        var filter = "";
        for (var i = 0; i < music.Count; i++)
        {
            args.AddRange(["-ss", $"{music[i].Start}", "-to", $"{music[i].End}", "-i", music[i].Path]);
            filter += $"[{i}:a:0]aresample=44100,aformat=channel_layouts=stereo[m{i}];";
        }
        filter += string.Concat(Enumerable.Range(0, music.Count).Select(i => $"[m{i}]")) + $"concat=n={music.Count}:v=0:a=1[a]";
        args.AddRange(["-filter_complex", filter, "-map", "[a]", "-c:a", "aac", "music.m4a"]);
        return Media.FFmpegAsync("處理背景音樂", args, work, ct);
    }
}
