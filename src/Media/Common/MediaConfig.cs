using System.Text.Json;

namespace Media.Common;

public enum LogKind { Info, Success, Skip, Warning, Delete, Error }

public sealed record MediaConfig(
    string? OutputDirectory = null,
    string? PreferredLanguage = null,
    string? Encoder = null,
    int? Quality = null,
    int? Crf = null,
    string? Preset = null,
    bool? KeepSubtitles = null,
    string? TmdbApiKey = null,
    string[]? VideoExtensions = null,
    bool? UpdateTitle = null)
{
    public const string DefaultOutputDirectory = @"C:\Converted";
    public const string DefaultLanguage = "eng";
    public const int DefaultQuality = 80;
    public const int DefaultCrf = 18;
    public const string DefaultPreset = "medium";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static MediaConfig Load(string baseDirectory)
    {
        var configPath = Path.Combine(baseDirectory, "media.json");
        if (!File.Exists(configPath))
            return new MediaConfig();

        try
        {
            var json = File.ReadAllText(configPath);
            return JsonSerializer.Deserialize<MediaConfig>(json, JsonOptions) ?? new MediaConfig();
        }
        catch
        {
            return new MediaConfig();
        }
    }
}
