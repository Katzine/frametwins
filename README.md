# <img src="docs/mark.svg" width="34" alt=""> Duplicate Video Finder

<img src="docs/alpine.svg" width="320" align="right" alt="Sample scene from the interactive comparison">

Find exact copies, resized or re-encoded videos, and short clips taken from longer recordings. Compare the same moment side by side, see where the cuts differ and decide which files to keep.

**[Download v1.50 for Windows x64](https://github.com/Katzine/duplicate-video-finder/releases/download/v1.50/Duplicate-1.50-windows-x64.zip)** · [Try the interactive example](https://katzine.github.io/duplicate-video-finder/) · [Read the release notes](https://github.com/Katzine/duplicate-video-finder/releases/tag/v1.50)

Portable Windows desktop app. Free for noncommercial use. Scans run locally.

<br clear="right">

## Getting started

1. Extract the Windows ZIP into its own folder. Keep the EXEs, DLLs and configuration file together. You need **64-bit Windows** and **.NET Framework 4.8**.
2. For previews and picture matching, get a [Windows build of FFmpeg](https://ffmpeg.org/download.html#build-windows). Copy the contents of its `bin` folder into a `tools` folder beside `Duplicate.exe`. Include `ffmpeg.exe`, `ffprobe.exe` and any accompanying DLLs. Skip this step if both tools are on PATH. Exact-copy matching works without FFmpeg.
3. Open `Duplicate.exe`, drag in one or more folders and choose **Find duplicate videos**. An optional separate scan finds empty folders.
4. Use **Keep this copy** to change the suggestion or **Ignore this pair** to hide a false positive. Both choices are remembered. Export a CSV if you want to review the results later.

> [!WARNING]
> **Deletion is permanent and bypasses the Recycle Bin.** Scanning and choosing a keeper leave your files in place. The **Confirm deletions** switch is on by default. Turning it off skips prompts for individual files, other copies, entire groups and empty folders, including warnings about choices saved elsewhere. Deleting an entire group includes the file marked **To keep**.

## Reviewing a match

| Match | What to check |
| --- | --- |
| Exact copy | The file contents match by SHA-256. Pick a filename and location to keep. |
| Visual match | Pictures line up across different versions. Check audio, subtitles and edits before removing a copy. |
| Shared footage | Check the matched time ranges. A clip and a longer recording can each have footage the other lacks. |

Use **To keep priority** to reorder bitrate, preferred location, resolution, frame rate, length and file size. You can always override the automatic choice. The app stores preferences, scan reports and cached comparisons in `%LOCALAPPDATA%\Duplicate Video Finder`.

See the [full guide](Guide.txt) for matching limitations, caching and file actions.

## Verify the download

The Windows binaries are unsigned. Compare the SHA-256 of the ZIP with the [published checksum](https://github.com/Katzine/duplicate-video-finder/releases/download/v1.50/Duplicate-1.50-windows-x64.zip.sha256).

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\Duplicate-1.50-windows-x64.zip
```

The checksum identifies the published archive. You can also inspect the [source for v1.50](https://github.com/Katzine/duplicate-video-finder/tree/v1.50/Source) and build your own copy.

## Build from source

From the repository root in PowerShell on Windows x64 with .NET Framework 4.8, run

```powershell
.\Source\build.ps1 -OutputDirectory .\build
```

The script uses the Windows .NET Framework C# compiler and writes `build\Duplicate.exe`. The managed matcher works without the optional native helpers.

- To build the Rust matcher, install the x64 MSVC Rust toolchain with its linker and have `rustc.exe` on PATH, or pass `-RustCompiler` with its full path. The source is in [MatchScores.rs](Source/MatchScores.rs) and [PictureScores.rs](Source/PictureScores.rs).
- To reuse the release matcher, pass `-VerifiedMatcher` with the path to the extracted `Duplicate.Match.dll`. The script verifies that DLL and the two Rust source files.
- [BuildMetadataReader.ps1](Source/BuildMetadataReader.ps1) detects Visual C++ build tools and a Windows SDK for the SIMD helper. The metadata helper also requires FFmpeg development headers under `%ProgramFiles%\FFmpeg\include`. Without it the app can use ffprobe directly.

## Help and feedback

- [Ask a question](https://github.com/Katzine/duplicate-video-finder/discussions/categories/q-a) or [share an idea](https://github.com/Katzine/duplicate-video-finder/discussions/categories/ideas) in Discussions.
- [Report a bug](https://github.com/Katzine/duplicate-video-finder/issues/new/choose) with your version, the steps you took and what happened. Remove private paths and personal details first.

Pull requests are closed. Please share your experience with the app through Issues or Discussions.

## License

Copyright © 2026 Katzine. The application, source and project page are available under the [PolyForm Noncommercial License 1.0.0](LICENSE.md). FFmpeg is distributed separately under its own terms.

