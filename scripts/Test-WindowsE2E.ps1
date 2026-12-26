[CmdletBinding()]
param(
    # The Viewer built from this commit is the reference for the screenshot comparison.
    [string]$BaseRef = "origin/main",
    [switch]$SkipUnitTests
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$work = Join-Path $repoRoot ("artifacts/e2e-{0}" -f (Get-Date -Format "yyyyMMdd-HHmmss"))
$build = Join-Path $work "build"
$baseBuild = Join-Path $work "base"
$baseSource = Join-Path ([IO.Path]::GetTempPath()) ("wt-base-{0}" -f [Guid]::NewGuid().ToString("N").Substring(0, 8))

function Invoke-Native {
    param([Parameter(Mandatory = $true)][string]$Command, [string[]]$Arguments)
    Write-Host "> $Command $($Arguments -join ' ')"
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command failed with exit code $LASTEXITCODE." }
}

function Build-Viewer {
    param([string]$SourceRoot, [string]$Destination)
    Invoke-Native dotnet @("build", (Join-Path $SourceRoot "WinTracker.Viewer/WinTracker.Viewer.csproj"), "-c", "Release", "-r", "win-x64",
        "-p:OutDir=$Destination\\", "--self-contained", "true", "-p:WindowsAppSDKSelfContained=true", "-v", "quiet")
}

$exitCode = 1
Push-Location $repoRoot
try {
    if (-not $SkipUnitTests) {
        Invoke-Native dotnet @("test", "WinTracker.Collector.Tests")
        Invoke-Native dotnet @("test", "WinTracker.Viewer.Tests")
        if (Get-Command node -ErrorAction SilentlyContinue) {
            Invoke-Native node (@("--test") + @(Get-ChildItem "browser-extension/tests/*.test.js" | ForEach-Object { $_.FullName }))
        }
        else { Write-Warning "Node.js was not found. Extension tests were skipped." }
    }

    foreach ($project in @(@("WinTracker.Collector", "collector"), @("WinTracker.BrowserHost", "browser-host"))) {
        Invoke-Native dotnet @("publish", $project[0], "-c", "Release", "-r", "win-x64", "--self-contained", "true", "-o", (Join-Path $build $project[1]), "-v", "quiet")
    }
    Build-Viewer $repoRoot (Join-Path $build "viewer")
    Copy-Item -LiteralPath $PSScriptRoot -Destination (Join-Path $build "scripts") -Recurse

    Invoke-Native git @("worktree", "add", "--detach", $baseSource, $BaseRef)
    Build-Viewer $baseSource $baseBuild

    # Keep the system code page, so that messages from powershell.exe and schtasks.exe stay readable.
    $env:DOTNET_CLI_CONSOLE_USE_DEFAULT_ENCODING = "1"
    & dotnet run --project tests/WinTracker.E2E -c Release -- $build (Join-Path $work "result") (Join-Path $baseBuild "WinTracker.Viewer.exe")
    $exitCode = $LASTEXITCODE
}
finally {
    # Only folders created by this run are removed; screenshots and logs are kept.
    if (Test-Path -LiteralPath $baseSource) { & git worktree remove --force $baseSource }
    foreach ($directory in @($build, $baseBuild)) {
        if (Test-Path -LiteralPath $directory) { Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction Continue }
    }
    Pop-Location
}
exit $exitCode
