using Media.Common;
using Media.Transcode;

namespace Media.Tests;

public sealed class TranscoderTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _inputDir;
    private readonly string _outputDir;

    public TranscoderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "media-transcode-tests-" + Guid.NewGuid().ToString("N"));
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
    public void ParseProbe_ExtractsHevc10BitResolutionDurationAndAudio()
    {
        const string json = """
        {
          "format": { "duration": "6734.500000" },
          "streams": [
            { "index": 0, "codec_type": "video", "codec_name": "hevc", "pix_fmt": "yuv420p10le", "width": 1920, "height": 1040 },
            { "index": 1, "codec_type": "audio", "tags": { "language": "spa" } },
            { "index": 2, "codec_type": "audio", "tags": { "language": "eng" } }
          ]
        }
        """;

        var probe = Transcoder.ParseProbe(json, "eng");

        Assert.Equal("hevc", probe.VideoCodec);
        Assert.Equal("yuv420p10le", probe.PixelFormat);
        Assert.Equal("0:a:1", probe.AudioMap);
        Assert.Equal(1920, probe.Width);
        Assert.Equal(1040, probe.Height);
        Assert.Equal(6734.5, probe.Duration!.Value.TotalSeconds, precision: 2);
        Assert.False(probe.IsAlready8BitH264);
    }

    [Fact]
    public void ProgressTracker_ComputesPercentAndEta()
    {
        var tracker = new ProgressTracker(TranscodeStage.Encode, TimeSpan.FromMinutes(10), () => TimeSpan.FromSeconds(30));
        tracker.ProcessLine("frame=3600");
        tracker.ProcessLine("fps=120.5");
        tracker.ProcessLine("out_time_us=150000000");
        tracker.ProcessLine("speed=5.0x");

        var update = tracker.ProcessLine("progress=continue");
        Assert.NotNull(update);
        Assert.Equal(25.0, update!.Percent!.Value, precision: 2);
        Assert.Equal(TimeSpan.FromSeconds(90), update.EstimatedRemaining);

        var done = tracker.ProcessLine("progress=end");
        Assert.True(done!.IsFinished);
        Assert.Equal(100.0, done.Percent!.Value, precision: 2);
    }

    [Fact]
    public void Execute_HardwareMode_RunsTwoPassEncodeAndRemux_SetsTitle_AndCleansTemp()
    {
        var movie = Path.Combine(_inputDir, "Hevc10Bit.mkv");
        File.WriteAllText(movie, "fake");

        const string hevcJson = """
        {
          "streams": [
            { "index": 0, "codec_type": "video", "codec_name": "hevc", "pix_fmt": "yuv420p10le" },
            { "index": 1, "codec_type": "audio", "tags": { "language": "eng" } }
          ]
        }
        """;

        var calls = new List<IReadOnlyList<string>>();
        var transcoder = new Transcoder(
            new TranscodeOptions(_inputDir, _outputDir, Encoder: EncoderMode.Hardware, Quality: 80),
            (_, _) => { });

        var result = transcoder.Execute(
            transcoder.CreatePlan(),
            probeRunner: _ => hevcJson,
            ffmpegRunner: args =>
            {
                calls.Add(args);
                File.WriteAllText(args[^1], "data");
                return 0;
            });

        Assert.Equal(2, calls.Count);
        Assert.Contains("h264_mf", calls[0]);
        Assert.Contains("title=Hevc10Bit", calls[1]);
        Assert.Equal(1, result.Converted);
        Assert.False(File.Exists(calls[0][^1]));
    }

    [Fact]
    public void Execute_SkipsAlready8BitH264()
    {
        var movie = Path.Combine(_inputDir, "AlreadyH264.mkv");
        File.WriteAllText(movie, "fake");

        var ffmpegCalls = 0;
        var transcoder = new Transcoder(new TranscodeOptions(_inputDir, _outputDir, Encoder: EncoderMode.Cpu), (_, _) => { });
        var result = transcoder.Execute(
            transcoder.CreatePlan(),
            probeRunner: _ => """{ "streams": [ { "codec_type": "video", "codec_name": "h264", "pix_fmt": "yuv420p" } ] }""",
            ffmpegRunner: _ => { ffmpegCalls++; return 0; });

        Assert.Equal(0, ffmpegCalls);
        Assert.Equal(1, result.Skipped);
    }

    [Fact]
    public void Execute_WhenIncludeH264AndOverwrite_ForcesTranscodeOfExisting8BitH264()
    {
        var movie = Path.Combine(_inputDir, "AlreadyH264.mkv");
        var existingOutput = Path.Combine(_outputDir, "AlreadyH264.mkv");
        File.WriteAllText(movie, "fake");
        File.WriteAllText(existingOutput, "old-output");

        var calls = new List<IReadOnlyList<string>>();
        var transcoder = new Transcoder(
            new TranscodeOptions(_inputDir, _outputDir, Encoder: EncoderMode.Cpu, IncludeH264: true, Overwrite: true),
            (_, _) => { });

        var result = transcoder.Execute(
            transcoder.CreatePlan(),
            probeRunner: _ => """{ "streams": [ { "codec_type": "video", "codec_name": "h264", "pix_fmt": "yuv420p" } ] }""",
            ffmpegRunner: args =>
            {
                calls.Add(args);
                File.WriteAllText(args[^1], "new-output");
                return 0;
            });

        Assert.Single(calls);
        Assert.Contains("-y", calls[0]);
        Assert.Equal(1, result.Converted);
        Assert.Equal(0, result.Skipped);
    }
}
