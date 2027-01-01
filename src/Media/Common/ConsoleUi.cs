using Media.Rename;
using Media.Transcode;

namespace Media.Common;

public static class ConsoleUi
{
    public static void WriteColored(string text, ConsoleColor color)
    {
        Console.ForegroundColor = color;
        Console.Write(text);
        Console.ResetColor();
    }

    public static void WriteBanner(string title)
    {
        Console.WriteLine();
        WriteColored("═══ ", ConsoleColor.DarkGray);
        WriteColored(title, ConsoleColor.Cyan);
        WriteColored(" ═══", ConsoleColor.DarkGray);
        Console.WriteLine();
    }

    public static void Log(string message, LogKind kind)
    {
        var writer = kind == LogKind.Error ? Console.Error : Console.Out;
        Console.ForegroundColor = kind switch
        {
            LogKind.Info => ConsoleColor.Cyan,
            LogKind.Success => ConsoleColor.Green,
            LogKind.Skip or LogKind.Warning => ConsoleColor.DarkYellow,
            LogKind.Delete => ConsoleColor.DarkGray,
            LogKind.Error => ConsoleColor.DarkRed,
            _ => ConsoleColor.Gray
        };
        writer.WriteLine(message);
        Console.ResetColor();
    }

    public static int Fail(string message)
    {
        Log(message, LogKind.Error);
        return 2;
    }

    public static void PrintRenamePreview(RenamePlan plan)
    {
        if (plan.ToRename.Count > 0)
        {
            Console.WriteLine();
            WriteColored("┌─ Preview: Original Files → New Names ", ConsoleColor.Cyan);
            WriteColored($"({plan.ToRename.Count} match(es))", ConsoleColor.DarkGray);
            Console.WriteLine();

            for (var i = 0; i < plan.ToRename.Count; i++)
            {
                var item = plan.ToRename[i];
                var isLast = i == plan.ToRename.Count - 1;
                var branch = isLast ? "└─ " : "├─ ";
                var cont = isLast ? "   " : "│  ";

                WriteColored(branch, ConsoleColor.DarkGray);
                if (item.DetectedKind == MediaKind.Tv)
                    WriteColored("[TV]    ", ConsoleColor.Cyan);
                else
                    WriteColored("[MOVIE] ", ConsoleColor.Magenta);

                WriteColored($"[{item.MatchSource,-6}] ", ConsoleColor.DarkGray);
                WriteColored(item.Source.Name, ConsoleColor.Gray);
                Console.WriteLine();

                WriteColored(cont + "                → ", ConsoleColor.DarkGray);
                WriteColored(Path.GetFileName(item.DestinationPath), ConsoleColor.Green);
                Console.WriteLine();
            }
            Console.WriteLine();
        }

        foreach (var item in plan.Unchanged)
        {
            WriteColored("[OK]       ", ConsoleColor.DarkGray);
            Console.WriteLine($"Already named: {item.Source.Name}");
        }

        foreach (var item in plan.Skipped)
        {
            WriteColored("[SKIP]     ", ConsoleColor.DarkYellow);
            Console.WriteLine($"{item.Source.Name} ({item.Reason})");
        }

        foreach (var item in plan.Conflicts)
        {
            WriteColored("[CONFLICT] ", ConsoleColor.DarkYellow);
            Console.WriteLine($"{item.Source.Name} -> {Path.GetFileName(item.DestinationPath)} ({item.Reason})");
        }
    }
}

public sealed class ConsoleMatchPicker : IMatchPicker
{
    public CandidateChoice<MovieCandidate> PickMovie(string queryTitle, int? year, IReadOnlyList<MovieCandidate> candidates)
    {
        var queryLabel = year is not null ? $"{queryTitle} ({year})" : queryTitle;
        var labels = candidates.Select(c =>
        {
            var titlePart = c.Year is not null ? $"{c.Title} ({c.Year})" : c.Title;
            return (Title: titlePart, Tag: c.Source);
        }).ToList();

        var selection = PromptSelection("MOVIE", queryLabel, labels, queryLabel);

        return selection switch
        {
            var n when n >= 1 && n <= candidates.Count => new CandidateChoice<MovieCandidate>(PickerAction.Selected, candidates[n - 1]),
            var n when n == candidates.Count + 1 => new CandidateChoice<MovieCandidate>(PickerAction.UseParsed),
            _ => new CandidateChoice<MovieCandidate>(PickerAction.Skip)
        };
    }

    public CandidateChoice<TvShowCandidate> PickTvShow(string queryTitle, int? year, IReadOnlyList<TvShowCandidate> candidates)
    {
        var queryLabel = year is not null ? $"{queryTitle} ({year})" : queryTitle;
        var labels = candidates.Select(c =>
        {
            var titlePart = c.PremieredYear is not null ? $"{c.Name} ({c.PremieredYear})" : c.Name;
            var tag = string.IsNullOrWhiteSpace(c.Country) ? c.Source : $"{c.Country} · {c.Source}";
            return (Title: titlePart, Tag: tag);
        }).ToList();

        var selection = PromptSelection("TV", queryLabel, labels, queryTitle);

        return selection switch
        {
            var n when n >= 1 && n <= candidates.Count => new CandidateChoice<TvShowCandidate>(PickerAction.Selected, candidates[n - 1]),
            var n when n == candidates.Count + 1 => new CandidateChoice<TvShowCandidate>(PickerAction.UseParsed),
            _ => new CandidateChoice<TvShowCandidate>(PickerAction.Skip)
        };
    }

    private static int PromptSelection(
        string kind,
        string queryLabel,
        IReadOnlyList<(string Title, string Tag)> candidates,
        string parsedLabel)
    {
        var useParsedIndex = candidates.Count + 1;
        var skipIndex = candidates.Count + 2;

        Console.WriteLine();
        ConsoleUi.WriteColored("┌─ ", ConsoleColor.DarkGray);
        ConsoleUi.WriteColored($"Multiple {kind} matches for ", ConsoleColor.Yellow);
        ConsoleUi.WriteColored($"\"{queryLabel}\"", ConsoleColor.White);
        Console.WriteLine();

        for (var i = 0; i < candidates.Count; i++)
        {
            ConsoleUi.WriteColored("│  ", ConsoleColor.DarkGray);
            ConsoleUi.WriteColored($"{i + 1}) ", ConsoleColor.Cyan);
            ConsoleUi.WriteColored(candidates[i].Title, ConsoleColor.White);
            ConsoleUi.WriteColored($"  [{candidates[i].Tag}]", ConsoleColor.DarkGray);
            Console.WriteLine();
        }

        ConsoleUi.WriteColored("│  ", ConsoleColor.DarkGray);
        ConsoleUi.WriteColored($"{useParsedIndex}) ", ConsoleColor.DarkYellow);
        ConsoleUi.WriteColored($"Use parsed name: \"{parsedLabel}\"", ConsoleColor.Gray);
        Console.WriteLine();

        ConsoleUi.WriteColored("│  ", ConsoleColor.DarkGray);
        ConsoleUi.WriteColored($"{skipIndex}) ", ConsoleColor.DarkYellow);
        ConsoleUi.WriteColored("Skip", ConsoleColor.Gray);
        Console.WriteLine();

        while (true)
        {
            ConsoleUi.WriteColored("└─ ", ConsoleColor.DarkGray);
            ConsoleUi.WriteColored($"Select [1-{skipIndex}, Enter for 1]: ", ConsoleColor.White);
            var input = Console.ReadLine()?.Trim();

            if (string.IsNullOrEmpty(input))
                return 1;

            if (int.TryParse(input, out var choice) && choice >= 1 && choice <= skipIndex)
                return choice;

            ConsoleUi.WriteColored("   Invalid selection. ", ConsoleColor.DarkRed);
            Console.WriteLine();
        }
    }
}

public sealed class ConsoleProgressRenderer
{
    private bool _inFileCard;
    private bool _hasActiveProgressLine;
    private int _lastLineLength;
    private TranscodeStage? _lastLoggedStage;
    private double _lastRedirectedPercent = -10;
    private TimeSpan _lastRedirectedElapsed = TimeSpan.MinValue;

    public void OnFileStart(TranscodeFileHeader header)
    {
        FinishProgressLine();
        _inFileCard = true;
        _lastLoggedStage = null;
        _lastRedirectedPercent = -10;
        _lastRedirectedElapsed = TimeSpan.MinValue;

        ConsoleUi.WriteColored("┌─ ", ConsoleColor.DarkGray);
        ConsoleUi.WriteColored($"[{header.Index}/{header.Total}] ", ConsoleColor.Cyan);
        ConsoleUi.WriteColored(header.FileName, ConsoleColor.White);
        Console.WriteLine();

        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(header.Probe.VideoCodec))
        {
            metaParts.Add(string.IsNullOrWhiteSpace(header.Probe.PixelFormat)
                ? header.Probe.VideoCodec
                : $"{header.Probe.VideoCodec}/{header.Probe.PixelFormat}");
        }
        if (header.Probe.Width is not null && header.Probe.Height is not null)
            metaParts.Add($"{header.Probe.Width}x{header.Probe.Height}");
        if (header.Probe.Duration is not null)
            metaParts.Add(Transcoder.FormatDuration(header.Probe.Duration.Value));

        ConsoleUi.WriteColored("│  ", ConsoleColor.DarkGray);
        if (metaParts.Count > 0)
        {
            ConsoleUi.WriteColored(string.Join(" • ", metaParts), ConsoleColor.Gray);
            ConsoleUi.WriteColored("  →  ", ConsoleColor.DarkGray);
        }
        ConsoleUi.WriteColored(header.EncoderSummary, ConsoleColor.DarkCyan);
        Console.WriteLine();
    }

    public void OnProgress(TranscodeProgress progress)
    {
        if (Console.IsOutputRedirected)
        {
            var pct = progress.Percent ?? 0;
            var stageChanged = _lastLoggedStage != progress.Stage;
            var enoughDelta = pct - _lastRedirectedPercent >= 5.0 ||
                              (progress.Elapsed - _lastRedirectedElapsed) >= TimeSpan.FromSeconds(2);
            if (!progress.IsFinished && !stageChanged && !enoughDelta)
                return;

            _lastLoggedStage = progress.Stage;
            _lastRedirectedPercent = pct;
            _lastRedirectedElapsed = progress.Elapsed;
            Console.WriteLine(BuildPlainLine(progress, barWidth: 26));
            return;
        }

        if (_lastLoggedStage is not null && _lastLoggedStage != progress.Stage)
            FinishProgressLine();

        _lastLoggedStage = progress.Stage;

        var width = GetWindowWidth();
        var barWidth = Math.Clamp(width - 66, 12, 30);

        var stageLabel = progress.Stage == TranscodeStage.Encode ? "Encode" : "Remux ";
        var pctValue = progress.Percent;
        var pctText = pctValue is not null ? $"{pctValue.Value,5:F1}%" : "  ---%";
        var filled = pctValue is not null
            ? (int)Math.Round(pctValue.Value / 100.0 * barWidth)
            : (int)(progress.Frame % Math.Max(1, barWidth));
        filled = Math.Clamp(filled, 0, barWidth);

        var fpsText = progress.Fps > 0 ? $"{progress.Fps,5:F0} fps" : "  --- fps";
        var speedText = progress.Speed > 0 ? $"{progress.Speed,4:F1}x" : " ---x";
        var elapsedText = Transcoder.FormatClock(progress.Elapsed);
        var etaText = progress.IsFinished
            ? "Done    "
            : progress.EstimatedRemaining is not null
                ? $"ETA {Transcoder.FormatClock(progress.EstimatedRemaining.Value)}"
                : "ETA --:--";

        Console.Write('\r');
        var written = 0;

        written += WriteSegment("│  ", ConsoleColor.DarkGray);
        written += WriteSegment(stageLabel + " ", ConsoleColor.Cyan);
        written += WriteSegment("[", ConsoleColor.DarkGray);
        written += WriteSegment(new string('█', filled), progress.IsFinished ? ConsoleColor.Green : ConsoleColor.DarkGreen);
        written += WriteSegment(new string('░', barWidth - filled), ConsoleColor.DarkGray);
        written += WriteSegment("] ", ConsoleColor.DarkGray);
        written += WriteSegment(pctText, progress.IsFinished ? ConsoleColor.Green : ConsoleColor.White);
        written += WriteSegment(" │ ", ConsoleColor.DarkGray);
        written += WriteSegment(fpsText, ConsoleColor.Gray);
        written += WriteSegment(" │ ", ConsoleColor.DarkGray);
        written += WriteSegment(speedText, ConsoleColor.Cyan);
        written += WriteSegment(" │ ", ConsoleColor.DarkGray);
        written += WriteSegment(elapsedText, ConsoleColor.Gray);
        written += WriteSegment(" │ ", ConsoleColor.DarkGray);
        written += WriteSegment(etaText, progress.IsFinished ? ConsoleColor.Green : ConsoleColor.Yellow);

        if (_lastLineLength > written)
            Console.Write(new string(' ', _lastLineLength - written));

        _lastLineLength = written;
        _hasActiveProgressLine = true;

        if (progress.IsFinished)
            FinishProgressLine();
    }

    public void Log(string message, LogKind kind)
    {
        FinishProgressLine();

        var prefix = _inFileCard
            ? kind is LogKind.Success or LogKind.Error ? "└─ " : "   "
            : string.Empty;

        if (kind is LogKind.Success or LogKind.Error)
            _inFileCard = false;

        var writer = kind == LogKind.Error ? Console.Error : Console.Out;
        if (!string.IsNullOrEmpty(prefix))
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            writer.Write(prefix);
        }

        Console.ForegroundColor = kind switch
        {
            LogKind.Info => ConsoleColor.Cyan,
            LogKind.Success => ConsoleColor.Green,
            LogKind.Skip or LogKind.Warning => ConsoleColor.DarkYellow,
            LogKind.Delete => ConsoleColor.DarkGray,
            LogKind.Error => ConsoleColor.DarkRed,
            _ => ConsoleColor.Gray
        };
        writer.WriteLine(message);
        Console.ResetColor();
    }

    private void FinishProgressLine()
    {
        if (!_hasActiveProgressLine)
            return;

        Console.WriteLine();
        _hasActiveProgressLine = false;
        _lastLineLength = 0;
    }

    private static string BuildPlainLine(TranscodeProgress progress, int barWidth)
    {
        var stageLabel = progress.Stage == TranscodeStage.Encode ? "Encode" : "Remux ";
        var pctValue = progress.Percent;
        var pctText = pctValue is not null ? $"{pctValue.Value,5:F1}%" : "  ---%";
        var filled = pctValue is not null ? Math.Clamp((int)Math.Round(pctValue.Value / 100.0 * barWidth), 0, barWidth) : 0;
        var bar = new string('█', filled) + new string('░', barWidth - filled);
        var fpsText = progress.Fps > 0 ? $"{progress.Fps,5:F0} fps" : "  --- fps";
        var speedText = progress.Speed > 0 ? $"{progress.Speed,4:F1}x" : " ---x";
        var elapsedText = Transcoder.FormatClock(progress.Elapsed);
        var etaText = progress.IsFinished
            ? "Done"
            : progress.EstimatedRemaining is not null
                ? $"ETA {Transcoder.FormatClock(progress.EstimatedRemaining.Value)}"
                : "ETA --:--";

        return $"│  {stageLabel} [{bar}] {pctText} │ {fpsText} │ {speedText} │ {elapsedText} │ {etaText}";
    }

    private static int GetWindowWidth()
    {
        try
        {
            var w = Console.WindowWidth;
            return w > 40 ? w : 100;
        }
        catch
        {
            return 100;
        }
    }

    private static int WriteSegment(string text, ConsoleColor color)
    {
        Console.ForegroundColor = color;
        Console.Write(text);
        Console.ResetColor();
        return text.Length;
    }
}
