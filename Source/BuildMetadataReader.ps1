param([Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$program32 = [Environment]::GetFolderPath('ProgramFilesX86')
$vswhere = Join-Path $program32 'Microsoft Visual Studio\Installer\vswhere.exe'
$ffInclude = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'FFmpeg\include'
if (!(Test-Path -LiteralPath $vswhere)) {
    Write-Output 'Visual C++ is unavailable. The finder can use managed scoring and FFprobe.'
    return
}
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { Write-Output 'Visual C++ is unavailable. The finder can use managed scoring and FFprobe.'; return }
$toolName = (Get-Content -LiteralPath (Join-Path $vs 'VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt') -Raw).Trim()
$vc = Join-Path $vs ('VC\Tools\MSVC\'+$toolName)
$kits = Join-Path $program32 'Windows Kits\10'
if (!(Test-Path -LiteralPath (Join-Path $kits 'Include'))) { Write-Output 'The Windows SDK is unavailable. The finder can use managed scoring and FFprobe.'; return }
$kit = Get-ChildItem -Directory -Path (Join-Path $kits 'Include\10.*') | Sort-Object { [version]$_.Name } -Descending |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'um\Windows.h') } | Select-Object -First 1
if (!$kit) { Write-Output 'The Windows SDK is unavailable. The finder can use managed scoring and FFprobe.'; return }
$compiler = Join-Path $vc 'bin\Hostx64\x64\cl.exe'
$sdkLib = Join-Path $kits ('Lib\'+$kit.Name)
$includes = @('/I'+(Join-Path $vc 'include'))
foreach ($sub in 'ucrt','shared','um') { $includes += '/I'+(Join-Path $kit.FullName $sub) }
$libraries = @('/LIBPATH:'+(Join-Path $vc 'lib\x64'))
foreach ($sub in 'ucrt\x64','um\x64') { $libraries += '/LIBPATH:'+(Join-Path $sdkLib $sub) }

function Build-NativeHelper([string]$source, [string]$name, [string[]]$compileOptions, [string[]]$linkOptions) {
    $stem = Join-Path $OutputDirectory ([guid]::NewGuid().ToString('N'))
    $binary = Join-Path $OutputDirectory $name
    try {
        $argsCC = @('/nologo','/O2','/MT','/std:c11',"/Fo$stem.obj","/Fe$binary") + $includes + $compileOptions
        $argsCC += @((Join-Path $PSScriptRoot $source),'/link','/INCREMENTAL:NO','/Brepro',"/IMPLIB:$stem.lib") + $libraries + $linkOptions
        & $compiler @argsCC
        if ($LASTEXITCODE -ne 0) { throw "$name compilation failed with code $LASTEXITCODE." }
    } finally {
        foreach ($extension in '.obj','.lib','.exp') { [IO.File]::Delete($stem + $extension) }
    }
}

Build-NativeHelper 'VectorScores.c' 'FrameTwins.Simd.dll' @('/LD') @()
if (Test-Path -LiteralPath (Join-Path $ffInclude 'libavformat\avformat.h')) {
    Build-NativeHelper 'MetadataReader.c' 'FrameTwins.Metadata.exe' @("/I$ffInclude") @('/SUBSYSTEM:CONSOLE')
    if ((Test-Path -LiteralPath (Join-Path $ffInclude 'libavfilter\avfilter.h')) -and [version]$toolName -ge [version]'14.39') {
        Build-NativeHelper 'TimelineValidator.c' 'FrameTwins.Validate2.exe' @("/I$ffInclude") @('/SUBSYSTEM:CONSOLE')
        Get-Item -LiteralPath (Join-Path $OutputDirectory 'FrameTwins.Validate2.exe')
    }
} else {
    Write-Output 'FFmpeg development headers are unavailable. The finder can use FFprobe directly.'
}
