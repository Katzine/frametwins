# <img src="docs/mark.svg" width="34" alt=""> FrameTwins

<img src="docs/alpine.svg" width="320" align="right" alt="Sample scene from the interactive comparison">

Find exact copies, resized or re-encoded videos, and short clips taken from longer recordings. Compare the same moment side by side, see where the cuts differ and decide which files to keep.

Portable Windows app. Scans run locally. [MITNC-1.0](#license).

[Try the interactive example](https://katzine.github.io/frametwins/) · [Read the release notes](https://github.com/Katzine/frametwins/releases/tag/v1.61)

<br clear="right">

## Download v1.61 for Windows x64

| Portable ZIP | Size | Choose this if… | Checksum |
| --- | ---: | --- | --- |
| **[With FFmpeg](https://github.com/Katzine/frametwins/releases/download/v1.61/FrameTwins-1.61-windows-x64-with-FFmpeg.zip)** (recommended) | 23.48 MiB | You want previews, visual matching and clip detection ready to use. | [SHA-256](https://github.com/Katzine/frametwins/releases/download/v1.61/FrameTwins-1.61-windows-x64-with-FFmpeg.zip.sha256) |
| [Without FFmpeg](https://github.com/Katzine/frametwins/releases/download/v1.61/FrameTwins-1.61-windows-x64.zip) | 543 KiB | You already have FFmpeg and ffprobe, or you only need exact copies and empty folders. | [SHA-256](https://github.com/Katzine/frametwins/releases/download/v1.61/FrameTwins-1.61-windows-x64.zip.sha256) |

## Getting started

1. Choose one ZIP and extract the entire archive into its own folder on **64-bit Windows** with **.NET Framework 4.8**. Keep the files and subfolders together.
2. Open `FrameTwins.exe`, drag in one or more folders and choose **Find duplicate videos**. You can also run **Find empty folders** separately.
3. Each **To keep** file appears once in the picker. If several matches share it, use **Select match** to review each comparison.
4. Use **Keep this copy** to change the suggestion or **Ignore this pair** to hide a false positive. Both choices are remembered. Export a CSV if you want to review the results later.

**Upgrading from 1.52?** Keep the previous folder intact through the first scan. Leave its FFmpeg and helper files together. If the media tools change, FrameTwins may need to rescan your videos.

**Using the smaller ZIP?** If `ffmpeg.exe` and `ffprobe.exe` are on PATH, FrameTwins can use them for visual matches and previews. Otherwise, download a [Windows build of FFmpeg](https://ffmpeg.org/download.html#build-windows). Copy everything from its `bin` folder into a `tools` folder beside `FrameTwins.exe`, then restart FrameTwins.

> [!WARNING]
> **Check both switches above Dark mode before removing anything.** Scanning and choosing a keeper leave your files in place. Removing other copies affects the selected match. Removing the entire group includes the file marked **To keep**. A file you remove disappears from every match that uses it.

| Setting | On | Off |
| --- | --- | --- |
| **Use Recycle Bin** | Send videos and empty folders to the Windows Recycle Bin. If Windows cannot recycle them, FrameTwins reports the problem. | Permanently delete the selected items. |
| **Confirm deletions** | Review the paths before the action. | Act in one click, including copies marked to keep elsewhere. |

Both switches are on for new installations. Existing profiles keep their previous deletion behavior until you change it. FrameTwins remembers the switches independently. Recycling needs an enabled Recycle Bin on a supported local drive with enough space.

## Reviewing a match

| Match | What to check |
| --- | --- |
| Exact copy | The file contents match by SHA-256. Pick a filename and location to keep. |
| Visual match | Pictures line up across different versions. Check audio, subtitles and edits before removing a copy. |
| Shared footage | Check the matched time ranges. A clip and a longer recording can each have footage the other lacks. |

Use **To keep priority** to reorder bitrate, preferred location, resolution, frame rate, length and file size. You can always override the automatic choice. The app stores preferences, scan reports and cached comparisons in `%LOCALAPPDATA%\FrameTwins`.

Visit the [FrameTwins wiki](https://github.com/Katzine/frametwins/wiki) for setup and troubleshooting. See the [full guide](Guide.txt) for matching limitations, caching and file actions.

## Verify the download

Both ZIPs contain unsigned Windows binaries. Open PowerShell in the download folder and run the command for your ZIP. Compare the result with the **SHA-256** link in the same row of the download table.

```powershell
# With FFmpeg
Get-FileHash -Algorithm SHA256 -LiteralPath .\FrameTwins-1.61-windows-x64-with-FFmpeg.zip

# Without FFmpeg
Get-FileHash -Algorithm SHA256 -LiteralPath .\FrameTwins-1.61-windows-x64.zip
```

The checksum identifies the published archive. You can also inspect the [source for v1.61](https://github.com/Katzine/frametwins/tree/v1.61/Source) and build your own copy.

## Build from source

The Windows interface, scan coordination and grouping rules use C# and WPF. The Rust matcher uses AVX2 for timeline differences, motion, layout and picture comparisons. Both ZIPs include the Rust matcher and three C helpers for scoring, reading metadata and checking video samples. The larger ZIP includes matching FFmpeg 9.1 libraries. With a compatible FFmpeg build and driver, FrameTwins can use hardware decoding for H.264 and HEVC videos up to two hours long. The CPU continues with other files and takes over if a hardware check fails.

From the repository root in PowerShell on Windows x64 with .NET Framework 4.8, run

```powershell
.\Source\build.ps1 -OutputDirectory .\build
```

The script uses the Windows .NET Framework C# compiler and writes `build\FrameTwins.exe`. The managed matcher works without the optional native helpers.

- To build the Rust matcher, install the x64 MSVC Rust toolchain with its linker and have `rustc.exe` on PATH, or pass `-RustCompiler` with its full path. The source is in [MatchScores.rs](Source/MatchScores.rs) and [PictureScores.rs](Source/PictureScores.rs).
- To reuse the release matcher, pass `-VerifiedMatcher` with the path to the extracted `FrameTwins.Match.dll`. The script verifies that DLL and the two Rust source files.
- [BuildMetadataReader.ps1](Source/BuildMetadataReader.ps1) detects Visual C++ build tools and a Windows SDK for the SIMD helper. The metadata helper also requires FFmpeg development headers under `%ProgramFiles%\FFmpeg\include`. The validator needs matching libavfilter headers and MSVC 14.39 or newer. Keep the resulting `FrameTwins.Validate2.exe` with the app built alongside it. If the helpers are unavailable, the app can still use ffprobe and CPU decoding.

Run `.\Tests\MatchStability.ps1` in PowerShell to check overlap detection and sampling with synthetic video data.

## Help and feedback

- [Ask a question](https://github.com/Katzine/frametwins/discussions/categories/q-a) or [share an idea](https://github.com/Katzine/frametwins/discussions/categories/ideas) in Discussions.
- [Report a bug](https://github.com/Katzine/frametwins/issues/new/choose) with your version, the steps you took and what happened. Remove private paths and personal details first.

Pull requests are closed. Please share your experience with the app through Issues or Discussions.

## Support FrameTwins

If FrameTwins helped you clean up your video library, you can [buy me a coffee on Ko-fi](https://ko-fi.com/katzy).

## License

Copyright © 2026 Katzine. The FrameTwins application, source and project page are available under the [MIT + NO CLAUDE License (MITNC-1.0)](LICENSE.md). It permits commercial use subject to its conditions and excludes Anthropic and the other parties defined in Section 2.

The [ZIP with FFmpeg](https://github.com/Katzine/frametwins/releases/download/v1.61/FrameTwins-1.61-windows-x64-with-FFmpeg.zip) includes [FFmpeg](https://ffmpeg.org/) 9.1 under the [LGPL 2.1 or later](https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html), plus dav1d and zlib under their own licenses. See `Legal/Notices.txt` for the terms and `Legal/Source.zip` for the matching FFmpeg source and build instructions.
