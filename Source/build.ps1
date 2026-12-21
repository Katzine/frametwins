param([string]$OutputDirectory = (Join-Path $PSScriptRoot '..'), [string]$RustCompiler, [string]$VerifiedMatcher)
$ErrorActionPreference = 'Stop'
$output = [System.IO.Path]::GetFullPath($OutputDirectory)
[System.IO.Directory]::CreateDirectory($output) | Out-Null
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$refs = @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Security.dll', 'System.Xml.dll', 'System.Xml.Linq.dll', 'System.Windows.Forms.dll', 'System.Xaml.dll', 'WPF\WindowsBase.dll', 'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll')
$options = @('/nologo', '/target:winexe', '/platform:x64', '/langversion:5', '/optimize+', '/utf8output', "/out:$(Join-Path $output 'FrameTwins.exe')", "/win32manifest:$(Join-Path $PSScriptRoot 'app.manifest')", "/win32icon:$(Join-Path $PSScriptRoot 'FrameTwins.ico')")
$options += $refs | ForEach-Object { "/reference:$(Join-Path $framework $_)" }
$options += @('MainWindow.xaml','VideoCard.xaml','ComparisonRow.xaml','EmptyFoldersDialog.xaml','ThemedControls.xaml','Dark.xaml','Light.xaml') | ForEach-Object { "/resource:$(Join-Path $PSScriptRoot $_),$_" }
$options += Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -File | ForEach-Object FullName
# Only the tested source set may share the 1.16 feature identity. Custom builds and
# future changes automatically get a fresh identity from their own managed module.
$inputs = Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object {
    $_.Extension -in '.cs','.c','.rs','.config','.manifest' -or $_.Name -eq 'BuildMetadataReader.ps1'
} | Sort-Object Name
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $fingerprints = foreach ($inputFile in $inputs) {
        $stream = [IO.File]::OpenRead($inputFile.FullName)
        try { $inputFile.Name + ':' + [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','') }
        finally { $stream.Dispose() }
    }
    $hashInput = [Text.Encoding]::UTF8.GetBytes(($fingerprints -join "`n"))
    $sourceIdentity = [BitConverter]::ToString($sha.ComputeHash($hashInput)).Replace('-','')
} finally { $sha.Dispose() }
if ($sourceIdentity -eq 'A52409788F00EB442C1E47A99B49F351F75328B78FC8A5279278518BEDC8879B') { $options += '/define:REUSE_VERIFIED_116_FEATURES' }
# Keep the CPU probe on baseline x64. Only the three AVX2 functions in
# MatchScores.rs may use AVX2. No Cargo packages or runtime installs are needed.
if ($VerifiedMatcher -and $RustCompiler) { throw 'Choose a Rust compiler or a verified matcher.' }
if (!$RustCompiler -and !$VerifiedMatcher) {
    $rust = Get-Command -Name rustc.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($rust) { $RustCompiler = $rust.Source }
}
$stem = Join-Path $output ([guid]::NewGuid().ToString('N'))
try {
    if ($VerifiedMatcher) {
        # Reuse the released Rust code only while both input sources are identical.
        if ((Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'MatchScores.rs')).Hash -ne '8AF81F4672545EF743CF5319DA72F72CFDA1925B34D110758CC5A19D7660CC68' -or
            (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'PictureScores.rs')).Hash -ne '87F94DA577580BFF12D60AFBF9B0E9803FC7F8A3E749D1E721FF5364A3EA037E') {
            throw 'Rust sources changed. Recompile the matcher.'
        }
        Copy-Item -LiteralPath $VerifiedMatcher -Destination "$stem.dll"
        if ((Get-FileHash -LiteralPath "$stem.dll").Hash -ne 'CD41EF4E070F7DBF93B3A923F43531CEC08089B268EBDA6458254769CC736DB4') {
            throw 'Unrecognized matcher binary.'
        }
    } elseif ($RustCompiler) {
        & $RustCompiler --edition 2021 --crate-name match_scores --crate-type cdylib --target x86_64-pc-windows-msvc `
            -C opt-level=3 -C codegen-units=1 -C panic=abort -C target-feature=+crt-static -C strip=symbols `
            (Join-Path $PSScriptRoot 'MatchScores.rs') -o "$stem.dll"
        if ($LASTEXITCODE -ne 0) { throw "Rust compilation failed with code $LASTEXITCODE." }
    }
    if ($RustCompiler -or $VerifiedMatcher) {
        $dll = Join-Path $output 'FrameTwins.Match.dll'
        if (!$VerifiedMatcher -or (Get-Item -LiteralPath $VerifiedMatcher).FullName -ne $dll) {
            Copy-Item -LiteralPath "$stem.dll" -Destination $dll -Force
        }
        $sha = [Security.Cryptography.SHA256]::Create()
        try { [IO.File]::WriteAllBytes("$stem.sha256", $sha.ComputeHash([IO.File]::ReadAllBytes("$stem.dll"))) }
        finally { $sha.Dispose() }
        $options += "/resource:$stem.sha256,FrameTwins.Match.sha256"
    } else {
        Write-Output 'Rust compiler unavailable. Using the managed matcher.'
    }
    & $compiler @options
    if ($LASTEXITCODE -ne 0) { throw "C# compilation failed with code $LASTEXITCODE." }
} finally {
    foreach ($suffix in '.sha256','.dll','.dll.lib','.dll.exp','.pdb') { [IO.File]::Delete($stem + $suffix) }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'App.config') -Destination (Join-Path $output 'FrameTwins.exe.config') -Force
& (Join-Path $PSScriptRoot 'BuildMetadataReader.ps1') -OutputDirectory $output
Write-Output (Join-Path $output 'FrameTwins.exe')
