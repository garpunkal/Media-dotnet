using System.Diagnostics;
using System.Text.Json;
using Media.Common;

namespace Media.Remux;

public sealed record RemuxOptions(
    string InputPath,
    string OutputDirectory,
    string PreferredLanguage = MediaConfig.DefaultLanguage,
    bool Recurse = false,
    bool Overwrite = false,
    bool DeleteSource = false,
    bool DryRun = false,
    bool UpdateTitle = true);

public sealed record RemuxItem(
    FileInfo Source,
    string DestinationPath,
    bool AlreadyExists);

public sealed record RemuxPlan(
    IReadOnlyList<RemuxItem> ToConvert,
    IReadOnlyList<RemuxItem> Skipped);

public sealed record RemuxResult(
    int Converted,
    int Skipped,
    int Deleted,
    int Failed);

public sealed class Remuxer(RemuxOptions options, Action<string, LogKind> log)
{
    public static string? SelectAudioStreamMap(string? ffprobeJson, string preferredLanguage = MediaConfig.DefaultLanguage)
    {
        if (string.IsNullOrWhiteSpace(ffprobeJson))
            return "0:a:0?";

        try
        {
            using var doc = JsonDocument.Parse(ffprobeJson);
            if (!doc.RootElement.TryGetProperty("streams", out var streams) ||
                streams.ValueKind != JsonValueKind.Array ||
                streams.GetArrayLength() == 0)
            {
                return null;
            }

            var targetLang = preferredLanguage.Trim();
            var isEnglishTarget = IsEnglishTag(targetLang);

            var index = 0;
            foreach (var stream in streams.EnumerateArray())
            {
                if (stream.TryGetProperty("tags", out var tags) &&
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
                            return $"0:a:{index}";
                        }
                    }
                }
                index++;
            }

            // Fallback: MP4 files often leave their single English track untagged ("und")
            return "0:a:0";
        }
        catch (JsonException)
        {
            return "0:a:0?";
        }
    }

    private static bool IsEnglishTag(string value) =>
        value.Equals("eng", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("en", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("english", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> BuildFfmpegArguments(
        string inputPath,
        string outputPath,
        string? audioMap,
        bool overwrite,
        string? title = null)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "warning",
            "-stats",
            overwrite ? "-y" : "-n",
            "-i", inputPath,
            "-map", "0:v:0"
        };

        if (!string.IsNullOrWhiteSpace(audioMap))
        {
            args.Add("-map");
            args.Add(audioMap);
        }

        args.AddRange([
            "-sn",
            "-map_metadata", "0",
            "-map_chapters", "0",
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

    public RemuxPlan CreatePlan()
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
                .EnumerateFiles("*.mp4", searchOption)
                .OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else
        {
            throw new DirectoryNotFoundException($"path not found: {options.InputPath}");
        }

        var toConvert = new List<RemuxItem>();
        var skipped = new List<RemuxItem>();

        foreach (var file in sources)
        {
            var baseName = Path.GetFileNameWithoutExtension(file.Name);
            var destPath = Path.Combine(options.OutputDirectory, baseName + ".mkv");
            var exists = File.Exists(destPath);
            var item = new RemuxItem(file, destPath, exists);

            if (exists && !options.Overwrite)
                skipped.Add(item);
            else
                toConvert.Add(item);
        }

        return new RemuxPlan(toConvert, skipped);
    }

    public RemuxResult Execute(
        RemuxPlan plan,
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
            return new RemuxResult(0, plan.Skipped.Count, 0, 0);

        if (!options.DryRun)
        {
            if (ffmpegRunner is null)
            {
                ffmpegPath ??= ToolLocator.ResolveTool("ffmpeg")
                    ?? throw new FileNotFoundException("ffmpeg not found. Install FFmpeg (winget install Gyan.FFmpeg).");
            }

            if (probeRunner is null)
            {
                ffprobePath ??= ToolLocator.ResolveTool("ffprobe");
            }

            Directory.CreateDirectory(options.OutputDirectory);
        }

        probeRunner ??= path => ffprobePath is null ? null : RunFfprobe(ffprobePath, path);
        ffmpegRunner ??= args => RunFfmpeg(ffmpegPath!, args);

        int converted = 0, deleted = 0, failed = 0;

        foreach (var item in plan.ToConvert)
        {
            if (options.DryRun)
            {
                log($"[DRY-RUN] {item.Source.Name} -> {item.DestinationPath}", LogKind.Info);
                if (options.DeleteSource)
                    log($"[DRY-RUN] Would delete source: {item.Source.FullName}", LogKind.Delete);
                converted++;
                continue;
            }

            log($"[REMUX] {item.Source.Name} -> {item.DestinationPath}", LogKind.Info);

            var probeJson = probeRunner(item.Source.FullName);
            var audioMap = SelectAudioStreamMap(probeJson, options.PreferredLanguage);
            var title = options.UpdateTitle ? Path.GetFileNameWithoutExtension(item.DestinationPath) : null;
            var ffArgs = BuildFfmpegArguments(item.Source.FullName, item.DestinationPath, audioMap, options.Overwrite, title);

            var sw = Stopwatch.StartNew();
            int exitCode;
            try
            {
                exitCode = ffmpegRunner(ffArgs);
            }
            catch (Exception ex)
            {
                log($"[FAIL] {item.Source.Name}: {ex.Message}", LogKind.Error);
                failed++;
                continue;
            }
            sw.Stop();

            if (exitCode == 0 && File.Exists(item.DestinationPath))
            {
                var sizeGb = Math.Round(new FileInfo(item.DestinationPath).Length / (1024d * 1024d * 1024d), 2);
                log($"[OK] Done in {sw.Elapsed.TotalSeconds:F1}s ({sizeGb:F2} GB)", LogKind.Success);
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
                log($"[FAIL] ffmpeg exited with code {exitCode} for {item.Source.Name}", LogKind.Error);
                failed++;
            }
        }

        return new RemuxResult(converted, plan.Skipped.Count, deleted, failed);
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
        psi.ArgumentList.Add("-show_streams");
        psi.ArgumentList.Add("-select_streams");
        psi.ArgumentList.Add("a");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(filePath);

        using var proc = Process.Start(psi);
        if (proc is null) return null;
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        return proc.ExitCode == 0 ? output : null;
    }

    private static int RunFfmpeg(string ffmpegPath, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ffmpeg process.");
        proc.WaitForExit();
        return proc.ExitCode;
    }
}
