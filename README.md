# <img src="docs/mark.svg" width="34" alt=""> FrameTwins

<img src="docs/alpine.svg" width="320" align="right" alt="Sample scene from the interactive comparison">

Find exact copies, resized or re-encoded videos, and short clips taken from longer recordings. Compare the same moment side by side, see where the cuts differ and decide which files to keep.

**[Download v1.52 for Windows x64](https://github.com/Katzine/frametwins/releases/download/v1.52/FrameTwins-1.52-windows-x64.zip)** · [Try the interactive example](https://katzine.github.io/frametwins/) · [Read the release notes](https://github.com/Katzine/frametwins/releases/tag/v1.52)

Portable Windows desktop app. Free for noncommercial use. Scans run locally.

<br clear="right">

## Getting started

1. Extract the Windows ZIP into its own folder. Keep the EXEs, DLLs and configuration file together. You need **64-bit Windows** and **.NET Framework 4.8**.
2. For previews and picture matching, get a [Windows build of FFmpeg](https://ffmpeg.org/download.html#build-windows). Copy the contents of its `bin` folder into a `tools` folder beside `FrameTwins.exe`. Include `ffmpeg.exe`, `ffprobe.exe` and any accompanying DLLs. Skip this step if both tools are on PATH. Exact-copy matching works without FFmpeg.
3. Open `FrameTwins.exe`, drag in one or more folders and choose **Find duplicate videos**. An optional separate scan finds empty folders.
4. Use **Keep this copy** to change the suggestion or **Ignore this pair** to hide a false positive. Both choices are remembered. Export a CSV if you want to review the results later.

> [!WARNING]
> **Check both switches above Dark mode before removing anything.** Scanning and choosing a keeper leave your files in place. Removing an entire group includes the video marked **To keep**.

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

The Windows binaries are unsigned. Compare the SHA-256 of the ZIP with the [published checksum](https://github.com/Katzine/frametwins/releases/download/v1.52/FrameTwins-1.52-windows-x64.zip.sha256).

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\FrameTwins-1.52-windows-x64.zip
```

The checksum identifies the published archive. You can also inspect the [source for v1.52](https://github.com/Katzine/frametwins/tree/v1.52/Source) and build your own copy.

## Build from source

The Windows interface, scan coordination and grouping rules use C# and WPF. The Rust matcher uses AVX2 for timeline differences, motion, layout and picture comparisons. Separate C helpers accelerate scoring and metadata reads. FFmpeg handles decoding. The Windows ZIP includes all three native helpers.

From the repository root in PowerShell on Windows x64 with .NET Framework 4.8, run

```powershell
.\Source\build.ps1 -OutputDirectory .\build
```

The script uses the Windows .NET Framework C# compiler and writes `build\FrameTwins.exe`. The managed matcher works without the optional native helpers.

- To build the Rust matcher, install the x64 MSVC Rust toolchain with its linker and have `rustc.exe` on PATH, or pass `-RustCompiler` with its full path. The source is in [MatchScores.rs](Source/MatchScores.rs) and [PictureScores.rs](Source/PictureScores.rs).
- To reuse the release matcher, pass `-VerifiedMatcher` with the path to the extracted `FrameTwins.Match.dll`. The script verifies that DLL and the two Rust source files.
- [BuildMetadataReader.ps1](Source/BuildMetadataReader.ps1) detects Visual C++ build tools and a Windows SDK for the SIMD helper. The metadata helper also requires FFmpeg development headers under `%ProgramFiles%\FFmpeg\include`. Without it the app can use ffprobe directly.

## Help and feedback

- [Ask a question](https://github.com/Katzine/frametwins/discussions/categories/q-a) or [share an idea](https://github.com/Katzine/frametwins/discussions/categories/ideas) in Discussions.
- [Report a bug](https://github.com/Katzine/frametwins/issues/new/choose) with your version, the steps you took and what happened. Remove private paths and personal details first.

Pull requests are closed. Please share your experience with the app through Issues or Discussions.

## Support FrameTwins

If FrameTwins helped you clean up your video library, you can [buy me a coffee on Ko-fi](https://ko-fi.com/katzy).

## License

Copyright © 2026 Katzine. The application, source and project page are available under the [PolyForm Noncommercial License 1.0.0](LICENSE.md). FFmpeg is distributed separately under its own terms.
