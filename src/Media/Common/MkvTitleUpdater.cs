using System.Diagnostics;

namespace Media.Common;

public interface ITitleUpdater
{
    (bool Success, string? Method, string? Error) SetTitle(string filePath, string title);
}

public sealed class MkvTitleUpdater : ITitleUpdater
{
    private readonly string? _mkvPropEditPath;
    private readonly string? _ffmpegPath;

    public MkvTitleUpdater(string? mkvPropEditPath = null, string? ffmpegPath = null)
    {
        _mkvPropEditPath = mkvPropEditPath ?? ToolLocator.ResolveMkvPropEdit();
        _ffmpegPath = ffmpegPath ?? ToolLocator.ResolveTool("ffmpeg");
    }

    public static bool IsMkv(string filePath) =>
        string.Equals(Path.GetExtension(filePath), ".mkv", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> BuildMkvPropEditArguments(string filePath, string title) =>
    [
        filePath,
        "--edit", "info",
        "--set", $"title={title}"
    ];

    public static IReadOnlyList<string> BuildFfmpegTitleArguments(string inputPath, string tempOutputPath, string title) =>
    [
        "-hide_banner",
        "-loglevel", "error",
        "-y",
        "-i", inputPath,
        "-map", "0",
        "-map_metadata", "0",
        "-map_chapters", "0",
        "-c", "copy",
        "-metadata", $"title={title}",
        tempOutputPath
    ];

    public (bool Success, string? Method, string? Error) SetTitle(string filePath, string title)
    {
        if (!IsMkv(filePath))
            return (true, null, null);

        if (_mkvPropEditPath is not null)
        {
            var args = BuildMkvPropEditArguments(filePath, title);
            var (code, stderr) = RunProcess(_mkvPropEditPath, args);
            return code == 0
                ? (true, "mkvpropedit", null)
                : (false, "mkvpropedit", string.IsNullOrWhiteSpace(stderr) ? $"mkvpropedit exited with code {code}" : stderr.Trim());
        }

        if (_ffmpegPath is not null)
        {
            var dir = Path.GetDirectoryName(filePath) ?? Directory.GetCurrentDirectory();
            var tempPath = Path.Combine(dir, $".{Path.GetFileNameWithoutExtension(filePath)}.title-tmp-{Guid.NewGuid():N}.mkv");
            try
            {
                var args = BuildFfmpegTitleArguments(filePath, tempPath, title);
                var (code, stderr) = RunProcess(_ffmpegPath, args);
                if (code == 0 && File.Exists(tempPath))
                {
                    File.Move(tempPath, filePath, overwrite: true);
                    return (true, "ffmpeg", null);
                }

                return (false, "ffmpeg", string.IsNullOrWhiteSpace(stderr) ? $"ffmpeg exited with code {code}" : stderr.Trim());
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        return (false, null, "Neither mkvpropedit nor ffmpeg found to update MKV title metadata.");
    }

    private static (int ExitCode, string Stderr) RunProcess(string exePath, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {Path.GetFileName(exePath)}.");
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stderrTask.GetAwaiter().GetResult());
    }
}
