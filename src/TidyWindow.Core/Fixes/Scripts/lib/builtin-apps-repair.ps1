#use builtin-apps-check
# Shared repair helper for built-in Windows apps. Only registers an app the account still has, from its own manifest; never installs removed apps and never forces open apps closed.
function repairBuiltinApp([string]$name, [string]$title) {
  $package = app $name
  if (-not $package) { say "$title is not installed for this account, so there is nothing to repair. Install it from the Microsoft Store if you want it."; exit 4 }
  $entry = builtinAppList | Microsoft.PowerShell.Core\Where-Object { $_.Name -eq $name } | Microsoft.PowerShell.Utility\Select-Object -First 1
  $wasBad = [bool](appProblem $package)
  if (-not $wasBad -and $entry) { $wasBad = (@(crashDetails $entry.Exes 7).Count -ge 2) }
  try {
    Appx\Add-AppxPackage -DisableDevelopmentMode -Register (Microsoft.PowerShell.Management\Join-Path $package.InstallLocation 'AppXManifest.xml')
    if ($wasBad) { fixed "$title was registered again." }
    else { say "$title was registered again (version $($package.Version))." }
    exit 0
  } catch {
    $why = reason $_
    if ($why -match '0x80073D02|in use') {
      say "$title is open. Close it and run this fix again."
      next "Close $title and run this fix again."
    } else {
      say "$title could not be registered again: $why"
    }
    exit 1
  }
}
function repairDamagedBuiltinApps {
  $repaired = 0; $failed = 0
  foreach ($entry in (builtinAppList)) {
    $package = app $entry.Name
    if (-not $package) { continue }
    $why = appProblem $package
    $crashed = @(crashDetails $entry.Exes 7)
    if (-not $why -and $crashed.Count -lt 2) { continue }
    say "Repairing $($entry.Title)..."
    try {
      Appx\Add-AppxPackage -DisableDevelopmentMode -Register (Microsoft.PowerShell.Management\Join-Path $package.InstallLocation 'AppXManifest.xml')
      fixed "$($entry.Title) was registered again."
      say "$($entry.Name) $($package.Version) registered."
      $repaired++
    } catch {
      $err = reason $_
      $failed++
      if ($err -match '0x80073D02|in use') {
        say "$($entry.Title) is open. Close it and run this fix again."
        next "Close $($entry.Title) and run this fix again."
      } else {
        say "$($entry.Title) could not be registered again: $err"
      }
    }
  }
  if ($repaired -eq 0 -and $failed -eq 0) { say 'No installed built-in app needed repair.' }
  if ($failed -gt 0) { exit 1 }
  exit 0
}
