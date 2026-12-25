# Registers the Windows Security app again for this account, falling back to its package family name when the account has lost it.
#use apps
$package = app 'Microsoft.SecHealthUI'
$wasBad = (-not $package) -or [bool](appProblem $package)
if (-not $package) {
  say 'The Windows Security app is not registered for this account. Asking Windows to register the copy it keeps for every account.'
  try { Appx\Add-AppxPackage -RegisterByFamilyName -MainPackage Microsoft.SecHealthUI_8wekyb3d8bbwe }
  catch {
    $why = reason $_
    say "Registration failed: $why"
    next 'Run Windows Update to restore the Windows Security app, then run this fix again.'
    throw "Windows could not register it: $why Run Windows Update and try again."
  }
  $package = app 'Microsoft.SecHealthUI'
  if (-not $package) {
    next 'Run Windows Update to restore the Windows Security app, then run this fix again.'
    throw 'The Windows Security app is not on this PC. Run Windows Update and try again.'
  }
} else {
  Appx\Add-AppxPackage -DisableDevelopmentMode -ForceApplicationShutdown -Register (Microsoft.PowerShell.Management\Join-Path $package.InstallLocation 'AppXManifest.xml')
}
say "Registered $($package.Name) $($package.Version)."
if ($wasBad) { fixed 'The Windows Security app was registered again.' }
exit 0
