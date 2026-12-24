#use apps
# Registers an app for this account again; true when it is registered afterwards. Its data and settings are kept, and it is closed if it is open.
# When the account has lost it, the family name lets Windows register the copy it keeps for every account.
function registerApp([string]$name, [string]$title, [string]$family = '') {
  $package = app $name
  try {
    if ($package) { Appx\Add-AppxPackage -DisableDevelopmentMode -ForceApplicationShutdown -Register ([IO.Path]::Combine($package.InstallLocation, 'AppxManifest.xml')) }
    elseif ($family) { say "$title is not registered for this account. Asking Windows for the copy it keeps."; Appx\Add-AppxPackage -RegisterByFamilyName -MainPackage $family }
    else { say "$title is not installed for this account, so there is nothing to register."; return $true }
    $package = app $name
    if (-not $package) { say "$title is still not registered."; return $false }
    say "$title $($package.Version) is registered."
    return $true
  } catch { say ("Could not register ${title}: " + (reason $_)); return $false }
}
