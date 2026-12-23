# Run from PowerShell on Windows with .NET Framework 4.8.
$ErrorActionPreference = 'Stop'
$source = Join-Path (Split-Path -Parent $PSScriptRoot) 'Source'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('FrameTwinsTests-' + [Guid]::NewGuid().ToString('N'))
$binary = Join-Path $scratch 'MatchStability.exe'
$refs = @('System', 'System.Core', 'System.Drawing', 'System.Security', 'System.Xml',
    'System.Xml.Linq', 'System.Windows.Forms', 'System.Xaml', 'WPF\WindowsBase',
    'WPF\PresentationCore', 'WPF\PresentationFramework')
$options = @('/nologo', '/platform:x64', '/langversion:5', '/optimize+', '/main:FrameTwins.PartialMatcher', "/out:$binary")
$options += $refs | ForEach-Object { "/reference:$(Join-Path $framework ($_ + '.dll'))" }
$options += Get-ChildItem -LiteralPath $source -File -Filter '*.cs' | ForEach-Object FullName
$options += Join-Path $PSScriptRoot 'MatchStability.cs'
[void][IO.Directory]::CreateDirectory($scratch)
try {
    & (Join-Path $framework 'csc.exe') @options
    if ($LASTEXITCODE) { throw "Test build failed ($LASTEXITCODE)." }
    & $binary $scratch
    if ($LASTEXITCODE) { throw "Match stability test failed ($LASTEXITCODE)." }
} finally {
    [IO.File]::Delete($binary)
    [IO.Directory]::Delete($scratch)
}
