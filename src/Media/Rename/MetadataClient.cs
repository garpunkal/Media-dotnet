using System.Globalization;
using System.Text.Json;

namespace Media.Rename;

public enum PickerAction { Selected, UseParsed, Skip }

public sealed record CandidateChoice<T>(PickerAction Action, T? Selected = default);

public sealed record MovieMatch(string Title, int? Year, string Source, bool Skipped = false);

public sealed record TvEpisodeMatch(string ShowTitle, string? EpisodeTitle, string Source, bool Skipped = false);

public sealed record MovieCandidate(
    string Title,
    int? Year,
    string Source,
    int Score,
    string? Extra = null);

public sealed record TvShowCandidate(
    int Id,
    string Name,
    int? PremieredYear,
    string? Country,
    string Source,
    int Score);

public interface IMatchPicker
{
    CandidateChoice<MovieCandidate> PickMovie(string queryTitle, int? year, IReadOnlyList<MovieCandidate> candidates);
    CandidateChoice<TvShowCandidate> PickTvShow(string queryTitle, int? year, IReadOnlyList<TvShowCandidate> candidates);
}

public interface IMetadataLookup
{
    Task<MovieMatch?> LookupMovieAsync(string queryTitle, int? year, CancellationToken ct = default);
    Task<TvEpisodeMatch?> LookupTvEpisodeAsync(string queryTitle, int? year, int season, int episode, int? endEpisode = null, CancellationToken ct = default);
}

public sealed class OfflineMetadataLookup : IMetadataLookup
{
    public Task<MovieMatch?> LookupMovieAsync(string queryTitle, int? year, CancellationToken ct = default) =>
        Task.FromResult<MovieMatch?>(null);

    public Task<TvEpisodeMatch?> LookupTvEpisodeAsync(string queryTitle, int? year, int season, int episode, int? endEpisode = null, CancellationToken ct = default) =>
        Task.FromResult<TvEpisodeMatch?>(null);
}

public sealed class OnlineMetadataLookup : IMetadataLookup
{
    private const int MaxPickerCandidates = 5;

    private readonly HttpClient _http;
    private readonly string? _tmdbApiKey;
    private readonly IMatchPicker? _picker;
    private readonly bool _alwaysPromptMultiple;

    private readonly Dictionary<string, MovieMatch?> _movieCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TvShowCacheEntry?> _tvShowCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record TvShowCacheEntry(
        int Id,
        string Name,
        string Source,
        Dictionary<(int Season, int Episode), string> Episodes,
        HashSet<int> LoadedSeasons,
        bool Skipped = false);

    public OnlineMetadataLookup(
        HttpClient http,
        string? tmdbApiKey = null,
        IMatchPicker? picker = null,
        bool alwaysPromptMultiple = false)
    {
        _http = http;
        _tmdbApiKey = string.IsNullOrWhiteSpace(tmdbApiKey) ? null : tmdbApiKey.Trim();
        _picker = picker;
        _alwaysPromptMultiple = alwaysPromptMultiple;
    }

    public static bool ShouldPromptForMovie(
        IReadOnlyList<MovieCandidate> candidates,
        string queryTitle,
        int? queryYear,
        bool alwaysPromptMultiple = false)
    {
        if (candidates.Count <= 1)
            return false;

        if (alwaysPromptMultiple)
            return true;

        var top = candidates[0];
        var second = candidates[1];

        if (queryYear is not null && top.Score >= 7 && second.Score < top.Score)
            return false;

        var normQuery = NormalizeForComparison(queryTitle);
        var topExact = NormalizeForComparison(top.Title) == normQuery;
        var secondExact = NormalizeForComparison(second.Title) == normQuery;
        if (topExact && !secondExact && top.Score >= second.Score + 2)
            return false;

        return true;
    }

    public static bool ShouldPromptForTvShow(
        IReadOnlyList<TvShowCandidate> candidates,
        string queryTitle,
        int? queryYear,
        bool alwaysPromptMultiple = false)
    {
        if (candidates.Count <= 1)
            return false;

        if (alwaysPromptMultiple)
            return true;

        var top = candidates[0];
        var second = candidates[1];

        if (queryYear is not null && top.Score >= 7 && second.Score < top.Score)
            return false;

        var normQuery = NormalizeForComparison(queryTitle);
        var topExact = NormalizeForComparison(top.Name) == normQuery;
        var secondExact = NormalizeForComparison(second.Name) == normQuery;
        if (topExact && !secondExact && top.Score >= second.Score + 2)
            return false;

        return true;
    }

    public async Task<MovieMatch?> LookupMovieAsync(string queryTitle, int? year, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(queryTitle))
            return null;

        var cacheKey = $"{queryTitle}|{year}";
        if (_movieCache.TryGetValue(cacheKey, out var cached))
            return cached;

        MovieMatch? result = null;
        try
        {
            IReadOnlyList<MovieCandidate> candidates = [];
            if (_tmdbApiKey is not null)
                candidates = await SearchMoviesTmdbAsync(queryTitle, year, ct);

            if (candidates.Count == 0)
                candidates = await SearchMoviesItunesAsync(queryTitle, year, ct);

            if (candidates.Count > 0)
            {
                if (_picker is not null && ShouldPromptForMovie(candidates, queryTitle, year, _alwaysPromptMultiple))
                {
                    var choice = _picker.PickMovie(queryTitle, year, candidates.Take(MaxPickerCandidates).ToList());
                    result = choice.Action switch
                    {
                        PickerAction.Skip => new MovieMatch(queryTitle, year, "Skipped", Skipped: true),
                        PickerAction.UseParsed => null,
                        PickerAction.Selected when choice.Selected is not null =>
                            new MovieMatch(choice.Selected.Title, choice.Selected.Year ?? year, choice.Selected.Source),
                        _ => new MovieMatch(candidates[0].Title, candidates[0].Year ?? year, candidates[0].Source)
                    };
                }
                else
                {
                    var best = candidates[0];
                    result = new MovieMatch(best.Title, best.Year ?? year, best.Source);
                }
            }
        }
        catch
        {
            // Network/API failures degrade cleanly to parsed filename
        }

        _movieCache[cacheKey] = result;
        return result;
    }

    public async Task<TvEpisodeMatch?> LookupTvEpisodeAsync(
        string queryTitle,
        int? year,
        int season,
        int episode,
        int? endEpisode = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(queryTitle))
            return null;

        var showKey = $"{queryTitle}|{year}";
        TvShowCacheEntry? show;

        try
        {
            if (!_tvShowCache.TryGetValue(showKey, out show))
            {
                show = await ResolveTvShowAsync(queryTitle, year, ct);
                _tvShowCache[showKey] = show;
            }

            if (show is null)
                return null;

            if (show.Skipped)
                return new TvEpisodeMatch(queryTitle, null, "Skipped", Skipped: true);

            if (show.Source == "TMDB" && !show.LoadedSeasons.Contains(season))
            {
                await LoadTmdbSeasonAsync(show, season, ct);
            }

            show.Episodes.TryGetValue((season, episode), out var title1);
            string? episodeTitle = title1;

            if (endEpisode is not null && endEpisode > episode &&
                show.Episodes.TryGetValue((season, endEpisode.Value), out var title2) &&
                !string.IsNullOrWhiteSpace(title2) &&
                !string.Equals(title1, title2, StringComparison.OrdinalIgnoreCase))
            {
                episodeTitle = string.IsNullOrWhiteSpace(title1) ? title2 : $"{title1} & {title2}";
            }

            return new TvEpisodeMatch(show.Name, episodeTitle, show.Source);
        }
        catch
        {
            return null;
        }
    }

    private async Task<TvShowCacheEntry?> ResolveTvShowAsync(string queryTitle, int? year, CancellationToken ct)
    {
        IReadOnlyList<TvShowCandidate> candidates = [];
        if (_tmdbApiKey is not null)
            candidates = await SearchTvShowsTmdbAsync(queryTitle, year, ct);

        if (candidates.Count == 0)
            candidates = await SearchTvShowsTvMazeAsync(queryTitle, year, ct);

        if (candidates.Count == 0)
            return null;

        TvShowCandidate chosen;
        if (_picker is not null && ShouldPromptForTvShow(candidates, queryTitle, year, _alwaysPromptMultiple))
        {
            var choice = _picker.PickTvShow(queryTitle, year, candidates.Take(MaxPickerCandidates).ToList());
            if (choice.Action == PickerAction.Skip)
                return new TvShowCacheEntry(0, queryTitle, "Skipped", [], [], Skipped: true);
            if (choice.Action == PickerAction.UseParsed)
                return null;

            chosen = choice.Selected ?? candidates[0];
        }
        else
        {
            chosen = candidates[0];
        }

        if (chosen.Source == "TMDB")
            return new TvShowCacheEntry(chosen.Id, chosen.Name, "TMDB", [], []);

        var episodes = new Dictionary<(int Season, int Episode), string>();
        var epsUrl = $"https://api.tvmaze.com/shows/{chosen.Id}/episodes";
        using var epsResp = await _http.GetAsync(epsUrl, ct);
        if (epsResp.IsSuccessStatusCode)
        {
            var epsJson = await epsResp.Content.ReadAsStringAsync(ct);
            ParseTvMazeEpisodesResponse(epsJson, episodes);
        }

        return new TvShowCacheEntry(chosen.Id, chosen.Name, "TVmaze", episodes, []);
    }

    private async Task<IReadOnlyList<MovieCandidate>> SearchMoviesTmdbAsync(string queryTitle, int? year, CancellationToken ct)
    {
        var url = $"https://api.themoviedb.org/3/search/movie?api_key={Uri.EscapeDataString(_tmdbApiKey!)}&query={Uri.EscapeDataString(queryTitle)}";
        if (year is not null)
            url += $"&year={year.Value}";

        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            return [];

        var json = await resp.Content.ReadAsStringAsync(ct);
        return ParseTmdbMovieCandidates(json, queryTitle, year);
    }

    public static MovieMatch? ParseTmdbMovieResponse(string json, string queryTitle, int? year)
    {
        var candidates = ParseTmdbMovieCandidates(json, queryTitle, year);
        return candidates.Count > 0 ? new MovieMatch(candidates[0].Title, candidates[0].Year ?? year, candidates[0].Source) : null;
    }

    public static IReadOnlyList<MovieCandidate> ParseTmdbMovieCandidates(string json, string queryTitle, int? year)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return [];

        var normQuery = NormalizeForComparison(queryTitle);
        var list = new List<MovieCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in results.EnumerateArray())
        {
            var title = item.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String
                ? tProp.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(title))
                continue;

            int? releaseYear = null;
            if (item.TryGetProperty("release_date", out var dProp) && dProp.ValueKind == JsonValueKind.String)
                releaseYear = ParseYearPrefix(dProp.GetString());

            var score = ScoreCandidate(title, releaseYear, normQuery, year);
            if (score < 1)
                continue;

            var key = $"{title}|{releaseYear}";
            if (seen.Add(key))
                list.Add(new MovieCandidate(title, releaseYear, "TMDB", score));
        }

        return list
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.Year ?? 0)
            .ToList();
    }

    private async Task<IReadOnlyList<MovieCandidate>> SearchMoviesItunesAsync(string queryTitle, int? year, CancellationToken ct)
    {
        var url = $"https://itunes.apple.com/search?media=movie&entity=movie&limit=10&term={Uri.EscapeDataString(queryTitle)}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            return [];

        var json = await resp.Content.ReadAsStringAsync(ct);
        return ParseItunesMovieCandidates(json, queryTitle, year);
    }

    public static MovieMatch? ParseItunesMovieResponse(string json, string queryTitle, int? year)
    {
        var candidates = ParseItunesMovieCandidates(json, queryTitle, year);
        return candidates.Count > 0 ? new MovieMatch(candidates[0].Title, candidates[0].Year ?? year, candidates[0].Source) : null;
    }

    public static IReadOnlyList<MovieCandidate> ParseItunesMovieCandidates(string json, string queryTitle, int? year)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return [];

        var normQuery = NormalizeForComparison(queryTitle);
        var list = new List<MovieCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in results.EnumerateArray())
        {
            var title = item.TryGetProperty("trackName", out var tProp) && tProp.ValueKind == JsonValueKind.String
                ? tProp.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(title))
                continue;

            int? releaseYear = null;
            if (item.TryGetProperty("releaseDate", out var dProp) && dProp.ValueKind == JsonValueKind.String)
                releaseYear = ParseYearPrefix(dProp.GetString());

            var cleanTitle = StripTrailingYear(title);

            if (year is not null && releaseYear is not null && Math.Abs(releaseYear.Value - year.Value) > 1)
                continue;

            var score = ScoreCandidate(cleanTitle, releaseYear, normQuery, year);
            if (score < 3)
                continue;

            var key = $"{cleanTitle}|{releaseYear}";
            if (seen.Add(key))
                list.Add(new MovieCandidate(cleanTitle, releaseYear, "iTunes", score));
        }

        return list
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.Year ?? 0)
            .ToList();
    }

    private async Task<IReadOnlyList<TvShowCandidate>> SearchTvShowsTmdbAsync(string queryTitle, int? year, CancellationToken ct)
    {
        var url = $"https://api.themoviedb.org/3/search/tv?api_key={Uri.EscapeDataString(_tmdbApiKey!)}&query={Uri.EscapeDataString(queryTitle)}";
        if (year is not null)
            url += $"&first_air_date_year={year.Value}";

        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            return [];

        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return [];

        var normQuery = NormalizeForComparison(queryTitle);
        var list = new List<TvShowCandidate>();

        foreach (var item in results.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idProp) || !idProp.TryGetInt32(out var id))
                continue;

            var name = item.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String
                ? nProp.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            int? airYear = null;
            if (item.TryGetProperty("first_air_date", out var dProp) && dProp.ValueKind == JsonValueKind.String)
                airYear = ParseYearPrefix(dProp.GetString());

            string? country = null;
            if (item.TryGetProperty("origin_country", out var cProp) && cProp.ValueKind == JsonValueKind.Array && cProp.GetArrayLength() > 0)
                country = cProp[0].GetString();

            var score = ScoreCandidate(name, airYear, normQuery, year);
            if (score >= 1)
                list.Add(new TvShowCandidate(id, name, airYear, country, "TMDB", score));
        }

        return list
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.PremieredYear ?? 0)
            .ToList();
    }

    private async Task LoadTmdbSeasonAsync(TvShowCacheEntry show, int season, CancellationToken ct)
    {
        show.LoadedSeasons.Add(season);
        var url = $"https://api.themoviedb.org/3/tv/{show.Id}/season/{season}?api_key={Uri.EscapeDataString(_tmdbApiKey!)}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            return;

        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("episodes", out var episodes) || episodes.ValueKind != JsonValueKind.Array)
            return;

        foreach (var ep in episodes.EnumerateArray())
        {
            if (ep.TryGetProperty("episode_number", out var numProp) && numProp.TryGetInt32(out var num) &&
                ep.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
            {
                var name = nameProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(name))
                    show.Episodes[(season, num)] = name;
            }
        }
    }

    private async Task<IReadOnlyList<TvShowCandidate>> SearchTvShowsTvMazeAsync(string queryTitle, int? year, CancellationToken ct)
    {
        var searchUrl = $"https://api.tvmaze.com/search/shows?q={Uri.EscapeDataString(queryTitle)}";
        using var resp = await _http.GetAsync(searchUrl, ct);
        if (!resp.IsSuccessStatusCode)
            return [];

        var searchJson = await resp.Content.ReadAsStringAsync(ct);
        return ParseTvMazeSearchCandidates(searchJson, queryTitle, year);
    }

    public static (int Id, string Name)? ParseTvMazeSearchResponse(string json, string queryTitle, int? year)
    {
        var candidates = ParseTvMazeSearchCandidates(json, queryTitle, year);
        return candidates.Count > 0 ? (candidates[0].Id, candidates[0].Name) : null;
    }

    public static IReadOnlyList<TvShowCandidate> ParseTvMazeSearchCandidates(string json, string queryTitle, int? year)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var normQuery = NormalizeForComparison(queryTitle);
        var list = new List<TvShowCandidate>();

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("show", out var show) || show.ValueKind != JsonValueKind.Object)
                continue;
            if (!show.TryGetProperty("id", out var idProp) || !idProp.TryGetInt32(out var id))
                continue;

            var name = show.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String
                ? nProp.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            int? premieredYear = null;
            if (show.TryGetProperty("premiered", out var pProp) && pProp.ValueKind == JsonValueKind.String)
                premieredYear = ParseYearPrefix(pProp.GetString());

            var country = ExtractTvMazeCountry(show);

            var score = ScoreCandidate(name, premieredYear, normQuery, year);
            if (score >= 2)
                list.Add(new TvShowCandidate(id, name, premieredYear, country, "TVmaze", score));
        }

        return list
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.PremieredYear ?? 0)
            .ToList();
    }

    private static string? ExtractTvMazeCountry(JsonElement show)
    {
        foreach (var parentProp in new[] { "network", "webChannel" })
        {
            if (show.TryGetProperty(parentProp, out var net) &&
                net.ValueKind == JsonValueKind.Object &&
                net.TryGetProperty("country", out var country) &&
                country.ValueKind == JsonValueKind.Object &&
                country.TryGetProperty("code", out var codeProp) &&
                codeProp.ValueKind == JsonValueKind.String)
            {
                var code = codeProp.GetString();
                if (!string.IsNullOrWhiteSpace(code))
                    return code;
            }
        }
        return null;
    }

    public static void ParseTvMazeEpisodesResponse(string json, Dictionary<(int Season, int Episode), string> target)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return;

        foreach (var ep in doc.RootElement.EnumerateArray())
        {
            if (ep.TryGetProperty("season", out var sProp) && sProp.TryGetInt32(out var s) &&
                ep.TryGetProperty("number", out var nProp) && nProp.TryGetInt32(out var n) &&
                ep.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
            {
                var name = nameProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(name))
                    target[(s, n)] = name;
            }
        }
    }

    private static int ScoreCandidate(string candidateTitle, int? candidateYear, string normQuery, int? queryYear)
    {
        var normCandidate = NormalizeForComparison(candidateTitle);
        var score = 0;

        if (normCandidate == normQuery)
            score += 4;
        else if (normCandidate.StartsWith(normQuery, StringComparison.Ordinal) || normQuery.StartsWith(normCandidate, StringComparison.Ordinal))
            score += 2;
        else if (normCandidate.Contains(normQuery, StringComparison.Ordinal))
            score += 1;

        if (score == 0)
            return 0;

        if (queryYear is not null && candidateYear is not null)
        {
            if (candidateYear == queryYear)
                score += 3;
            else if (Math.Abs(candidateYear.Value - queryYear.Value) == 1)
                score += 1;
            else
                score -= 2;
        }

        return score;
    }

    private static string NormalizeForComparison(string s)
    {
        var chars = new List<char>(s.Length);
        foreach (var ch in s)
        {
            if (char.IsLetterOrDigit(ch))
                chars.Add(char.ToLowerInvariant(ch));
        }
        return new string(chars.ToArray());
    }

    private static int? ParseYearPrefix(string? isoDate)
    {
        if (string.IsNullOrWhiteSpace(isoDate) || isoDate.Length < 4)
            return null;
        return int.TryParse(isoDate[..4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? y : null;
    }

    private static string StripTrailingYear(string title)
    {
        var trimmed = title.Trim();
        if (trimmed.Length > 7 && trimmed[^1] == ')' && trimmed[^6] == '(' &&
            int.TryParse(trimmed[^5..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return trimmed[..^6].TrimEnd();
        }
        return trimmed;
    }
}
