# Checks App Installer registration, the winget command alias, winget --version, winget source list and shared components. Nothing is changed.
#use apps-inspect
$pkg = app 'Microsoft.DesktopAppInstaller'
if (-not $pkg) {
  say 'Microsoft.DesktopAppInstaller is not registered for this account.'
  problem 'App Installer is not registered for your account.'
} else {
  $why = appProblem $pkg
  if ($why) {
    say "Microsoft.DesktopAppInstaller $($pkg.Version): $why."
    problem 'App Installer is damaged.'
  } else {
    say "Microsoft.DesktopAppInstaller $($pkg.Version) is registered."
    good 'App Installer is registered and healthy.'
  }
}

$cmd = Microsoft.PowerShell.Core\Get-Command -Name winget.exe -CommandType Application -ErrorAction SilentlyContinue | Microsoft.PowerShell.Utility\Select-Object -First 1
$winget = $null
if ($cmd) {
  $winget = $cmd.Source
  say "winget command path: $winget"
  good 'The winget command is available.'
} elseif ($pkg) {
  $direct = Microsoft.PowerShell.Management\Join-Path $pkg.InstallLocation 'winget.exe'
  if ([IO.File]::Exists($direct)) {
    $winget = $direct
    say "winget.exe exists at $direct but is not on PATH (App execution alias is off)."
    problem 'The winget command is turned off for your account, so terminals cannot find it.'
    next 'Turn App Installer back on in Settings > Apps > Advanced app settings > App execution aliases.'
  } else {
    say "winget.exe is missing from $($pkg.InstallLocation)."
    problem 'The winget program file is missing from App Installer.'
  }
} else {
  problem 'winget was not found on this PC.'
}

if ($winget) {
  $verOut = @(& $winget --version 2>&1)
  $verCode = $LASTEXITCODE
  $verText = ($verOut | Microsoft.PowerShell.Core\ForEach-Object { "$_" }) -join ' '
  if ($verCode -ne 0 -or -not ($verText -match 'v?\d+\.\d+')) {
    $hex = if ($verText -match '(0x[0-9A-Fa-f]{8})') { $Matches[1].ToLowerInvariant() } elseif ($verCode -lt 0) { '0x' + ([uint32]$verCode).ToString('x8') } else { '' }
    $meaning = if ($hex) { decodeAppError $hex } else { '' }
    say ("winget --version exited $verCode" + $(if ($hex) { " ($hex)" } else { '' }) + $(if ($meaning) { ": $meaning" } else { '' }) + '.')
    problem 'winget failed to start.'
  } else {
    say "winget version: $($verText.Trim())."
    good 'winget runs normally.'
  }

  $srcOut = @(& $winget source list --disable-interactivity 2>&1)
  $srcCode = $LASTEXITCODE
  $srcLines = @($srcOut | Microsoft.PowerShell.Core\ForEach-Object { "$_" })
  $srcText = $srcLines -join ' '
  if ($srcCode -ne 0) {
    $hex = if ($srcText -match '(0x[0-9A-Fa-f]{8})') { $Matches[1].ToLowerInvariant() } elseif ($srcCode -lt 0) { '0x' + ([uint32]$srcCode).ToString('x8') } else { '' }
    $meaning = if ($hex) { decodeAppError $hex } else { '' }
    say ("winget source list exited $srcCode" + $(if ($hex) { " ($hex)" } else { '' }) + $(if ($meaning) { ": $meaning" } else { '' }) + '.')
    $detail = if ($meaning) { " (${hex}: $meaning)" } elseif ($hex) { " ($hex)" } else { '' }
    problem "winget could not list its app sources$detail."
    if ($hex -in @('0x8a15000f', '0x801901a0')) {
      next 'If refreshing sources does not clear this, open an administrator terminal and run: winget source reset --force'
    } elseif ($hex -eq '0x80072ee7') {
      next 'Run Fix DNS and websites not loading.'
    } elseif ($hex -in @('0x80072efd', '0x80072ee2')) {
      next 'Run Turn off a stuck proxy or check your internet connection.'
    }
  } else {
    $hasWinget = ($srcLines | Microsoft.PowerShell.Core\Where-Object { $_ -match '^\s*winget\s+' }).Count -gt 0
    if (-not $hasWinget) {
      problem 'The default winget app list is missing.'
      next 'Open an administrator terminal and run: winget source reset --force'
    } else {
      good 'winget app sources are configured.'
    }
  }
}

checkFrameworks @('Microsoft.VCLibs.140.00.UWPDesktop') $false
finish
