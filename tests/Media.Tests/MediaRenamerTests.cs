using Media.Common;
using Media.Rename;

namespace Media.Tests;

public sealed class MediaRenamerTests : IDisposable
{
    private readonly string _tempDir;

    public MediaRenamerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "media-rename-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void Parse_DetectsMoviesAndTvFormats()
    {
        var m = MediaParser.Parse(@"C:\Movies\How.to.Rob.a.Bank.2026.1080p.WEBRip.AAC5.1.10bits.x265.mkv");
        Assert.Equal(MediaKind.Movie, m.Kind);
        Assert.Equal("How to Rob a Bank", m.QueryTitle);
        Assert.Equal(2026, m.Year);

        var t = MediaParser.Parse(@"C:\TV\Breaking.Bad.S01E01.1080p.BluRay.x264.mkv");
        Assert.Equal(MediaKind.Tv, t.Kind);
        Assert.Equal("Breaking Bad", t.QueryTitle);
        Assert.Equal(1, t.Season);
        Assert.Equal(1, t.Episode);

        Assert.Equal("Breaking Bad - 1x01 - Pilot.mkv", MediaParser.FormatTvFileName("Breaking Bad", 1, 1, null, "Pilot", ".mkv"));
        Assert.Equal("Star Wars - A New Hope (1977).mkv", MediaParser.FormatMovieFileName("Star Wars: A New Hope?", 1977, ".mkv"));

        var alreadyNamedTv = MediaParser.Parse(@"C:\TV\Dexter - Resurrection - 2x07 - Game On.mkv");
        Assert.Equal("Game On", alreadyNamedTv.EpisodeTitle);
    }

    [Fact]
    public async Task OnlineLookup_PromptsOnceForAmbiguousShow_AndSupportsSkip()
    {
        const string officeSearch = """
        [
          { "show": { "id": 526, "name": "The Office", "premiered": "2005-03-24", "network": { "country": { "code": "US" } } } },
          { "show": { "id": 1248, "name": "The Office", "premiered": "2001-07-09", "network": { "country": { "code": "GB" } } } }
        ]
        """;
        const string ukEpisodes = """
        [
          { "season": 1, "number": 1, "name": "Downsize" },
          { "season": 1, "number": 2, "name": "Work Experience" }
        ]
        """;

        using var http = new HttpClient(new StubHttpHandler(url => url.Contains("/search/shows") ? officeSearch : ukEpisodes));
        var picks = 0;
        var lookup = new OnlineMetadataLookup(
            http,
            picker: new FakePicker(tvPick: (_, _, list) => { picks++; return new CandidateChoice<TvShowCandidate>(PickerAction.Selected, list[1]); }));

        var ep1 = await lookup.LookupTvEpisodeAsync("The Office", null, 1, 1);
        var ep2 = await lookup.LookupTvEpisodeAsync("The Office", null, 1, 2);

        Assert.Equal(1, picks);
        Assert.Equal("Downsize", ep1!.EpisodeTitle);
        Assert.Equal("Work Experience", ep2!.EpisodeTitle);
    }

    [Fact]
    public async Task Execute_RenamesFilesAndUpdatesMkvTitleMetadata()
    {
        var movieFile = Path.Combine(_tempDir, "How.to.Rob.a.Bank.2026.1080p.x265.mkv");
        File.WriteAllText(movieFile, "m");

        var titles = new List<string>();
        var renamer = new MediaRenamer(
            new RenameOptions(_tempDir),
            new OfflineMetadataLookup(),
            (_, _) => { },
            new FakeTitleUpdater((_, title) => { titles.Add(title); return (true, "mkvpropedit", null); }));

        var plan = await renamer.CreatePlanAsync();
        var result = renamer.Execute(plan);

        Assert.Equal(1, result.Renamed);
        Assert.True(File.Exists(Path.Combine(_tempDir, "How to Rob a Bank (2026).mkv")));
        Assert.Equal(["How to Rob a Bank (2026)"], titles);
    }

    [Fact]
    public void MediaConfig_LoadsUnifiedMediaJson()
    {
        File.WriteAllText(Path.Combine(_tempDir, "media.json"), """
        {
          "OutputDirectory": "D:\\Converted",
          "Encoder": "hw",
          "Quality": 75,
          "TmdbApiKey": "abc",
          "UpdateTitle": false
        }
        """);

        var cfg = MediaConfig.Load(_tempDir);
        Assert.Equal(@"D:\Converted", cfg.OutputDirectory);
        Assert.Equal("hw", cfg.Encoder);
        Assert.Equal(75, cfg.Quality);
        Assert.Equal("abc", cfg.TmdbApiKey);
        Assert.False(cfg.UpdateTitle);
    }

    private sealed class FakeTitleUpdater(Func<string, string, (bool, string?, string?)> handler) : ITitleUpdater
    {
        public (bool Success, string? Method, string? Error) SetTitle(string filePath, string title) => handler(filePath, title);
    }

    private sealed class FakePicker(
        Func<string, int?, IReadOnlyList<TvShowCandidate>, CandidateChoice<TvShowCandidate>> tvPick) : IMatchPicker
    {
        public CandidateChoice<MovieCandidate> PickMovie(string queryTitle, int? year, IReadOnlyList<MovieCandidate> candidates) =>
            new(PickerAction.Selected, candidates[0]);

        public CandidateChoice<TvShowCandidate> PickTvShow(string queryTitle, int? year, IReadOnlyList<TvShowCandidate> candidates) =>
            tvPick(queryTitle, year, candidates);
    }

    private sealed class StubHttpHandler(Func<string, string> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(responder(request.RequestUri?.ToString() ?? string.Empty))
            });
    }
}
