using System.Text.RegularExpressions;

namespace Media.Rename;

public enum MediaKind { Auto, Movie, Tv }

public sealed record ParsedMedia(
    MediaKind Kind,
    string QueryTitle,
    int? Year = null,
    int? Season = null,
    int? Episode = null,
    int? EndEpisode = null,
    string? EpisodeTitle = null);

public static partial class MediaParser
{
    private static readonly HashSet<string> LowercaseTitleWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "as", "at", "but", "by", "for", "from", "in",
        "into", "nor", "of", "off", "on", "onto", "or", "out", "over",
        "per", "so", "the", "to", "up", "via", "with", "yet"
    };

    private static readonly HashSet<string> UppercaseAcronyms = new(StringComparer.OrdinalIgnoreCase)
    {
        "II", "III", "IV", "VI", "VII", "VIII", "IX", "XI", "XII",
        "FBI", "CIA", "NCIS", "CSI", "SWAT", "UK", "US", "USA", "NYC", "LA", "TV", "AI", "DC", "UFC"
    };

    [GeneratedRegex(@"(?i)(?:^|[\s._\-\(\[])S(?<s>\d{1,2})[\s._\-]*E(?<e>\d{1,3})(?:(?:[\s._\-]*E|[\s._\-]+)(?<e2>\d{1,3}))?(?=$|[\s._\-\)\]])")]
    private static partial Regex SeasonEpisodeRegex();

    [GeneratedRegex(@"(?i)(?:^|[\s._\-\(\[])(?<s>\d{1,2})x(?<e>\d{1,3})(?:-(?:\d{1,2}x)?(?<e2>\d{1,3}))?(?=$|[\s._\-\)\]])")]
    private static partial Regex ClassicNxNRegex();

    [GeneratedRegex(@"(?i)Season[\s._\-]*(?<s>\d{1,2})[\s._\-]*Episode[\s._\-]*(?<e>\d{1,3})")]
    private static partial Regex VerboseSeasonEpisodeRegex();

    [GeneratedRegex(@"(?i)(?:^|[\s._\-])Season[\s._\-]*(?<s>\d{1,2})(?:$|[\s._\-])")]
    private static partial Regex FolderSeasonRegex();

    [GeneratedRegex(@"(?i)(?:^|[\s._\-\(\[])(?:E|Ep\.?|Episode[\s._\-]*)(?<e>\d{1,3})(?=$|[\s._\-\)\]])")]
    private static partial Regex BareEpisodeRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\(\[])(?<y>(?:19|20)\d{2})(?=$|[\s._\-\)\]])")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"(?i)(?:^|[\s._\-\(\[])(?:2160p|1080p|720p|576p|480p|4k|uhd|hdr10\+?|hdr|dv|dovi|dolby|web[\s._\-]?rip|web[\s._\-]?dl|web|blu[\s._\-]?ray|bdrip|brrip|dvdrip|hdrip|hdtv|remux|proper|repack|extended|unrated|directors?[\s._\-]?cut|theatrical|imax|x264|x265|h[\s._\-]?264|h[\s._\-]?265|hevc|av1|xvid|divx|10bits?|8bits?|aac(?:\d\.\d)?|ac3|eac3|ddp?(?:\d\.\d)?|dts(?:-?hd)?|truehd|atmos|flac|mp3|yts|yify|rarbg|eztv|ettv|amzn|nf|dsnp|hmax|atvp|pcok)(?=$|[\s._\-\)\]])")]
    private static partial Regex ReleaseTagRegex();

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex SquareBracketsRegex();

    [GeneratedRegex(@"[\s._]+")]
    private static partial Regex SeparatorsRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    public static ParsedMedia Parse(string filePath, MediaKind forcedKind = MediaKind.Auto)
    {
        var fileName = Path.GetFileNameWithoutExtension(filePath);
        var parentDir = Path.GetFileName(Path.GetDirectoryName(filePath) ?? string.Empty);

        if (forcedKind != MediaKind.Movie)
        {
            var tv = TryParseTv(fileName, parentDir);
            if (tv is not null)
                return tv;
        }

        var movie = ParseMovie(fileName);
        if (forcedKind == MediaKind.Tv)
            return movie with { Kind = MediaKind.Tv };

        return movie;
    }

    private static ParsedMedia? TryParseTv(string fileName, string parentDir)
    {
        Match match = SeasonEpisodeRegex().Match(fileName);
        if (!match.Success)
            match = ClassicNxNRegex().Match(fileName);
        if (!match.Success)
            match = VerboseSeasonEpisodeRegex().Match(fileName);

        if (match.Success)
        {
            var season = int.Parse(match.Groups["s"].Value);
            var episode = int.Parse(match.Groups["e"].Value);
            int? endEp = match.Groups["e2"].Success && int.TryParse(match.Groups["e2"].Value, out var e2) && e2 > episode
                ? e2
                : null;

            var rawTitle = fileName[..match.Index];
            var (title, year) = CleanTitleAndExtractYear(rawTitle);

            if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(parentDir))
            {
                var (dirTitle, dirYear) = CleanTitleAndExtractYear(parentDir);
                title = dirTitle;
                year ??= dirYear;
            }

            var tail = fileName[(match.Index + match.Length)..];
            string? existingEpTitle = null;
            if (tail.StartsWith(" - ", StringComparison.Ordinal))
            {
                var candidate = tail[3..].Trim();
                if (!string.IsNullOrWhiteSpace(candidate) && !ReleaseTagRegex().IsMatch(candidate))
                    existingEpTitle = candidate;
            }

            return new ParsedMedia(MediaKind.Tv, title, year, season, episode, endEp, existingEpTitle);
        }

        var folderMatch = FolderSeasonRegex().Match(parentDir);
        var epMatch = BareEpisodeRegex().Match(fileName);
        if (folderMatch.Success && epMatch.Success)
        {
            var season = int.Parse(folderMatch.Groups["s"].Value);
            var episode = int.Parse(epMatch.Groups["e"].Value);
            var (title, year) = CleanTitleAndExtractYear(fileName[..epMatch.Index]);
            return new ParsedMedia(MediaKind.Tv, title, year, season, episode);
        }

        return null;
    }

    private static ParsedMedia ParseMovie(string fileName)
    {
        var cleaned = SquareBracketsRegex().Replace(fileName, " ");
        var cutIndex = cleaned.Length;
        int? year = null;

        var tagMatch = ReleaseTagRegex().Match(cleaned);
        if (tagMatch.Success && tagMatch.Index > 0)
            cutIndex = Math.Min(cutIndex, tagMatch.Index);

        var yearMatches = YearRegex().Matches(cleaned);
        Match? chosenYear = null;
        foreach (Match ym in yearMatches)
        {
            if (ym.Index > 0 && ym.Index <= cutIndex)
                chosenYear = ym;
        }

        if (chosenYear is not null)
        {
            year = int.Parse(chosenYear.Groups["y"].Value);
            cutIndex = Math.Min(cutIndex, chosenYear.Index);
        }

        var rawTitle = cleaned[..cutIndex];
        var title = NormalizeTitle(rawTitle);
        return new ParsedMedia(MediaKind.Movie, title, year);
    }

    private static (string Title, int? Year) CleanTitleAndExtractYear(string raw)
    {
        var cleaned = SquareBracketsRegex().Replace(raw, " ");
        var cutIndex = cleaned.Length;
        int? year = null;

        var tagMatch = ReleaseTagRegex().Match(cleaned);
        if (tagMatch.Success && tagMatch.Index > 0)
            cutIndex = Math.Min(cutIndex, tagMatch.Index);

        var yearMatches = YearRegex().Matches(cleaned);
        Match? chosenYear = null;
        foreach (Match ym in yearMatches)
        {
            if (ym.Index > 0 && ym.Index <= cutIndex)
                chosenYear = ym;
        }

        if (chosenYear is not null)
        {
            year = int.Parse(chosenYear.Groups["y"].Value);
            cutIndex = Math.Min(cutIndex, chosenYear.Index);
        }

        var title = NormalizeTitle(cleaned[..cutIndex]);
        return (title, year);
    }

    public static string NormalizeTitle(string raw)
    {
        var s = SeparatorsRegex().Replace(raw, " ");
        s = s.Trim(' ', '-', '_', '.', '(', ')', '[', ']');
        s = MultiSpaceRegex().Replace(s, " ");
        return ToSmartTitleCase(s);
    }

    public static string ToSmartTitleCase(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var words = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            if (UppercaseAcronyms.Contains(w))
            {
                words[i] = w.ToUpperInvariant();
                continue;
            }

            if (w.Length > 1 && w.Any(char.IsUpper) && w.Any(char.IsLower))
                continue;

            var isEdge = i == 0 || i == words.Length - 1;
            if (!isEdge && LowercaseTitleWords.Contains(w))
            {
                words[i] = w.ToLowerInvariant();
            }
            else
            {
                words[i] = char.ToUpperInvariant(w[0]) + (w.Length > 1 ? w[1..].ToLowerInvariant() : string.Empty);
            }
        }

        return string.Join(' ', words);
    }

    public static string SanitizeFileName(string name)
    {
        var s = name.Replace(": ", " - ").Replace(':', '-');

        var invalid = Path.GetInvalidFileNameChars();
        var chars = new List<char>(s.Length);
        foreach (var ch in s)
        {
            if (Array.IndexOf(invalid, ch) >= 0)
            {
                if (ch is '/' or '\\' or '|')
                    chars.Add('-');
            }
            else
            {
                chars.Add(ch);
            }
        }

        var result = new string(chars.ToArray());
        result = MultiSpaceRegex().Replace(result, " ");
        return result.Trim(' ', '.');
    }

    public static string FormatMovieFileName(string title, int? year, string extension)
    {
        var baseName = year is not null ? $"{title} ({year})" : title;
        return SanitizeFileName(baseName) + extension;
    }

    public static string FormatTvFileName(
        string showTitle,
        int season,
        int episode,
        int? endEpisode,
        string? episodeTitle,
        string extension)
    {
        var epCode = endEpisode is not null && endEpisode > episode
            ? $"{season}x{episode:D2}-{season}x{endEpisode.Value:D2}"
            : $"{season}x{episode:D2}";

        var baseName = string.IsNullOrWhiteSpace(episodeTitle)
            ? $"{showTitle} - {epCode}"
            : $"{showTitle} - {epCode} - {episodeTitle}";

        return SanitizeFileName(baseName) + extension;
    }
}
