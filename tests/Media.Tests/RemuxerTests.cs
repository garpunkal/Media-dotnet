using Media.Common;
using Media.Remux;

namespace Media.Tests;

public sealed class RemuxerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _inputDir;
    private readonly string _outputDir;

    public RemuxerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "media-remux-tests-" + Guid.NewGuid().ToString("N"));
        _inputDir = Path.Combine(_tempRoot, "in");
        _outputDir = Path.Combine(_tempRoot, "out");
        Directory.CreateDirectory(_inputDir);
        Directory.CreateDirectory(_outputDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void SelectAudioStreamMap_PicksFirstEnglishTrack_AndFallsBackWhenUntagged()
    {
        const string json = """
        {
          "streams": [
            { "index": 1, "tags": { "language": "spa" } },
            { "index": 2, "tags": { "language": "eng" } }
          ]
        }
        """;
        Assert.Equal("0:a:1", Remuxer.SelectAudioStreamMap(json, "eng"));
        Assert.Equal("0:a:0", Remuxer.SelectAudioStreamMap("""{ "streams": [ { "tags": { "language": "und" } } ] }""", "eng"));
        Assert.Null(Remuxer.SelectAudioStreamMap("""{ "streams": [] }""", "eng"));
    }

    [Fact]
    public void BuildFfmpegArguments_CopiesStreams_StripsSubs_AndSetsTitleMetadata()
    {
        var args = Remuxer.BuildFfmpegArguments(
            @"C:\in\Movie (2026).mp4",
            @"C:\out\Movie (2026).mkv",
            "0:a:0",
            overwrite: false,
            title: "Movie (2026)");

        Assert.Contains("-n", args);
        Assert.Contains("-sn", args);
        Assert.Contains("copy", args);
        Assert.Contains("-metadata", args);
        Assert.Contains("title=Movie (2026)", args);
        Assert.Equal(@"C:\out\Movie (2026).mkv", args[^1]);
    }

    [Fact]
    public void Execute_RemuxesAndDeletesSourceOnlyOnSuccess()
    {
        var movie = Path.Combine(_inputDir, "Sample.mp4");
        File.WriteAllText(movie, "fake");

        var remuxer = new Remuxer(
            new RemuxOptions(_inputDir, _outputDir, DeleteSource: true),
            (_, _) => { });

        var plan = remuxer.CreatePlan();
        var result = remuxer.Execute(
            plan,
            probeRunner: _ => """{ "streams": [ { "tags": { "language": "eng" } } ] }""",
            ffmpegRunner: args =>
            {
                File.WriteAllText(args[^1], "remuxed-mkv");
                return 0;
            });

        Assert.Equal(1, result.Converted);
        Assert.Equal(1, result.Deleted);
        Assert.Equal(0, result.Failed);
        Assert.False(File.Exists(movie));
        Assert.True(File.Exists(Path.Combine(_outputDir, "Sample.mkv")));
    }
}
