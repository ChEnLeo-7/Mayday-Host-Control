[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Game
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
& (Join-Path $root 'verify.ps1') -Game $Game
if ($LASTEXITCODE -ne 0) { throw 'Verification failed' }

# The package name follows manifest.json, so bumping the version never leaves a stale file name.
$manifestPath = Join-Path $root 'manifest.json'
# PS5.1 的 Get-Content -Raw 无 -Encoding 会按 ANSI 读无 BOM 的 UTF-8 中文清单（与 verify.ps1 同款问题）。
$manifestText = [System.IO.File]::ReadAllText($manifestPath, (New-Object System.Text.UTF8Encoding($false)))
$manifest = ConvertFrom-Json -InputObject $manifestText
$version = [string]$manifest.version
if ([string]::IsNullOrWhiteSpace($version)) { throw "manifest.json has no version: $manifestPath" }
$packageName = "Mayday-Host-Control-$version"

$dist = Join-Path $root 'dist'
$stage = Join-Path $dist $packageName
$tempZip = Join-Path $dist ($packageName + '.zip')
$package = Join-Path $dist ($packageName + '.maydaymod')
$resolvedRoot = [System.IO.Path]::GetFullPath($root) + [System.IO.Path]::DirectorySeparatorChar
foreach ($path in @($stage, $tempZip, $package)) {
    if (-not [System.IO.Path]::GetFullPath($path).StartsWith($resolvedRoot, [System.StringComparison]::OrdinalIgnoreCase)) { throw "Unsafe package path: $path" }
}
Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $package -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'Mods') | Out-Null
Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $stage 'manifest.json')
Copy-Item -LiteralPath (Join-Path $root 'src\bin\Release\Mayday.HostControl.dll') -Destination (Join-Path $stage 'Mods\Mayday.HostControl.dll')

# 包内条目名必须是正斜杠（ZIP 规范 + 管理器校验），Compress-Archive 在 Windows 上会写反斜杠。
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$entries = @(
    @{ Source = (Join-Path $stage 'manifest.json'); Name = 'manifest.json' },
    @{ Source = (Join-Path $stage 'Mods\Mayday.HostControl.dll'); Name = 'Mods/Mayday.HostControl.dll' }
)
foreach ($e in $entries) {
    if ([System.IO.Path]::GetFileName($e.Name) -ne [System.IO.Path]::GetFileName($e.Source)) { throw "条目名不匹配：$($e.Name)" }
}
$stream = [System.IO.File]::Open($tempZip, [System.IO.FileMode]::Create)
try {
    $archive = New-Object System.IO.Compression.ZipArchive($stream, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($e in $entries) {
            if ($e.Name.Contains('\') -or $e.Name.Contains('..')) { throw "非法条目名：$($e.Name)" }
            $entry = $archive.CreateEntry($e.Name, [System.IO.Compression.CompressionLevel]::Optimal)
            $entryStream = $entry.Open()
            try {
                $bytes = [System.IO.File]::ReadAllBytes($e.Source)
                $entryStream.Write($bytes, 0, $bytes.Length)
            } finally { $entryStream.Dispose() }
        }
    } finally { $archive.Dispose() }
} finally { $stream.Dispose() }
Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
Move-Item -LiteralPath $tempZip -Destination $package
$hash = Get-FileHash -LiteralPath $package -Algorithm SHA256
Write-Host "Version: $version" -ForegroundColor Green
Write-Host "Package: $package" -ForegroundColor Green
Write-Host "SHA256: $($hash.Hash)" -ForegroundColor Green
