[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot

# $ErrorActionPreference does not apply to native programs: check every exit code explicitly.
function Invoke-Checked {
    param(
        [Parameter(Mandatory)][string]$Program,
        [Parameter(Mandatory)][string[]]$Arguments
    )

    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Falha (código $LASTEXITCODE): $Program $($Arguments -join ' ')"
    }
}

Push-Location -LiteralPath $repositoryRoot
try {
    Invoke-Checked dotnet @('restore', 'AJP.Remote.slnx', '--locked-mode')
    Invoke-Checked dotnet @('build', 'AJP.Remote.slnx', '--no-restore', '--configuration', 'Release')
    Invoke-Checked dotnet @('test', '--solution', 'AJP.Remote.slnx', '--no-build', '--configuration', 'Release')

    # 'dotnet list --vulnerable' returns 0 even when it finds vulnerabilities; inspect the JSON report.
    $report = dotnet list AJP.Remote.slnx package --vulnerable --include-transitive --format json | Out-String
    if ($LASTEXITCODE -ne 0) { throw 'A auditoria de pacotes NuGet falhou.' }
    if ($report -match '"vulnerabilities"\s*:') { throw "Pacotes NuGet vulneráveis encontrados:`n$report" }

    $ffmpeg = Get-ChildItem -Recurse -File -Include 'packages.lock.json','*.csproj' -Path src,tests |
        Select-String -Pattern 'SIPSorceryMedia\.FFmpeg'
    if ($ffmpeg) { throw 'SIPSorceryMedia.FFmpeg é proibido pelo ADR 0001.' }
    $sipRefs = Get-ChildItem -Recurse -File -Filter '*.csproj' -Path src |
        Select-String -Pattern 'PackageReference Include="SIPSorcery"' -SimpleMatch |
        Where-Object { $_.Path -notlike '*Ajp.Remote.Transport.csproj' }
    if ($sipRefs) { throw 'SIPSorcery só pode ser referenciado por Ajp.Remote.Transport (ADR 0001).' }

    Push-Location -LiteralPath (Join-Path $repositoryRoot 'cloudflare')
    try {
        Invoke-Checked npm @('ci')
        Invoke-Checked npm @('run', 'lint')
        Invoke-Checked npm @('run', 'typecheck')
        Invoke-Checked npm @('run', 'd1:migrate:local')
        Invoke-Checked npm @('test')
        Invoke-Checked npm @('audit', '--audit-level=high')
    }
    finally {
        Pop-Location
    }
}
finally {
    Pop-Location
}
