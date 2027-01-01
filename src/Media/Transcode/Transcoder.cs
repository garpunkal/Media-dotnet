using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Media.Common;

namespace Media.Transcode;

public enum EncoderMode { Hardware, Cpu }

public enum TranscodeStage { Encode, Remux }

public sealed record TranscodeOptions(
    string InputPath,
    string OutputDirectory,
    string PreferredLanguage = MediaConfig.DefaultLanguage,
    EncoderMode Encoder = EncoderMode.Hardware,
    int Quality = MediaConfig.DefaultQuality,
    int Crf = MediaConfig.DefaultCrf,
    string Preset = MediaConfig.DefaultPreset,
    bool KeepSubtitles = false,
    bool IncludeH264 = false,
    bool Recurse = false,
    bool Overwrite = false,
    bool DeleteSource = false,
    bool DryRun = false,
    bool UpdateTitle = true);

public sealed record ProbeInfo(
    string? VideoCodec,
    string? PixelFormat,
    string? AudioMap,
    int? Width = null,
    int? Height = null,
    TimeSpan? Duration = null)
{
    public bool IsAlready8BitH264 =>
        string.Equals(VideoCodec, "h264", StringComparison.OrdinalIgnoreCase) &&
        !Transcoder.IsHighBitDepthPixelFormat(PixelFormat);
}

public sealed record TranscodeProgress(
    TranscodeStage Stage,
    long Frame,
    double Fps,
    double Speed,
    TimeSpan OutTime,
    TimeSpan? TotalDuration,
    TimeSpan Elapsed,
    bool IsFinished)
{
    public double? Percent
    {
        get
        {
            if (IsFinished) return 100.0;
            if (TotalDuration is null || TotalDuration.Value <= TimeSpan.Zero) return null;
            return Math.Clamp(OutTime.TotalSeconds / TotalDuration.Value.TotalSeconds * 100.0, 0.0, 100.0);
        }
    }

    public TimeSpan? EstimatedRemaining
    {
        get
        {
            if (IsFinished) return TimeSpan.Zero;
            if (TotalDuration is null || TotalDuration.Value <= TimeSpan.Zero) return null;

            var remainingVideo = TotalDuration.Value - OutTime;
            if (remainingVideo <= TimeSpan.Zero) return TimeSpan.Zero;

            if (OutTime.TotalSeconds >= 1.0 && Elapsed.TotalSeconds >= 0.5)
            {
                var avgSpeed = OutTime.TotalSeconds / Elapsed.TotalSeconds;
                if (avgSpeed > 0.001)
                    return TimeSpan.FromSeconds(remainingVideo.TotalSeconds / avgSpeed);
            }

            if (Speed > 0.001)
                return TimeSpan.FromSeconds(remainingVideo.TotalSeconds / Speed);

            return null;
        }
    }
}

public sealed record TranscodeFileHeader(
    int Index,
    int Total,
    string FileName,
    string DestinationPath,
    ProbeInfo Probe,
    string EncoderSummary);

public sealed record TranscodeItem(
    FileInfo Source,
    string DestinationPath,
    bool AlreadyExists);

public sealed record TranscodePlan(
    IReadOnlyList<TranscodeItem> ToConvert,
    IReadOnlyList<TranscodeItem> Skipped);

public sealed record TranscodeResult(
    int Converted,
    int Skipped,
    int Deleted,
    int Failed);

public sealed class ProgressTracker(
    TranscodeStage stage,
    TimeSpan? totalDuration,
    Func<TimeSpan> elapsedProvider)
{
    private long _frame;
    private double _fps;
    private double _speed;
    private TimeSpan _outTime;

    public TranscodeProgress? ProcessLine(string line)
    {
        var eq = line.IndexOf('=');
        if (eq <= 0)
            return null;

        var key = line[..eq].Trim();
        var value = line[(eq + 1)..].Trim();

        switch (key)
        {
            case "frame":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var frame))
                    _frame = frame;
                return null;

            case "fps":
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fps))
                    _fps = fps;
                return null;

            case "speed":
                var trimmedSpeed = value.TrimEnd('x', 'X', ' ');
                if (double.TryParse(trimmedSpeed, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed))
                    _speed = speed;
                return null;

            case "out_time_us":
            case "out_time_ms":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros) && micros >= 0)
                    _outTime = TimeSpan.FromTicks(micros * 10);
                return null;

            case "out_time":
                if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero)
                    _outTime = ts;
                return null;

            case "progress":
                var isEnd = string.Equals(value, "end", StringComparison.OrdinalIgnoreCase);
                return new TranscodeProgress(
                    stage,
                    _frame,
                    _fps,
                    _speed,
                    isEnd && totalDuration is not null ? totalDuration.Value : _outTime,
                    totalDuration,
                    elapsedProvider(),
                    isEnd);

            default:
                return null;
        }
    }
}

public sealed class Transcoder(
    TranscodeOptions options,
    Action<string, LogKind> log,
    Action<TranscodeFileHeader>? onFileStart = null,
    Action<TranscodeProgress>? onProgress = null)
{
    public static EncoderMode DefaultEncoder =>
        OperatingSystem.IsWindows() ? EncoderMode.Hardware : EncoderMode.Cpu;

    public static readonly IReadOnlySet<string> ValidPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ultrafast", "superfast", "veryfast", "faster", "fast",
        "medium", "slow", "slower", "veryslow"
    };

    public static bool TryParseEncoder(string? value, out EncoderMode mode)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            mode = DefaultEncoder;
            return true;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "hw" or "hardware" or "mf" or "h264_mf" or "qcom":
                mode = EncoderMode.Hardware;
                return true;
            case "cpu" or "sw" or "software" or "x264" or "libx264":
                mode = EncoderMode.Cpu;
                return true;
            default:
                mode = DefaultEncoder;
                return false;
        }
    }

    public static bool IsHighBitDepthPixelFormat(string? pixelFormat)
    {
        if (string.IsNullOrWhiteSpace(pixelFormat))
            return false;

        return pixelFormat.Contains("10", StringComparison.Ordinal) ||
               pixelFormat.Contains("12", StringComparison.Ordinal) ||
               pixelFormat.Contains("14", StringComparison.Ordinal) ||
               pixelFormat.Contains("16", StringComparison.Ordinal);
    }

    public static ProbeInfo ParseProbe(string? ffprobeJson, string preferredLanguage = MediaConfig.DefaultLanguage)
    {
        if (string.IsNullOrWhiteSpace(ffprobeJson))
            return new ProbeInfo(null, null, "0:a:0?");

        try
        {
            using var doc = JsonDocument.Parse(ffprobeJson);
            TimeSpan? duration = ParseDurationFromFormat(doc.RootElement);

            if (!doc.RootElement.TryGetProperty("streams", out var streams) ||
                streams.ValueKind != JsonValueKind.Array)
            {
                return new ProbeInfo(null, null, null, Duration: duration);
            }

            string? videoCodec = null;
            string? pixelFormat = null;
            int? width = null;
            int? height = null;
            string? matchedAudioMap = null;
            var audioCount = 0;

            var targetLang = preferredLanguage.Trim();
            var isEnglishTarget = IsEnglishTag(targetLang);

            foreach (var stream in streams.EnumerateArray())
            {
                var codecType = stream.TryGetProperty("codec_type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                    ? typeProp.GetString()
                    : null;

                if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase))
                {
                    if (videoCodec is null && !IsAttachedPicture(stream))
                    {
                        if (stream.TryGetProperty("codec_name", out var codecProp) && codecProp.ValueKind == JsonValueKind.String)
                            videoCodec = codecProp.GetString();

                        if (stream.TryGetProperty("pix_fmt", out var pixProp) && pixProp.ValueKind == JsonValueKind.String)
                            pixelFormat = pixProp.GetString();

                        if (stream.TryGetProperty("width", out var widthProp) && widthProp.ValueKind == JsonValueKind.Number && widthProp.TryGetInt32(out var w))
                            width = w;

                        if (stream.TryGetProperty("height", out var heightProp) && heightProp.ValueKind == JsonValueKind.Number && heightProp.TryGetInt32(out var h))
                            height = h;

                        duration ??= ParseDurationFromStream(stream);
                    }
                }
                else if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase))
                {
                    if (matchedAudioMap is null &&
                        stream.TryGetProperty("tags", out var tags) &&
                        tags.ValueKind == JsonValueKind.Object &&
                        tags.TryGetProperty("language", out var langProp) &&
                        langProp.ValueKind == JsonValueKind.String)
                    {
                        var lang = langProp.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(lang))
                        {
                            if (isEnglishTarget
                                ? IsEnglishTag(lang)
                                : string.Equals(lang, targetLang, StringComparison.OrdinalIgnoreCase))
                            {
                                matchedAudioMap = $"0:a:{audioCount}";
                            }
                        }
                    }
                    audioCount++;
                }
            }

            var audioMap = matchedAudioMap ?? (audioCount > 0 ? "0:a:0" : null);
            return new ProbeInfo(videoCodec, pixelFormat, audioMap, width, height, duration);
        }
        catch (JsonException)
        {
            return new ProbeInfo(null, null, "0:a:0?");
        }
    }

    private static TimeSpan? ParseDurationFromFormat(JsonElement root)
    {
        if (root.TryGetProperty("format", out var format) &&
            format.ValueKind == JsonValueKind.Object &&
            format.TryGetProperty("duration", out var durProp) &&
            durProp.ValueKind == JsonValueKind.String &&
            double.TryParse(durProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            seconds > 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return null;
    }

    private static TimeSpan? ParseDurationFromStream(JsonElement stream)
    {
        if (stream.TryGetProperty("duration", out var durProp) &&
            durProp.ValueKind == JsonValueKind.String &&
            double.TryParse(durProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            seconds > 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (stream.TryGetProperty("tags", out var tags) &&
            tags.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in tags.EnumerateObject())
            {
                if (prop.Name.Equals("DURATION", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                {
                    var raw = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(raw) && TryParseMatroskaDuration(raw, out var ts))
                        return ts;
                }
            }
        }

        return null;
    }

    private static bool TryParseMatroskaDuration(string raw, out TimeSpan result)
    {
        var dot = raw.IndexOf('.');
        var normalized = dot >= 0 && raw.Length - dot - 1 > 7
            ? raw[..(dot + 8)]
            : raw;

        if (TimeSpan.TryParse(normalized, CultureInfo.InvariantCulture, out result) && result > TimeSpan.Zero)
            return true;

        result = default;
        return false;
    }

    private static bool IsAttachedPicture(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var disposition) &&
        disposition.ValueKind == JsonValueKind.Object &&
        disposition.TryGetProperty("attached_pic", out var attachedPic) &&
        attachedPic.ValueKind == JsonValueKind.Number &&
        attachedPic.TryGetInt32(out var val) &&
        val == 1;

    private static bool IsEnglishTag(string value) =>
        value.Equals("eng", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("en", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("english", StringComparison.OrdinalIgnoreCase);

    public static string RemapStreamToInput(string streamMap, int inputIndex)
    {
        var colon = streamMap.IndexOf(':');
        return colon >= 0 ? $"{inputIndex}{streamMap[colon..]}" : $"{inputIndex}:{streamMap}";
    }

    public static IReadOnlyList<string> BuildFfmpegArguments(
        string inputPath,
        string outputPath,
        string? audioMap,
        int crf = MediaConfig.DefaultCrf,
        string preset = MediaConfig.DefaultPreset,
        bool keepSubtitles = false,
        bool overwrite = false,
        string? title = null)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-nostats",
            "-progress", "pipe:1",
            overwrite ? "-y" : "-n",
            "-i", inputPath,
            "-map", "0:v:0"
        };

        if (!string.IsNullOrWhiteSpace(audioMap))
        {
            args.Add("-map");
            args.Add(audioMap);
        }

        if (keepSubtitles)
        {
            args.Add("-map");
            args.Add("0:s?");
        }

        args.AddRange([
            "-map_metadata", "0",
            "-map_chapters", "0",
            "-c:v", "libx264",
            "-preset", preset,
            "-crf", crf.ToString(),
            "-pix_fmt", "yuv420p"
        ]);

        if (!string.IsNullOrWhiteSpace(audioMap))
        {
            args.Add("-c:a");
            args.Add("copy");
        }

        if (keepSubtitles)
        {
            args.Add("-c:s");
            args.Add("copy");
        }
        else
        {
            args.Add("-sn");
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            args.Add("-metadata");
            args.Add($"title={title}");
        }

        args.Add(outputPath);

        return args;
    }

    public static IReadOnlyList<string> BuildHardwareEncodeArguments(
        string inputPath,
        string tempVideoPath,
        int quality = MediaConfig.DefaultQuality) =>
    [
        "-hide_banner",
        "-loglevel", "error",
        "-nostats",
        "-progress", "pipe:1",
        "-y",
        "-hwaccel", "d3d11va",
        "-i", inputPath,
        "-map", "0:v:0",
        "-an",
        "-sn",
        "-dn",
        "-c:v", "h264_mf",
        "-hw_encoding", "true",
        "-rate_control", "quality",
        "-quality", quality.ToString(),
        "-scenario", "archive",
        "-profile:v", "100",
        "-pix_fmt", "nv12",
        tempVideoPath
    ];

    public static IReadOnlyList<string> BuildHardwareRemuxArguments(
        string tempVideoPath,
        string originalSourcePath,
        string outputPath,
        string? audioMap,
        bool keepSubtitles = false,
        bool overwrite = false,
        string? title = null)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-nostats",
            "-progress", "pipe:1",
            overwrite ? "-y" : "-n",
            "-i", tempVideoPath,
            "-i", originalSourcePath,
            "-map", "0:v:0"
        };

        if (!string.IsNullOrWhiteSpace(audioMap))
        {
            args.Add("-map");
            args.Add(RemapStreamToInput(audioMap, 1));
        }

        if (keepSubtitles)
        {
            args.Add("-map");
            args.Add("1:s?");
        }
        else
        {
            args.Add("-sn");
        }

        args.AddRange([
            "-map_metadata", "1",
            "-map_chapters", "1",
            "-c", "copy"
        ]);

        if (!string.IsNullOrWhiteSpace(title))
        {
            args.Add("-metadata");
            args.Add($"title={title}");
        }

        args.Add(outputPath);

        return args;
    }

    public TranscodePlan CreatePlan()
    {
        List<FileInfo> sources;
        if (File.Exists(options.InputPath))
        {
            sources = [new FileInfo(options.InputPath)];
        }
        else if (Directory.Exists(options.InputPath))
        {
            var searchOption = options.Recurse ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            sources = new DirectoryInfo(options.InputPath)
                .EnumerateFiles("*.mkv", searchOption)
                .OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else
        {
            throw new DirectoryNotFoundException($"path not found: {options.InputPath}");
        }

        var toConvert = new List<TranscodeItem>();
        var skipped = new List<TranscodeItem>();

        foreach (var file in sources)
        {
            var baseName = Path.GetFileNameWithoutExtension(file.Name);
            var destPath = Path.Combine(options.OutputDirectory, baseName + ".mkv");

            if (string.Equals(Path.GetFullPath(destPath), Path.GetFullPath(file.FullName), StringComparison.OrdinalIgnoreCase))
            {
                destPath = Path.Combine(options.OutputDirectory, baseName + ".x264.mkv");
            }

            var exists = File.Exists(destPath);
            var item = new TranscodeItem(file, destPath, exists);

            if (exists && !options.Overwrite)
                skipped.Add(item);
            else
                toConvert.Add(item);
        }

        return new TranscodePlan(toConvert, skipped);
    }

    public TranscodeResult Execute(
        TranscodePlan plan,
        string? ffmpegPath = null,
        string? ffprobePath = null,
        Func<string, string?>? probeRunner = null,
        Func<IReadOnlyList<string>, int>? ffmpegRunner = null)
    {
        foreach (var item in plan.Skipped)
        {
            log($"[SKIP] Already exists: {item.DestinationPath}", LogKind.Skip);
        }

        if (plan.ToConvert.Count == 0)
            return new TranscodeResult(0, plan.Skipped.Count, 0, 0);

        if (probeRunner is null)
        {
            ffprobePath ??= ToolLocator.ResolveTool("ffprobe");
        }

        if (!options.DryRun)
        {
            if (ffmpegRunner is null)
            {
                ffmpegPath ??= ToolLocator.ResolveTool("ffmpeg")
                    ?? throw new FileNotFoundException("ffmpeg not found. Install FFmpeg (winget install Gyan.FFmpeg).");
            }

            Directory.CreateDirectory(options.OutputDirectory);
        }

        probeRunner ??= path => ffprobePath is null ? null : RunFfprobe(ffprobePath, path);

        int converted = 0, skipped = plan.Skipped.Count, deleted = 0, failed = 0;
        var totalItems = plan.ToConvert.Count;

        for (var idx = 0; idx < totalItems; idx++)
        {
            var item = plan.ToConvert[idx];
            var probeJson = probeRunner(item.Source.FullName);
            var probe = ParseProbe(probeJson, options.PreferredLanguage);

            if (!options.IncludeH264 && probe.IsAlready8BitH264)
            {
                log($"[SKIP] Already 8-bit H.264: {item.Source.Name}", LogKind.Skip);
                skipped++;
                continue;
            }

            var codecLabel = FormatCodecLabel(probe);
            var encoderSummary = FormatEncoderSummary();

            if (options.DryRun)
            {
                log($"[DRY-RUN] {item.Source.Name}{codecLabel} -> {item.DestinationPath} ({encoderSummary})", LogKind.Info);
                if (options.DeleteSource)
                    log($"[DRY-RUN] Would delete source: {item.Source.FullName}", LogKind.Delete);
                converted++;
                continue;
            }

            if (onFileStart is not null)
            {
                onFileStart(new TranscodeFileHeader(idx + 1, totalItems, item.Source.Name, item.DestinationPath, probe, encoderSummary));
            }
            else
            {
                log($"[TRANSCODE] {item.Source.Name}{codecLabel} -> {item.DestinationPath} ({encoderSummary})", LogKind.Info);
            }

            var sw = Stopwatch.StartNew();
            int exitCode;
            string? stderrOutput = null;
            var title = options.UpdateTitle ? Path.GetFileNameWithoutExtension(item.DestinationPath) : null;
            var tempVideoPath = options.Encoder == EncoderMode.Hardware
                ? Path.Combine(
                    options.OutputDirectory,
                    $".{Path.GetFileNameWithoutExtension(item.DestinationPath)}.hw-video.tmp.mp4")
                : null;

            int RunStage(IReadOnlyList<string> args, TranscodeStage stage)
            {
                if (ffmpegRunner is not null)
                    return ffmpegRunner(args);

                var (code, err) = RunFfmpegWithProgress(ffmpegPath!, args, stage, probe.Duration, onProgress);
                if (!string.IsNullOrWhiteSpace(err))
                    stderrOutput = err;
                return code;
            }

            try
            {
                if (options.Encoder == EncoderMode.Hardware)
                {
                    var encodeArgs = BuildHardwareEncodeArguments(item.Source.FullName, tempVideoPath!, options.Quality);
                    exitCode = RunStage(encodeArgs, TranscodeStage.Encode);

                    if (exitCode == 0 && File.Exists(tempVideoPath))
                    {
                        var remuxArgs = BuildHardwareRemuxArguments(
                            tempVideoPath,
                            item.Source.FullName,
                            item.DestinationPath,
                            probe.AudioMap,
                            options.KeepSubtitles,
                            options.Overwrite,
                            title);
                        exitCode = RunStage(remuxArgs, TranscodeStage.Remux);
                    }
                    else if (exitCode == 0)
                    {
                        exitCode = 1;
                    }
                }
                else
                {
                    var ffArgs = BuildFfmpegArguments(
                        item.Source.FullName,
                        item.DestinationPath,
                        probe.AudioMap,
                        options.Crf,
                        options.Preset,
                        options.KeepSubtitles,
                        options.Overwrite,
                        title);
                    exitCode = RunStage(ffArgs, TranscodeStage.Encode);
                }
            }
            catch (Exception ex)
            {
                log($"[FAIL] {item.Source.Name}: {ex.Message}", LogKind.Error);
                TryCleanupPartial(item);
                failed++;
                continue;
            }
            finally
            {
                if (tempVideoPath is not null)
                    TryDeleteFile(tempVideoPath);
            }
            sw.Stop();

            if (exitCode == 0 && File.Exists(item.DestinationPath))
            {
                var sizeGb = Math.Round(new FileInfo(item.DestinationPath).Length / (1024d * 1024d * 1024d), 2);
                log($"[OK] Done in {FormatDuration(sw.Elapsed)} ({sizeGb:F2} GB)", LogKind.Success);
                converted++;

                if (options.DeleteSource)
                {
                    try
                    {
                        item.Source.Delete();
                        log($"[DEL] Removed source: {item.Source.Name}", LogKind.Delete);
                        deleted++;
                    }
                    catch (Exception ex)
                    {
                        log($"[FAIL] Could not delete {item.Source.Name}: {ex.Message}", LogKind.Error);
                        failed++;
                    }
                }
            }
            else
            {
                var details = string.IsNullOrWhiteSpace(stderrOutput) ? string.Empty : $"{Environment.NewLine}{stderrOutput.Trim()}";
                log($"[FAIL] ffmpeg exited with code {exitCode} for {item.Source.Name}{details}", LogKind.Error);
                TryCleanupPartial(item);
                failed++;
            }
        }

        return new TranscodeResult(converted, skipped, deleted, failed);
    }

    private string FormatEncoderSummary() =>
        options.Encoder == EncoderMode.Hardware
            ? $"h264_mf hw + d3d11va, quality={options.Quality}"
            : $"libx264, crf={options.Crf}, preset={options.Preset}";

    private static string FormatCodecLabel(ProbeInfo probe)
    {
        if (string.IsNullOrWhiteSpace(probe.VideoCodec))
            return string.Empty;

        var res = probe.Width is not null && probe.Height is not null
            ? $", {probe.Width}x{probe.Height}"
            : string.Empty;

        var dur = probe.Duration is not null
            ? $", {FormatDuration(probe.Duration.Value)}"
            : string.Empty;

        var fmt = string.IsNullOrWhiteSpace(probe.PixelFormat)
            ? probe.VideoCodec
            : $"{probe.VideoCodec}/{probe.PixelFormat}";

        return $" [{fmt}{res}{dur}]";
    }

    public static string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;

        if (elapsed.TotalHours >= 1)
            return $"{(int)elapsed.TotalHours}h {elapsed.Minutes:D2}m {elapsed.Seconds:D2}s";

        if (elapsed.TotalMinutes >= 1)
            return $"{elapsed.Minutes}m {elapsed.Seconds:D2}s";

        return $"{elapsed.TotalSeconds:F1}s";
    }

    public static string FormatClock(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
            duration = TimeSpan.Zero;

        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours:D2}:{duration.Minutes:D2}:{duration.Seconds:D2}"
            : $"{duration.Minutes:D2}:{duration.Seconds:D2}";
    }

    private static void TryCleanupPartial(TranscodeItem item)
    {
        if (!item.AlreadyExists)
            TryDeleteFile(item.DestinationPath);
    }

    private static void TryDeleteFile(string path)
    {
        if (!File.Exists(path))
            return;

        try
        {
            File.Delete(path);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    private static string? RunFfprobe(string ffprobePath, string filePath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffprobePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("quiet");
        psi.ArgumentList.Add("-print_format");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add("-show_format");
        psi.ArgumentList.Add("-show_streams");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(filePath);

        using var proc = Process.Start(psi);
        if (proc is null) return null;
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        return proc.ExitCode == 0 ? output : null;
    }

    private static (int ExitCode, string Stderr) RunFfmpegWithProgress(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        TranscodeStage stage,
        TimeSpan? totalDuration,
        Action<TranscodeProgress>? onProgress)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ffmpeg process.");

        var sw = Stopwatch.StartNew();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        var tracker = new ProgressTracker(stage, totalDuration, () => sw.Elapsed);

        string? line;
        while ((line = proc.StandardOutput.ReadLine()) is not null)
        {
            var update = tracker.ProcessLine(line);
            if (update is not null)
                onProgress?.Invoke(update);
        }

        proc.WaitForExit();
        var stderr = stderrTask.GetAwaiter().GetResult();
        return (proc.ExitCode, stderr);
    }
}
