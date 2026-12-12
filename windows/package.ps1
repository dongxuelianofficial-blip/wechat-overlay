param([string]$OutputDir = (Join-Path $PSScriptRoot '..\dist'))
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$metadataRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\UnionMetadata'
$metadata = Get-ChildItem -LiteralPath $metadataRoot -Directory |
    Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
    Sort-Object { [version]$_.Name } -Descending |
    ForEach-Object { Get-Item -LiteralPath (Join-Path $_.FullName 'Windows.winmd') -ErrorAction SilentlyContinue } |
    Select-Object -First 1
if (-not $metadata) { throw 'Install Windows SDK 10 or 11 with the Windows.winmd reference metadata.' }

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$resolvedOutput = (Resolve-Path -LiteralPath $OutputDir).Path
$staging = Join-Path ([IO.Path]::GetTempPath()) ('wechat-overlay-build-' + [guid]::NewGuid().ToString('N'))
$package = Join-Path $staging 'package'
New-Item -ItemType Directory -Path $package -Force | Out-Null
try {
    $desktopShell = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    & $desktopShell -NoProfile -File (Join-Path $PSScriptRoot 'make-anchors.ps1') -OutputDir $staging
    if ($LASTEXITCODE -ne 0) { throw "Cannot generate the tracking glyphs ($LASTEXITCODE)." }
    $compiler = Join-Path $framework 'csc.exe'
    $output = Join-Path $package 'WeChatOverlay.exe'
    $argsForCompiler = @(
        '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/warnaserror+',
        '/main:WeixinOverlay', "/out:$output",
        '/reference:System.Drawing.dll', '/reference:System.Windows.Forms.dll',
        "/reference:$(Join-Path $framework 'System.Runtime.WindowsRuntime.dll')",
        "/reference:$(Join-Path $framework 'System.Runtime.dll')",
        "/reference:$($metadata.FullName)"
    )
    foreach ($glyph in @('close','mic','pin','scissors','voice')) {
        $argsForCompiler += "/resource:$(Join-Path $staging ('anchor-' + $glyph + '.png')),WeixinAnchor.$glyph"
    }
    foreach ($name in @('WeixinOverlay','WeixinAnchors','WeixinAudio','WeixinTheme')) {
        $argsForCompiler += Join-Path $PSScriptRoot ($name + '.cs')
    }
    & $compiler @argsForCompiler
    if ($LASTEXITCODE -ne 0) { throw "Windows overlay build failed ($LASTEXITCODE)." }

    Copy-Item -LiteralPath (Join-Path $root 'README.md'),(Join-Path $root 'LICENSE') -Destination $package
    $destination = Join-Path $resolvedOutput 'WeChatOverlay-windows-x64.zip'
    Compress-Archive -Path (Join-Path $package '*') -DestinationPath $destination -Force
    Get-Item -LiteralPath $destination
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $actual = [IO.Path]::GetFullPath($staging)
    if ($actual.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -and
        ([IO.Path]::GetFileName($actual) -match '^wechat-overlay-build-[a-f0-9]{32}$')) {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}