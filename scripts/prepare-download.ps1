# Splits the published portable app for the Worker: Cloudflare static assets accept at most 25 MiB per file.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$source = Join-Path $repositoryRoot 'artifacts/portable/DeskLume.exe'
$target = Join-Path $repositoryRoot 'cloudflare/public'
$partBytes = 20MB

if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
New-Item -ItemType Directory -Path $target | Out-Null

$bytes = [IO.File]::ReadAllBytes($source)
$parts = 0
for ($offset = 0; $offset -lt $bytes.Length; $offset += $partBytes) {
    $length = [Math]::Min($partBytes, $bytes.Length - $offset)
    $part = [byte[]]::new($length)
    [Array]::Copy($bytes, $offset, $part, 0, $length)
    [IO.File]::WriteAllBytes((Join-Path $target "app-$parts.bin"), $part)
    $parts++
}

$sha256 = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
@{ size = $bytes.Length; sha256 = $sha256; parts = $parts } | ConvertTo-Json -Compress |
    Set-Content -LiteralPath (Join-Path $target 'app.json') -NoNewline
Write-Output "$parts partes, $($bytes.Length) bytes, SHA-256 $sha256"
