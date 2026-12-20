# Builds the portable app: one self-contained file that runs without installation, .NET or administrator rights.
[CmdletBinding()]
param(
    # Address of the relay that enables connections by ID. Empty: local network only.
    [string]$Server = '',
    [string]$OutputDirectory = 'artifacts/portable'
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repositoryRoot 'src/Ajp.Remote.Client/Ajp.Remote.Client.csproj'
$output = Join-Path $repositoryRoot $OutputDirectory
$staging = Join-Path $output 'staging'
$executable = Join-Path $output 'DeskLume.exe'

if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }

dotnet restore $project --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'O restore falhou.' }

# Native WPF libraries cannot be loaded from inside the file: they are extracted to the user's own %TEMP%\.net.
dotnet publish $project --configuration Release --runtime win-x64 --self-contained true --no-restore `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:DebugSymbols=false -p:GenerateDocumentationFile=false "-p:AjpRemoteServer=$Server" --output $staging
if ($LASTEXITCODE -ne 0) { throw 'A publicação falhou.' }

Copy-Item -LiteralPath (Join-Path $staging 'Ajp.Remote.Client.exe') -Destination $executable -Force
$loose = Get-ChildItem -LiteralPath $staging -Recurse -File | Where-Object { $_.Extension -in '.dll', '.json' }
if ($loose) { throw "O executável não ficou em um arquivo só: $($loose.Name -join ', ')" }
Remove-Item -LiteralPath $staging -Recurse -Force

$hash = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash
Set-Content -LiteralPath "$executable.sha256" -Value "$hash  DeskLume.exe"
Write-Output ("{0} ({1:N1} MB) SHA-256 {2}" -f $executable, ((Get-Item -LiteralPath $executable).Length / 1MB), $hash)
