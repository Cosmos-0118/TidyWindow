# Registers App Installer again for this account, falling back to its package family name when the account has lost it.
#use apps
$package = app 'Microsoft.DesktopAppInstaller'
$wasBad = (-not $package) -or [bool](appProblem $package)
if (-not $package) {
  say 'App Installer is not registered for this account. Asking Windows to register the copy it keeps for every account.'
  try { Appx\Add-AppxPackage -RegisterByFamilyName -MainPackage Microsoft.DesktopAppInstaller_8wekyb3d8bbwe }
  catch {
    $why = reason $_
    say "Registration failed: $why"
    next 'Update App Installer from the Microsoft Store and run this fix again.'
    throw "Windows could not register it: $why Update App Installer from the Microsoft Store and try again."
  }
  $package = app 'Microsoft.DesktopAppInstaller'
  if (-not $package) {
    next 'Install or update App Installer from the Microsoft Store and run this fix again.'
    throw 'App Installer is not on this PC. Update App Installer from the Microsoft Store and try again.'
  }
} else {
  Appx\Add-AppxPackage -DisableDevelopmentMode -ForceApplicationShutdown -Register (Microsoft.PowerShell.Management\Join-Path $package.InstallLocation 'AppXManifest.xml')
}
say "Registered $($package.Name) $($package.Version)."
if ($wasBad) { fixed 'App Installer was registered again.' }
exit 0
