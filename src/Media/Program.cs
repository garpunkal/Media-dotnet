using System.Runtime.InteropServices;
using System.Text;
using Media.Common;
using Media.Remux;
using Media.Rename;
using Media.Transcode;

Console.OutputEncoding = Encoding.UTF8;

const string MainHelp = """
Usage: Media [command] [path] [options]

Unified media CLI combining FileBot-style renaming, lossless MP4->MKV remuxing,
and hardware-accelerated 8-bit H.264 transcoding (Qualcomm Adreno VPU / libx264).

Running 'Media' with no command (or double-clicking Media.exe) runs the full 'run' pipeline.

Commands:
  run        (default) Full pipeline: rename -> remux (.mp4) -> transcode (non-H.264 .mkv)
  rename     Detect TV/movies, match titles online, rename in place & set MKV title
  remux      Losslessly remux .mp4 files to .mkv (-c copy, first English audio)
  transcode  Transcode .mkv files (e.g. 10-bit HEVC) to 8-bit H.264 .mkv with ETA

Run 'Media <command> --help' for command-specific options.
Config file: media.json alongside Media.exe.
""";

var config = MediaConfig.Load(AppContext.BaseDirectory);
int exitCode;

if (args.Length == 0)
{
    exitCode = await RunPipelineCommandAsync([], config);
}
else if (args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(MainHelp);
    exitCode = 0;
}
else
{
    var command = args[0].ToLowerInvariant();
    var subArgs = args[1..];

    exitCode = command switch
    {
        "run" or "pipeline" or "all" => await RunPipelineCommandAsync(subArgs, config),
        "rename" => await RunRenameCommandAsync(subArgs, config),
        "remux" => RunRemuxCommand(subArgs, config),
        "transcode" => RunTranscodeCommand(subArgs, config),
        _ when args[0].StartsWith('-') || File.Exists(args[0]) || Directory.Exists(args[0]) =>
            await RunPipelineCommandAsync(args, config),
        _ => ConsoleUi.Fail($"unknown command or path not found: {args[0]} (run 'Media --help' for usage)")
    };
}

if (WasLaunchedInOwnConsoleWindow())
{
    Console.WriteLine();
    Console.Write("Press any key to exit...");
    Console.ReadKey(intercept: true);
}

return exitCode;

static int RunRemuxCommand(string[] args, MediaConfig config)
{
    const string Help = """
    Usage: Media remux [path] [options]

    Losslessly remuxes MP4 files in <path> (default: current directory) to MKV
    using ffmpeg (-c copy) with first English audio passthrough, no subtitles,
    and MKV title metadata matching the filename.

    Options:
      -o, --output <dir>     Output directory (default: C:\Converted, or media.json)
      -l, --lang <code>      Preferred audio language ISO code (default: eng)
          --no-title         Do not set MKV title metadata
      -r, --recurse          Search subdirectories for .mp4 files
      -f, --overwrite        Overwrite existing .mkv files in output directory
      -d, --delete-source    Delete original .mp4 file after a successful remux
      -n, --dry-run          Show what would happen without remuxing or deleting anything
      -c, --confirm          Ask for confirmation before making changes
      -h, --help             Show this help
    """;

    string? inputPath = null, outputOverride = null, langOverride = null;
    bool recurse = false, overwrite = false, deleteSource = false, dryRun = false, confirm = false;
    bool? updateTitleOverride = null;

    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "-h" or "--help": Console.WriteLine(Help); return 0;
            case "-r" or "--recurse": recurse = true; break;
            case "-f" or "--overwrite": overwrite = true; break;
            case "-d" or "--delete-source": deleteSource = true; break;
            case "-n" or "--dry-run": dryRun = true; break;
            case "-c" or "--confirm": confirm = true; break;
            case "--no-title": updateTitleOverride = false; break;
            case "-o" or "--output":
                if (++i >= args.Length) return ConsoleUi.Fail("--output requires a value");
                outputOverride = args[i];
                break;
            case "-l" or "--lang":
                if (++i >= args.Length) return ConsoleUi.Fail("--lang requires a value");
                langOverride = args[i];
                break;
            case var a when a.StartsWith('-'): return ConsoleUi.Fail($"unknown option: {a}");
            default:
                if (inputPath is not null) return ConsoleUi.Fail("only one path may be given");
                inputPath = args[i];
                break;
        }
    }

    var fullInput = Path.GetFullPath(inputPath ?? Directory.GetCurrentDirectory());
    if (!File.Exists(fullInput) && !Directory.Exists(fullInput))
        return ConsoleUi.Fail($"path not found: {fullInput}");

    var outputDir = Path.GetFullPath(outputOverride ?? config.OutputDirectory ?? MediaConfig.DefaultOutputDirectory);
    var language = langOverride ?? config.PreferredLanguage ?? MediaConfig.DefaultLanguage;
    var updateTitle = updateTitleOverride ?? config.UpdateTitle ?? true;

    var remuxer = new Remuxer(
        new RemuxOptions(fullInput, outputDir, language, recurse, overwrite, deleteSource, dryRun, updateTitle),
        ConsoleUi.Log);

    var plan = remuxer.CreatePlan();
    Console.WriteLine($"{fullInput} -> {outputDir}: {plan.ToConvert.Count} to remux, {plan.Skipped.Count} skipped.");

    if (plan.ToConvert.Count == 0)
    {
        if (plan.Skipped.Count > 0)
            remuxer.Execute(plan);
        else
            Console.WriteLine("nothing to do.");
        return 0;
    }

    if (!dryRun && confirm && !ConfirmAction("Continue?"))
        return 1;

    RemuxResult result;
    try
    {
        result = remuxer.Execute(plan);
    }
    catch (Exception ex)
    {
        return ConsoleUi.Fail(ex.Message);
    }

    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine($"{(dryRun ? "(dry run) " : "")}remuxed {result.Converted}, skipped {result.Skipped}, deleted {result.Deleted}, failed {result.Failed}");
    Console.ResetColor();
    return result.Failed > 0 ? 1 : 0;
}

static int RunTranscodeCommand(string[] args, MediaConfig config)
{
    const string Help = """
    Usage: Media transcode [path] [options]

    Transcodes MKV files in <path> (default: current directory) to 8-bit H.264 MKV
    using Windows Media Foundation hardware encoding (Qualcomm Adreno VPU on Snapdragon X Elite)
    or CPU libx264, with first English audio passthrough, live progress/ETA, and MKV title metadata.
    Files already encoded in 8-bit H.264 are skipped unless --all or --force is supplied.

    Options:
      -o, --output <dir>     Output directory (default: C:\Converted, or media.json)
      -l, --lang <code>      Preferred audio language ISO code (default: eng)
      -e, --encoder <hw|cpu> Video encoder: hw (h264_mf + d3d11va, default on Windows) or cpu (libx264)
      -q, --quality <0-100>  Hardware encoder quality; higher is better (default: 80)
          --crf <0-51>       CPU libx264 CRF quality; lower is better (default: 18)
      -p, --preset <name>    CPU libx264 speed preset: ultrafast..veryslow (default: medium)
      -s, --keep-subs        Keep subtitle streams instead of stripping them
      -a, --all              Transcode even if video is already 8-bit H.264
          --force            Force transcode (even if already 8-bit H.264 and overwrite existing output)
          --no-title         Do not set MKV title metadata
      -r, --recurse          Search subdirectories for .mkv files
      -f, --overwrite        Overwrite existing .mkv files in output directory
      -d, --delete-source    Delete original .mkv file after a successful transcode
      -n, --dry-run          Show what would happen without transcoding or deleting anything
      -c, --confirm          Ask for confirmation before making changes
      -h, --help             Show this help
    """;

    string? inputPath = null, outputOverride = null, langOverride = null, presetOverride = null, encoderOverride = null;
    int? qualityOverride = null, crfOverride = null;
    bool? keepSubsOverride = null, updateTitleOverride = null;
    bool includeH264 = false, recurse = false, overwrite = false, deleteSource = false, dryRun = false, confirm = false;

    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "-h" or "--help": Console.WriteLine(Help); return 0;
            case "-s" or "--keep-subs": keepSubsOverride = true; break;
            case "-a" or "--all": includeH264 = true; break;
            case "--force": includeH264 = true; overwrite = true; break;
            case "--no-title": updateTitleOverride = false; break;
            case "-r" or "--recurse": recurse = true; break;
            case "-f" or "--overwrite": overwrite = true; break;
            case "-d" or "--delete-source": deleteSource = true; break;
            case "-n" or "--dry-run": dryRun = true; break;
            case "-c" or "--confirm": confirm = true; break;
            case "-o" or "--output":
                if (++i >= args.Length) return ConsoleUi.Fail("--output requires a value");
                outputOverride = args[i];
                break;
            case "-l" or "--lang":
                if (++i >= args.Length) return ConsoleUi.Fail("--lang requires a value");
                langOverride = args[i];
                break;
            case "-e" or "--encoder":
                if (++i >= args.Length) return ConsoleUi.Fail("--encoder requires a value");
                if (!Transcoder.TryParseEncoder(args[i], out _))
                    return ConsoleUi.Fail($"invalid encoder '{args[i]}'. Valid values: hw, cpu");
                encoderOverride = args[i];
                break;
            case "-q" or "--quality":
                if (++i >= args.Length) return ConsoleUi.Fail("--quality requires a value");
                if (!int.TryParse(args[i], out var parsedQuality) || parsedQuality is < 0 or > 100)
                    return ConsoleUi.Fail("--quality must be an integer between 0 and 100");
                qualityOverride = parsedQuality;
                break;
            case "--crf":
                if (++i >= args.Length) return ConsoleUi.Fail("--crf requires a value");
                if (!int.TryParse(args[i], out var parsedCrf) || parsedCrf is < 0 or > 51)
                    return ConsoleUi.Fail("--crf must be an integer between 0 and 51");
                crfOverride = parsedCrf;
                break;
            case "-p" or "--preset":
                if (++i >= args.Length) return ConsoleUi.Fail("--preset requires a value");
                if (!Transcoder.ValidPresets.Contains(args[i]))
                    return ConsoleUi.Fail($"invalid preset '{args[i]}'. Valid values: {string.Join(", ", Transcoder.ValidPresets)}");
                presetOverride = args[i].ToLowerInvariant();
                break;
            case var a when a.StartsWith('-'): return ConsoleUi.Fail($"unknown option: {a}");
            default:
                if (inputPath is not null) return ConsoleUi.Fail("only one path may be given");
                inputPath = args[i];
                break;
        }
    }

    var fullInput = Path.GetFullPath(inputPath ?? Directory.GetCurrentDirectory());
    if (!File.Exists(fullInput) && !Directory.Exists(fullInput))
        return ConsoleUi.Fail($"path not found: {fullInput}");

    var outputDir = Path.GetFullPath(outputOverride ?? config.OutputDirectory ?? MediaConfig.DefaultOutputDirectory);
    var language = langOverride ?? config.PreferredLanguage ?? MediaConfig.DefaultLanguage;
    var quality = qualityOverride ?? config.Quality ?? MediaConfig.DefaultQuality;
    var crf = crfOverride ?? config.Crf ?? MediaConfig.DefaultCrf;
    var preset = presetOverride ?? config.Preset ?? MediaConfig.DefaultPreset;
    var keepSubs = keepSubsOverride ?? config.KeepSubtitles ?? false;
    var updateTitle = updateTitleOverride ?? config.UpdateTitle ?? true;

    if (!Transcoder.TryParseEncoder(encoderOverride ?? config.Encoder, out var encoder))
        return ConsoleUi.Fail($"invalid Encoder in media.json ('{config.Encoder}'); valid values: hw, cpu");
    if (quality is < 0 or > 100)
        return ConsoleUi.Fail($"invalid Quality in media.json ({quality}); must be between 0 and 100");
    if (crf is < 0 or > 51)
        return ConsoleUi.Fail($"invalid Crf in media.json ({crf}); must be between 0 and 51");
    if (!Transcoder.ValidPresets.Contains(preset))
        return ConsoleUi.Fail($"invalid Preset in media.json ('{preset}')");

    var ui = new ConsoleProgressRenderer();
    var transcoder = new Transcoder(
        new TranscodeOptions(fullInput, outputDir, language, encoder, quality, crf, preset, keepSubs, includeH264, recurse, overwrite, deleteSource, dryRun, updateTitle),
        ui.Log,
        ui.OnFileStart,
        ui.OnProgress);

    var plan = transcoder.CreatePlan();
    Console.WriteLine($"{fullInput} -> {outputDir}: {plan.ToConvert.Count} candidate(s), {plan.Skipped.Count} already in output.");

    if (plan.ToConvert.Count == 0)
    {
        if (plan.Skipped.Count > 0)
            transcoder.Execute(plan);
        else
            Console.WriteLine("nothing to do.");
        return 0;
    }

    if (!dryRun && confirm && !ConfirmAction("Continue?"))
        return 1;

    TranscodeResult result;
    try
    {
        result = transcoder.Execute(plan);
    }
    catch (Exception ex)
    {
        return ConsoleUi.Fail(ex.Message);
    }

    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine($"{(dryRun ? "(dry run) " : "")}transcoded {result.Converted}, skipped {result.Skipped}, deleted {result.Deleted}, failed {result.Failed}");
    Console.ResetColor();
    return result.Failed > 0 ? 1 : 0;
}

static async Task<int> RunRenameCommandAsync(string[] args, MediaConfig config)
{
    const string Help = """
    Usage: Media rename [path] [options]

    FileBot-style media renamer for TV episodes and movies in <path> (default: current directory).
    Auto-detects TV episodes and movies, looks up official titles online (TVmaze for TV,
    iTunes for movies, or TMDB when configured), prompts if multiple close matches exist,
    previews a side-by-side rename table, renames in place, and sets MKV title metadata.

    Formats:
      Movies:       Movie Name (2026).mkv
      TV Episodes:  Show Name - 1x01 - Episode Title.mkv

    Options:
      -m, --mode <auto|tv|movie>  Override auto-detection (default: auto)
          --tmdb-key <key>        TMDB v3 API key (or set TmdbApiKey in media.json / TMDB_API_KEY env)
          --choose                Always prompt when multiple online matches are found
          --no-title              Skip updating MKV title metadata after renaming
          --offline               Skip online metadata lookups and format from filename only
      -r, --recurse               Search subdirectories for video files
      -f, --overwrite             Overwrite existing files on conflict
      -y, --yes                   Auto-pick top match and rename without prompting
      -n, --dry-run               Preview renames without modifying anything
      -h, --help                  Show this help
    """;

    string? inputPath = null, tmdbKeyOverride = null;
    MediaKind forcedKind = MediaKind.Auto;
    bool recurse = false, overwrite = false, offline = false, autoYes = false, dryRun = false, alwaysChoose = false;
    bool? updateTitleOverride = null;

    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "-h" or "--help": Console.WriteLine(Help); return 0;
            case "-r" or "--recurse": recurse = true; break;
            case "-f" or "--overwrite": overwrite = true; break;
            case "--choose": alwaysChoose = true; break;
            case "--no-title": updateTitleOverride = false; break;
            case "--offline": offline = true; break;
            case "-y" or "--yes": autoYes = true; break;
            case "-n" or "--dry-run": dryRun = true; break;
            case "-m" or "--mode":
                if (++i >= args.Length) return ConsoleUi.Fail("--mode requires a value");
                forcedKind = args[i].Trim().ToLowerInvariant() switch
                {
                    "auto" => MediaKind.Auto,
                    "tv" or "show" or "episode" => MediaKind.Tv,
                    "movie" or "film" => MediaKind.Movie,
                    _ => (MediaKind)(-1)
                };
                if ((int)forcedKind == -1) return ConsoleUi.Fail($"invalid mode '{args[i]}'. Valid values: auto, tv, movie");
                break;
            case "--tmdb-key":
                if (++i >= args.Length) return ConsoleUi.Fail("--tmdb-key requires a value");
                tmdbKeyOverride = args[i];
                break;
            case var a when a.StartsWith('-'): return ConsoleUi.Fail($"unknown option: {a}");
            default:
                if (inputPath is not null) return ConsoleUi.Fail("only one path may be given");
                inputPath = args[i];
                break;
        }
    }

    var fullInput = Path.GetFullPath(inputPath ?? Directory.GetCurrentDirectory());
    if (!File.Exists(fullInput) && !Directory.Exists(fullInput))
        return ConsoleUi.Fail($"path not found: {fullInput}");

    var tmdbKey = tmdbKeyOverride ?? config.TmdbApiKey ?? Environment.GetEnvironmentVariable("TMDB_API_KEY");
    var extensions = MediaRenamer.ResolveExtensions(config.VideoExtensions);
    var updateTitle = updateTitleOverride ?? config.UpdateTitle ?? true;

    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("Media-dotnet/1.0");

    var canPrompt = !autoYes && !dryRun && !Console.IsInputRedirected;
    IMatchPicker? picker = canPrompt ? new ConsoleMatchPicker() : null;
    IMetadataLookup metadata = offline ? new OfflineMetadataLookup() : new OnlineMetadataLookup(http, tmdbKey, picker, alwaysChoose);

    var renamer = new MediaRenamer(
        new RenameOptions(fullInput, forcedKind, recurse, overwrite, offline, dryRun, extensions, updateTitle),
        metadata,
        ConsoleUi.Log);

    var providerLabel = offline ? "offline" : !string.IsNullOrWhiteSpace(tmdbKey) ? "TMDB + TVmaze/iTunes" : "TVmaze + iTunes";
    Console.ForegroundColor = ConsoleColor.DarkGray;
    Console.WriteLine($"Scanning {fullInput} ({providerLabel})...");
    Console.ResetColor();

    var plan = await renamer.CreatePlanAsync();

    if (plan.ToRename.Count == 0 && plan.Unchanged.Count == 0 && plan.Skipped.Count == 0 && plan.Conflicts.Count == 0)
    {
        Console.WriteLine("No video files found.");
        return 0;
    }

    ConsoleUi.PrintRenamePreview(plan);

    if (plan.ToRename.Count == 0)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"Nothing to rename ({plan.Unchanged.Count} already named, {plan.Skipped.Count} skipped, {plan.Conflicts.Count} conflict(s)).");
        Console.ResetColor();
        return plan.Conflicts.Count > 0 ? 1 : 0;
    }

    if (dryRun)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"(dry run) {plan.ToRename.Count} to rename, {plan.Unchanged.Count} unchanged, {plan.Skipped.Count} skipped, {plan.Conflicts.Count} conflict(s).");
        Console.ResetColor();
        return 0;
    }

    if (!autoYes && !ConfirmAction($"Rename {plan.ToRename.Count} file(s)?"))
        return 1;

    var result = renamer.Execute(plan);

    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine($"renamed {result.Renamed}, unchanged {result.Unchanged}, skipped {result.Skipped}, conflicts {result.Conflicts}, failed {result.Failed}");
    Console.ResetColor();
    return result.Failed > 0 ? 1 : 0;
}

static async Task<int> RunPipelineCommandAsync(string[] args, MediaConfig config)
{
    const string Help = """
    Usage: Media run [path] [options]

    All-in-one pipeline for <path> (default: current directory):
      1. Rename     Auto-detect TV/movies, match titles online, rename in place & set MKV title
      2. Remux      Losslessly remux .mp4 files to .mkv in <output>
      3. Transcode  Transcode non-8-bit-H.264 .mkv files to 8-bit H.264 .mkv in <output>

    Options:
      -o, --output <dir>          Output directory (default: C:\Converted, or media.json)
      -l, --lang <code>           Preferred audio language ISO code (default: eng)
      -e, --encoder <hw|cpu>      Transcode encoder: hw (default on Windows) or cpu (libx264)
      -q, --quality <0-100>       Hardware encoder quality (default: 80)
          --crf <0-51>            CPU libx264 CRF quality (default: 18)
      -p, --preset <name>         CPU libx264 speed preset (default: medium)
      -s, --keep-subs             Keep subtitle streams during transcode
          --force                 Force transcode (even if already 8-bit H.264 and overwrite existing output)
      -m, --mode <auto|tv|movie>  Override rename TV/movie auto-detection
          --tmdb-key <key>        TMDB v3 API key
          --choose                Always prompt when multiple rename matches are found
          --offline               Skip online metadata lookups during rename
          --no-title              Do not update MKV title metadata
      -r, --recurse               Search subdirectories
      -f, --overwrite             Overwrite existing files
      -d, --delete-source         Delete source files after successful remux/transcode
      -y, --yes                   Skip confirmation prompts
      -n, --dry-run               Preview all 3 stages without making changes
      -h, --help                  Show this help
    """;

    string? inputPath = null, outputOverride = null, langOverride = null, presetOverride = null, encoderOverride = null, tmdbKeyOverride = null;
    int? qualityOverride = null, crfOverride = null;
    bool? keepSubsOverride = null, updateTitleOverride = null;
    MediaKind forcedKind = MediaKind.Auto;
    bool recurse = false, overwrite = false, deleteSource = false, dryRun = false, autoYes = false, offline = false, alwaysChoose = false, forceTranscode = false;

    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "-h" or "--help": Console.WriteLine(Help); return 0;
            case "-s" or "--keep-subs": keepSubsOverride = true; break;
            case "--force": forceTranscode = true; break;
            case "--no-title": updateTitleOverride = false; break;
            case "--choose": alwaysChoose = true; break;
            case "--offline": offline = true; break;
            case "-r" or "--recurse": recurse = true; break;
            case "-f" or "--overwrite": overwrite = true; break;
            case "-d" or "--delete-source": deleteSource = true; break;
            case "-y" or "--yes": autoYes = true; break;
            case "-n" or "--dry-run": dryRun = true; break;
            case "-o" or "--output":
                if (++i >= args.Length) return ConsoleUi.Fail("--output requires a value");
                outputOverride = args[i];
                break;
            case "-l" or "--lang":
                if (++i >= args.Length) return ConsoleUi.Fail("--lang requires a value");
                langOverride = args[i];
                break;
            case "-e" or "--encoder":
                if (++i >= args.Length) return ConsoleUi.Fail("--encoder requires a value");
                if (!Transcoder.TryParseEncoder(args[i], out _))
                    return ConsoleUi.Fail($"invalid encoder '{args[i]}'. Valid values: hw, cpu");
                encoderOverride = args[i];
                break;
            case "-q" or "--quality":
                if (++i >= args.Length) return ConsoleUi.Fail("--quality requires a value");
                if (!int.TryParse(args[i], out var parsedQuality) || parsedQuality is < 0 or > 100)
                    return ConsoleUi.Fail("--quality must be an integer between 0 and 100");
                qualityOverride = parsedQuality;
                break;
            case "--crf":
                if (++i >= args.Length) return ConsoleUi.Fail("--crf requires a value");
                if (!int.TryParse(args[i], out var parsedCrf) || parsedCrf is < 0 or > 51)
                    return ConsoleUi.Fail("--crf must be an integer between 0 and 51");
                crfOverride = parsedCrf;
                break;
            case "-p" or "--preset":
                if (++i >= args.Length) return ConsoleUi.Fail("--preset requires a value");
                if (!Transcoder.ValidPresets.Contains(args[i]))
                    return ConsoleUi.Fail($"invalid preset '{args[i]}'");
                presetOverride = args[i].ToLowerInvariant();
                break;
            case "-m" or "--mode":
                if (++i >= args.Length) return ConsoleUi.Fail("--mode requires a value");
                forcedKind = args[i].Trim().ToLowerInvariant() switch
                {
                    "auto" => MediaKind.Auto,
                    "tv" or "show" or "episode" => MediaKind.Tv,
                    "movie" or "film" => MediaKind.Movie,
                    _ => (MediaKind)(-1)
                };
                if ((int)forcedKind == -1) return ConsoleUi.Fail($"invalid mode '{args[i]}'. Valid values: auto, tv, movie");
                break;
            case "--tmdb-key":
                if (++i >= args.Length) return ConsoleUi.Fail("--tmdb-key requires a value");
                tmdbKeyOverride = args[i];
                break;
            case var a when a.StartsWith('-'): return ConsoleUi.Fail($"unknown option: {a}");
            default:
                if (inputPath is not null) return ConsoleUi.Fail("only one path may be given");
                inputPath = args[i];
                break;
        }
    }

    var fullInput = Path.GetFullPath(inputPath ?? Directory.GetCurrentDirectory());
    if (!File.Exists(fullInput) && !Directory.Exists(fullInput))
        return ConsoleUi.Fail($"path not found: {fullInput}");

    var outputDir = Path.GetFullPath(outputOverride ?? config.OutputDirectory ?? MediaConfig.DefaultOutputDirectory);
    var language = langOverride ?? config.PreferredLanguage ?? MediaConfig.DefaultLanguage;
    var quality = qualityOverride ?? config.Quality ?? MediaConfig.DefaultQuality;
    var crf = crfOverride ?? config.Crf ?? MediaConfig.DefaultCrf;
    var preset = presetOverride ?? config.Preset ?? MediaConfig.DefaultPreset;
    var keepSubs = keepSubsOverride ?? config.KeepSubtitles ?? false;
    var updateTitle = updateTitleOverride ?? config.UpdateTitle ?? true;
    var tmdbKey = tmdbKeyOverride ?? config.TmdbApiKey ?? Environment.GetEnvironmentVariable("TMDB_API_KEY");
    var extensions = MediaRenamer.ResolveExtensions(config.VideoExtensions);

    if (!Transcoder.TryParseEncoder(encoderOverride ?? config.Encoder, out var encoder))
        return ConsoleUi.Fail($"invalid Encoder in media.json ('{config.Encoder}')");

    var totalFailures = 0;

    // 1. Rename
    ConsoleUi.WriteBanner("Step 1/3: Rename");
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("Media-dotnet/1.0");

    var canPrompt = !autoYes && !dryRun && !Console.IsInputRedirected;
    IMatchPicker? picker = canPrompt ? new ConsoleMatchPicker() : null;
    IMetadataLookup metadata = offline ? new OfflineMetadataLookup() : new OnlineMetadataLookup(http, tmdbKey, picker, alwaysChoose);

    var renamer = new MediaRenamer(
        new RenameOptions(fullInput, forcedKind, recurse, overwrite, offline, dryRun, extensions, updateTitle),
        metadata,
        ConsoleUi.Log);

    var renamePlan = await renamer.CreatePlanAsync();
    ConsoleUi.PrintRenamePreview(renamePlan);

    if (renamePlan.ToRename.Count > 0)
    {
        if (dryRun)
        {
            Console.WriteLine($"(dry run) would rename {renamePlan.ToRename.Count} file(s).");
        }
        else if (autoYes || ConfirmAction($"Rename {renamePlan.ToRename.Count} file(s)?"))
        {
            var renameResult = renamer.Execute(renamePlan);
            totalFailures += renameResult.Failed;

            // If user passed a single file and it was renamed, follow its new path into remux/transcode
            if (File.Exists(renamePlan.ToRename[0].DestinationPath) && !Directory.Exists(fullInput))
                fullInput = renamePlan.ToRename[0].DestinationPath;
        }
    }
    else
    {
        Console.WriteLine("No files to rename.");
    }

    // 2. Remux (.mp4 -> .mkv)
    ConsoleUi.WriteBanner("Step 2/3: Remux (MP4 → MKV)");
    var isSingleMkv = File.Exists(fullInput) && MkvTitleUpdater.IsMkv(fullInput);
    if (!isSingleMkv)
    {
        var remuxer = new Remuxer(
            new RemuxOptions(fullInput, outputDir, language, recurse, overwrite, deleteSource, dryRun, updateTitle),
            ConsoleUi.Log);
        var remuxPlan = remuxer.CreatePlan();
        if (remuxPlan.ToConvert.Count == 0 && remuxPlan.Skipped.Count == 0)
        {
            Console.WriteLine("No .mp4 files to remux.");
        }
        else
        {
            var remuxResult = remuxer.Execute(remuxPlan);
            totalFailures += remuxResult.Failed;
        }
    }
    else
    {
        Console.WriteLine("Skipping remux (input is .mkv).");
    }

    // 3. Transcode (non-8-bit-H.264 .mkv -> 8-bit H.264 .mkv)
    ConsoleUi.WriteBanner("Step 3/3: Transcode (MKV → 8-bit H.264)");
    var isSingleMp4 = File.Exists(fullInput) && string.Equals(Path.GetExtension(fullInput), ".mp4", StringComparison.OrdinalIgnoreCase);
    if (!isSingleMp4)
    {
        var ui = new ConsoleProgressRenderer();
        var transcoder = new Transcoder(
            new TranscodeOptions(fullInput, outputDir, language, encoder, quality, crf, preset, keepSubs, IncludeH264: forceTranscode, recurse, Overwrite: overwrite || forceTranscode, deleteSource, dryRun, updateTitle),
            ui.Log,
            ui.OnFileStart,
            ui.OnProgress);
        var transcodePlan = transcoder.CreatePlan();
        if (transcodePlan.ToConvert.Count == 0 && transcodePlan.Skipped.Count == 0)
        {
            Console.WriteLine("No .mkv files to transcode.");
        }
        else
        {
            var transcodeResult = transcoder.Execute(transcodePlan);
            totalFailures += transcodeResult.Failed;
        }
    }
    else
    {
        Console.WriteLine("Skipping transcode (input is .mp4).");
    }

    Console.WriteLine();
    Console.ForegroundColor = totalFailures > 0 ? ConsoleColor.DarkRed : ConsoleColor.Green;
    Console.WriteLine(totalFailures > 0 ? $"Pipeline finished with {totalFailures} failure(s)." : "Pipeline complete.");
    Console.ResetColor();
    return totalFailures > 0 ? 1 : 0;
}

static bool ConfirmAction(string prompt)
{
    if (Console.IsInputRedirected)
    {
        ConsoleUi.Fail("confirmation requires interactive input (pass --yes to skip prompting)");
        return false;
    }

    Console.ForegroundColor = ConsoleColor.White;
    Console.Write($"{prompt} [y/N] ");
    Console.ResetColor();

    if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("aborted.");
        return false;
    }

    return true;
}

static bool WasLaunchedInOwnConsoleWindow()
{
    if (!OperatingSystem.IsWindows() || Console.IsInputRedirected || Console.IsOutputRedirected)
        return false;

    try
    {
        var buffer = new uint[2];
        var count = NativeConsole.GetConsoleProcessList(buffer, (uint)buffer.Length);
        return count == 1;
    }
    catch
    {
        return false;
    }
}

static partial class NativeConsole
{
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint GetConsoleProcessList(uint[] lpdwProcessList, uint dwProcessCount);
}
