# Refreshes winget's app lists (falling back to the copy inside App Installer if the App execution alias is off) and decodes source errors.
#use apps-inspect
$command = Microsoft.PowerShell.Core\Get-Command -Name winget.exe -CommandType Application -ErrorAction SilentlyContinue | Microsoft.PowerShell.Utility\Select-Object -First 1
if ($command) { $winget = $command.Source }
else {
  $package = app 'Microsoft.DesktopAppInstaller'
  $winget = $null
  if ($package) {
    $direct = Microsoft.PowerShell.Management\Join-Path $package.InstallLocation 'winget.exe'
    if (Microsoft.PowerShell.Management\Test-Path -LiteralPath $direct) { $winget = $direct }
  }
  if (-not $winget) {
    next 'Install or update App Installer from the Microsoft Store.'
    throw 'winget was not found. Install or update App Installer from the Microsoft Store.'
  }
  say 'The winget command is turned off for this account (Settings, Apps, Advanced app settings, App execution aliases, App Installer). Running winget from where App Installer keeps it.'
}
$out = @(& $winget source update --disable-interactivity 2>&1)
$code = $LASTEXITCODE
foreach ($line in $out) { $t = "$line".Trim(); if ($t) { say $t } }
if ($code -ne 0) {
  $joined = ($out | Microsoft.PowerShell.Core\ForEach-Object { "$_" }) -join ' '
  $hex = if ($joined -match '(0x[0-9A-Fa-f]{8})') { $Matches[1].ToLowerInvariant() } elseif ($code -lt 0) { '0x' + ([uint32]$code).ToString('x8') } else { '' }
  $meaning = if ($hex) { decodeAppError $hex } else { '' }
  if ($meaning) { say "Error $hex means: $meaning." }
  if ($hex -eq '0x80072ee7') { next 'Run Fix DNS and websites not loading.' }
  elseif ($hex -in @('0x80072efd', '0x80072ee2')) { next 'Run Turn off a stuck proxy or check your internet connection.' }
  else { next 'Open an administrator terminal and run: winget source reset --force' }
  exit 1
}
say 'Refreshed winget app sources.'
exit 0
