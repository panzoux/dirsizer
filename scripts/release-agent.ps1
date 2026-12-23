#Requires -Version 7
<#
.SYNOPSIS
    Builds, tests and packages dirsizer-agent, and optionally adds it to a GitHub release.

.DESCRIPTION
    Creates dist\dirsizer-agent-v<version>-win-x64.zip with dirsizer-agent.exe, AGENT-SETUP.md (instructions that an AI
    assistant can follow) and LICENSE. The packaged executable must pass its self-tests and Test-Agent.ps1.

    The version is shared with the other tools, so -Publish adds the ZIP to the existing release v<version>. Run
    release.ps1 -Publish first, and this script from the same commit.

.PARAMETER Publish
    Upload the ZIP to the GitHub release v<version>.

.EXAMPLE
    pwsh -File scripts\release-agent.ps1

.EXAMPLE
    pwsh -File scripts\release-agent.ps1 -Publish
#>
[CmdletBinding()]
param([switch]$Publish)

$ErrorActionPreference = 'Stop'
$Repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$GitHubRepo = 'panzoux/dirsizer'
$Runtime = 'win-x64'

function Invoke-Native([string]$What, [scriptblock]$Command) {
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)" }
}

# The NativeAOT link step needs vswhere.exe; see release.ps1.
if (-not (Get-Command vswhere.exe -ErrorAction SilentlyContinue)) {
    $installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
    if (Test-Path (Join-Path $installer 'vswhere.exe')) { $env:PATH = "$env:PATH;$installer" }
    else { Write-Warning 'vswhere.exe was not found; the NativeAOT link step will fail unless the Visual Studio C++ build tools are installed.' }
}

[xml]$props = Get-Content (Join-Path $Repo 'Directory.Build.props') -Raw
$Version = "$($props.Project.PropertyGroup.Version | Select-Object -First 1)".Trim()
if ($Version -notmatch '^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$') { throw "invalid project version: $Version" }
$Tag = "v$Version"

if ($Publish) {
    $dirty = & git -C $Repo status --porcelain
    if ($dirty) { throw "working tree is not clean:`n$($dirty -join "`n")" }
    $tagged = & git -C $Repo rev-parse -q --verify "refs/tags/$Tag^{commit}"
    if (-not $tagged) { throw "tag $Tag does not exist. Run release.ps1 -Publish first." }
    if ($tagged -ne (& git -C $Repo rev-parse HEAD)) { throw "HEAD is not the commit of $Tag. Check out $Tag, so that every executable of the release has the same source." }
    Invoke-Native "gh release view $Tag" { gh release view $Tag --repo $GitHubRepo --json tagName | Out-Null }
}

$Dist = Join-Path $Repo 'dist'
$PublishDir = Join-Path $Dist 'publish-agent'
$Name = "dirsizer-agent-$Tag-$Runtime"
$Stage = Join-Path $Dist $Name
$Zip = Join-Path $Dist "$Name.zip"
foreach ($old in $PublishDir, $Stage, $Zip) { if (Test-Path $old) { Remove-Item $old -Recurse -Force } }

Write-Host "dirsizer-agent $Tag -- runtime: $Runtime" -ForegroundColor Cyan
Invoke-Native 'dotnet publish' {
    dotnet publish (Join-Path $Repo 'src\DirSizer.Agent\DirSizer.Agent.csproj') -c Release -r $Runtime --self-contained true -o $PublishDir
}
New-Item -ItemType Directory -Force $Stage | Out-Null
$exe = Join-Path $Stage 'dirsizer-agent.exe'
Copy-Item (Join-Path $PublishDir 'dirsizer-agent.exe') $exe
Copy-Item (Join-Path $Repo 'docs\agent_setup.md') (Join-Path $Stage 'AGENT-SETUP.md')
Copy-Item (Join-Path $Repo 'LICENSE') (Join-Path $Stage 'LICENSE')

Write-Host "`n-- test the packaged executable --" -ForegroundColor Cyan
Invoke-Native 'self-test' { & $exe --self-test }
$testScript = Join-Path $PSScriptRoot 'Test-Agent.ps1'
$runs = 'Cli', 'Mcp', 'Session', 'Refresh' | ForEach-Object -ThrottleLimit 3 -Parallel {
    $output = pwsh -NoProfile -File $using:testScript -Mode $_ -Exe $using:exe 2>&1 | Out-String
    [pscustomobject]@{ Mode = $_; ExitCode = $LASTEXITCODE; Output = $output }
}
foreach ($run in $runs) { Write-Host "Test-Agent.ps1 -Mode $($run.Mode): exit code $($run.ExitCode)`n$($run.Output)" }
# Exit code 2 means that too little memory was free to test the index. That is not a pass either.
$failed = @($runs | Where-Object ExitCode -ne 0)
if ($runs.Count -ne 4 -or $failed.Count -ne 0) { throw "Test-Agent.ps1 failed: $($failed.Mode -join ', ')" }

Compress-Archive -Path (Join-Path $Stage '*') -DestinationPath $Zip -CompressionLevel Optimal
$hash = (Get-FileHash $Zip -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host ("  {0}  {1:N0} bytes  sha256:{2}" -f $Zip, (Get-Item $Zip).Length, $hash) -ForegroundColor Green

if (-not $Publish) {
    Write-Host "`nPackaged dirsizer-agent. Not published (no -Publish)." -ForegroundColor Cyan
    exit 0
}
Invoke-Native 'gh release upload' { gh release upload $Tag $Zip --repo $GitHubRepo }
Write-Host "`nAdded $Name.zip to $Tag." -ForegroundColor Green
