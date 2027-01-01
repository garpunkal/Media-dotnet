# Media

A unified .NET 8 console tool combining **Rename**, **Remux**, **Transcode**, and an all-in-one **`run`** pipeline into a single executable (`Media.exe`).

![Media CLI pipeline screenshot](assets/media-cli.png)

## Commands

| Command | What it does |
| --- | --- |
| `Media run [path]` | Full pipeline: **Rename** → **Remux** (`.mp4` → `.mkv`) → **Transcode** (non-8-bit-H.264 `.mkv` → 8-bit H.264 `.mkv`) |
| `Media rename [path]` | FileBot-style TV/movie detection (`Movie (2026).mkv`, `Show - 1x01 - Title.mkv`), online lookup (TVmaze + iTunes + optional TMDB), interactive match picker, and MKV `title` metadata update |
| `Media remux [path]` | Lossless `.mp4` → `.mkv` (`-c copy`, first English audio, no subtitles, MKV `title` set) |
| `Media transcode [path]` | Re-encode `.mkv` (e.g. 10-bit HEVC) to 8-bit H.264 `.mkv` with **Qualcomm Adreno VPU hardware acceleration** (`h264_mf` + `d3d11va`, default on Windows) or CPU `libx264`, live progress bar & ETA, and MKV `title` set |

## Requirements

- [FFmpeg](https://ffmpeg.org/) (`ffmpeg` and `ffprobe` on `PATH`, or installed via `winget install Gyan.FFmpeg`).
- *(Optional)* [MKVToolNix](https://mkvtoolnix.download/) (`mkvpropedit`) for instant in-place MKV title edits during `rename` (falls back to lossless `ffmpeg -c copy` automatically).

## Common examples

```powershell
# Double-click Media.exe or run with no arguments (defaults to 'run' pipeline)
.\Media.exe

# Preview the entire pipeline without making changes
.\Media.exe -n

# Individual tools
.\Media.exe rename
.\Media.exe rename --choose
.\Media.exe remux -d
.\Media.exe transcode -q 80 -d
.\Media.exe transcode -e cpu --crf 19 -p slow
```

## Configuration (`media.json`)

Optionally place a `media.json` alongside `Media.exe` (won't conflict with `Flatten.exe`'s `appsettings.json`):

```json
{
  "OutputDirectory": "C:\\Converted",
  "PreferredLanguage": "eng",
  "Encoder": "hw",
  "Quality": 80,
  "Crf": 18,
  "Preset": "medium",
  "KeepSubtitles": false,
  "TmdbApiKey": "",
  "UpdateTitle": true
}
```

## Build, test, publish

```bash
dotnet build
dotnet test
dotnet publish src/Media -c Release -r win-arm64 -o artifacts/win-arm64
```

## License

[MIT](LICENSE)
