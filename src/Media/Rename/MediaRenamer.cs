using Media.Common;

namespace Media.Rename;

public enum RenameStatus { Ready, Unchanged, Skipped, Conflict }

public sealed record RenameOptions(
    string InputPath,
    MediaKind ForcedKind = MediaKind.Auto,
    bool Recurse = false,
    bool Overwrite = false,
    bool Offline = false,
    bool DryRun = false,
    IReadOnlySet<string>? VideoExtensions = null,
    bool UpdateTitle = true);

public sealed record RenameItem(
    FileInfo Source,
    string DestinationPath,
    MediaKind DetectedKind,
    string MatchSource,
    RenameStatus Status,
    string? Reason = null);

public sealed record RenamePlan(
    IReadOnlyList<RenameItem> ToRename,
    IReadOnlyList<RenameItem> Unchanged,
    IReadOnlyList<RenameItem> Skipped,
    IReadOnlyList<RenameItem> Conflicts);

public sealed record RenameResult(
    int Renamed,
    int Unchanged,
    int Skipped,
    int Conflicts,
    int Failed);

public sealed class MediaRenamer(
    RenameOptions options,
    IMetadataLookup metadata,
    Action<string, LogKind> log,
    ITitleUpdater? titleUpdater = null)
{
    public static readonly IReadOnlySet<string> DefaultVideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts"
    };

    public static IReadOnlySet<string> ResolveExtensions(string[]? configured)
    {
        if (configured is null || configured.Length == 0)
            return DefaultVideoExtensions;

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ext in configured)
        {
            var trimmed = ext.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            set.Add(trimmed.StartsWith('.') ? trimmed : "." + trimmed);
        }

        return set.Count > 0 ? set : DefaultVideoExtensions;
    }

    public async Task<RenamePlan> CreatePlanAsync(CancellationToken ct = default)
    {
        var extensions = options.VideoExtensions ?? DefaultVideoExtensions;

        List<FileInfo> sources;
        if (File.Exists(options.InputPath))
        {
            sources = [new FileInfo(options.InputPath)];
        }
        else if (Directory.Exists(options.InputPath))
        {
            var searchOption = options.Recurse ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            sources = new DirectoryInfo(options.InputPath)
                .EnumerateFiles("*", searchOption)
                .Where(f => extensions.Contains(f.Extension))
                .OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else
        {
            throw new DirectoryNotFoundException($"path not found: {options.InputPath}");
        }

        var toRename = new List<RenameItem>();
        var unchanged = new List<RenameItem>();
        var skipped = new List<RenameItem>();
        var conflicts = new List<RenameItem>();
        var plannedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in sources)
        {
            var parsed = MediaParser.Parse(file.FullName, options.ForcedKind);
            string newFileName;
            string matchSource;

            if (parsed.Kind == MediaKind.Tv && parsed.Season is not null && parsed.Episode is not null)
            {
                var tvMatch = options.Offline
                    ? null
                    : await metadata.LookupTvEpisodeAsync(
                        parsed.QueryTitle,
                        parsed.Year,
                        parsed.Season.Value,
                        parsed.Episode.Value,
                        parsed.EndEpisode,
                        ct);

                if (tvMatch?.Skipped == true)
                {
                    skipped.Add(new RenameItem(file, file.FullName, parsed.Kind, "Skipped", RenameStatus.Skipped, "Skipped by user"));
                    continue;
                }

                var showTitle = tvMatch?.ShowTitle ?? parsed.QueryTitle;
                var epTitle = tvMatch?.EpisodeTitle ?? parsed.EpisodeTitle;
                matchSource = tvMatch?.Source ?? "Parsed";
                newFileName = MediaParser.FormatTvFileName(
                    showTitle,
                    parsed.Season.Value,
                    parsed.Episode.Value,
                    parsed.EndEpisode,
                    epTitle,
                    file.Extension);
            }
            else
            {
                var movieMatch = options.Offline
                    ? null
                    : await metadata.LookupMovieAsync(parsed.QueryTitle, parsed.Year, ct);

                if (movieMatch?.Skipped == true)
                {
                    skipped.Add(new RenameItem(file, file.FullName, parsed.Kind, "Skipped", RenameStatus.Skipped, "Skipped by user"));
                    continue;
                }

                var movieTitle = movieMatch?.Title ?? parsed.QueryTitle;
                var movieYear = movieMatch?.Year ?? parsed.Year;
                matchSource = movieMatch?.Source ?? "Parsed";
                newFileName = MediaParser.FormatMovieFileName(movieTitle, movieYear, file.Extension);
            }

            if (string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(newFileName)))
            {
                conflicts.Add(new RenameItem(file, file.FullName, parsed.Kind, matchSource, RenameStatus.Conflict, "Could not determine title"));
                continue;
            }

            var directory = file.DirectoryName ?? Directory.GetCurrentDirectory();
            var destPath = Path.Combine(directory, newFileName);

            if (string.Equals(file.FullName, destPath, StringComparison.Ordinal))
            {
                unchanged.Add(new RenameItem(file, destPath, parsed.Kind, matchSource, RenameStatus.Unchanged));
                continue;
            }

            var isCaseOnlyChange = string.Equals(file.FullName, destPath, StringComparison.OrdinalIgnoreCase);
            var duplicateTarget = !plannedDestinations.Add(destPath);
            var existsOnDisk = !isCaseOnlyChange && File.Exists(destPath);

            if (duplicateTarget)
            {
                conflicts.Add(new RenameItem(file, destPath, parsed.Kind, matchSource, RenameStatus.Conflict, "Duplicate target filename"));
            }
            else if (existsOnDisk && !options.Overwrite)
            {
                conflicts.Add(new RenameItem(file, destPath, parsed.Kind, matchSource, RenameStatus.Conflict, "Target already exists"));
            }
            else
            {
                toRename.Add(new RenameItem(file, destPath, parsed.Kind, matchSource, RenameStatus.Ready));
            }
        }

        return new RenamePlan(toRename, unchanged, skipped, conflicts);
    }

    public RenameResult Execute(RenamePlan plan)
    {
        int renamed = 0, failed = 0;

        foreach (var item in plan.ToRename)
        {
            if (options.DryRun)
            {
                log($"[DRY-RUN] {item.Source.Name} -> {Path.GetFileName(item.DestinationPath)}", LogKind.Info);
                renamed++;
                continue;
            }

            try
            {
                var isCaseOnlyChange = string.Equals(item.Source.FullName, item.DestinationPath, StringComparison.OrdinalIgnoreCase);
                if (isCaseOnlyChange)
                {
                    var tempPath = item.Source.FullName + $".rename-tmp-{Guid.NewGuid():N}";
                    File.Move(item.Source.FullName, tempPath);
                    File.Move(tempPath, item.DestinationPath);
                }
                else
                {
                    File.Move(item.Source.FullName, item.DestinationPath, overwrite: options.Overwrite);
                }

                log($"[OK] {item.Source.Name} -> {Path.GetFileName(item.DestinationPath)}", LogKind.Success);
                renamed++;

                if (options.UpdateTitle && MkvTitleUpdater.IsMkv(item.DestinationPath))
                {
                    var updater = titleUpdater ?? new MkvTitleUpdater();
                    var title = Path.GetFileNameWithoutExtension(item.DestinationPath);
                    var (ok, method, err) = updater.SetTitle(item.DestinationPath, title);
                    if (ok && method is not null)
                    {
                        log($"[META] Title set to \"{title}\" ({method})", LogKind.Info);
                    }
                    else if (!ok)
                    {
                        log($"[WARN] Renamed, but failed to update MKV title: {err}", LogKind.Warning);
                    }
                }
            }
            catch (Exception ex)
            {
                log($"[FAIL] {item.Source.Name}: {ex.Message}", LogKind.Error);
                failed++;
            }
        }

        return new RenameResult(renamed, plan.Unchanged.Count, plan.Skipped.Count, plan.Conflicts.Count, failed);
    }
}
