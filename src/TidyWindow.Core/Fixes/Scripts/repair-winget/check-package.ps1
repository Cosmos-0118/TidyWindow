# Checks specifically whether App Installer is missing or damaged or winget fails to start. Nothing is changed.
#use apps
$pkg = app 'Microsoft.DesktopAppInstaller'
if (-not $pkg) {
  say 'Microsoft.DesktopAppInstaller is not registered for this account.'
  problem 'App Installer is not registered for your account.'
  finish
}
$why = appProblem $pkg
if ($why) {
  say "Microsoft.DesktopAppInstaller $($pkg.Version): $why."
  problem 'App Installer is damaged.'
  finish
}
$direct = Microsoft.PowerShell.Management\Join-Path $pkg.InstallLocation 'winget.exe'
if (-not [IO.File]::Exists($direct)) {
  say "winget.exe is missing at $direct."
  problem 'The winget program file is missing from App Installer.'
  finish
}
$null = & $direct --version 2>&1
if ($LASTEXITCODE -ne 0) {
  say "winget --version exited with $LASTEXITCODE."
  problem 'winget failed to start.'
  finish
}
good 'App Installer and winget are working.'
finish
