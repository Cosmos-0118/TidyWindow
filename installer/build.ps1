# Builds TidyWindow-Setup-<version>.exe from a self-contained publish folder.
#   pwsh installer/build.ps1 -Version 5.0.0 -PublishDir artifacts/publish
# Needs Inno Setup 7 (winget install --id JRSoftware.InnoSetup.7; CI pins 7.1.1, the version the script is written for).
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$PublishDir,
    [string]$OutDir = 'artifacts'
)
$ErrorActionPreference = 'Stop'

# The script stamps the version into Setup's version resource as <Version>.0, which needs exactly three numbers.
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version '$Version' must be three numbers, such as 5.0.0." }

$candidates = @(
    (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7\ISCC.exe'),
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe')
)
$iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { $iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue)?.Source }
if (-not $iscc) { throw 'Inno Setup 7 (ISCC.exe) was not found. Install it with: winget install --id JRSoftware.InnoSetup.7 (CI pins 7.1.1).' }

$publish = (Resolve-Path $PublishDir).Path
foreach ($path in 'TidyWindow.Next.exe', 'TidyWindow.Next.pri', 'Shell\MainWindow.xbf', 'CleanHost\TidyWindow.CleanHost.exe', 'CleanHost\TidyWindow.Guard.exe', 'CleanHost\TidyWindow.Guard.dll', 'CleanHost\TidyWindow.Guard.deps.json', 'CleanHost\TidyWindow.Guard.runtimeconfig.json', 'ScoutHost\TidyWindow.SearchHost.exe') {
    if (-not (Test-Path (Join-Path $publish $path))) { throw "The publish folder is missing $path." }
}
# The helpers live only in their own folders. A second copy beside the app cannot run and just adds search results.
foreach ($path in 'TidyWindow.CleanHost.exe', 'TidyWindow.Guard.exe', 'TidyWindow.SearchHost.exe') {
    if (Test-Path (Join-Path $publish $path)) { throw "The publish folder has a stray helper copy at its root: $path" }
}
New-Item -ItemType Directory -Force $OutDir | Out-Null
$out = (Resolve-Path $OutDir).Path

& $iscc /Qp "/DMyAppVersion=$Version" "/DBuildOutput=$publish" "/O$out" (Join-Path $PSScriptRoot 'TidyWindow.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE." }

$setup = Join-Path $out "TidyWindow-Setup-$Version.exe"
if (-not (Test-Path $setup)) { throw "Expected $setup was not produced." }
$setup
