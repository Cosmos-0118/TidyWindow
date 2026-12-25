# Registers the Xbox and Gaming Services apps that this account already has again without installing missing ones.
#use apps
$failed = 0; $hasGs = $false; $repairedBad = 0
foreach ($name in 'Microsoft.GamingServices', 'Microsoft.XboxIdentityProvider', 'Microsoft.GamingApp', 'Microsoft.XboxGamingOverlay') {
  $package = app $name
  if (-not $package) { say "$name is not installed for this account."; continue }
  if ($name -eq 'Microsoft.GamingServices') { $hasGs = $true }
  $wasBad = [bool](appProblem $package)
  try {
    Appx\Add-AppxPackage -DisableDevelopmentMode -Register (Microsoft.PowerShell.Management\Join-Path $package.InstallLocation 'AppXManifest.xml')
    if ($wasBad) { $repairedBad++ }
    say "Registered $name (version $($package.Version))."
  } catch {
    $failed++
    say ("Could not register ${name}: " + (reason $_))
  }
}
if ($repairedBad -gt 0) { fixed 'Damaged Xbox or Gaming Services apps were registered again.' }
if ($failed -gt 0) { exit 1 }
if (-not $hasGs) {
  say 'Gaming Services is not installed. Open the Microsoft Store, search for Gaming Services and install it; games and the Xbox app need it.'
  next 'Open the Microsoft Store, search for Gaming Services and install it.'
  exit 2
}
exit 0
