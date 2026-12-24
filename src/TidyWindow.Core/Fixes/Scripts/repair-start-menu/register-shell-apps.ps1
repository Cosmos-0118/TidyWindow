# Registers the Start menu, taskbar, search and Settings apps again for this account, starting with Microsoft.UI.Xaml.CBS and falling back to the copies Windows keeps.
#use start-menu-check
$hosts = 'ShellExperienceHost', 'StartMenuExperienceHost', 'SearchApp', 'SearchUI', 'SearchHost', 'SystemSettings'
$failed = @(); $repairedBad = 0
foreach ($item in (shellPackages)) {
  $name = $item.Name
  $existing = app $name
  $wasBad = (-not $existing) -or [bool](appProblem $existing)
  $manifests = @(Appx\Get-AppxPackage -Name $name -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_ } | Microsoft.PowerShell.Core\ForEach-Object { Microsoft.PowerShell.Management\Join-Path $_.InstallLocation 'AppXManifest.xml' })
  if ($manifests.Count -eq 0) {
    $copy = Microsoft.PowerShell.Management\Join-Path $item.Folder 'AppXManifest.xml'
    if (-not (Microsoft.PowerShell.Management\Test-Path -LiteralPath $copy)) { say "$name is not installed on this Windows build."; continue }
    say "$name is not registered for this account. Registering it from the copy Windows keeps."
    $manifests = @($copy)
  }
  foreach ($manifest in $manifests) {
    $done = $false; $why = ''
    foreach ($attempt in 1, 2) {
      try { Appx\Add-AppxPackage -DisableDevelopmentMode -ForceApplicationShutdown -Register $manifest; $done = $true; break }
      catch {
        $why = reason $_
        if ($attempt -eq 1) {
          say "$name is in use. Closing shell hosts and trying once more."
          Microsoft.PowerShell.Management\Get-Process -Name $hosts -ErrorAction SilentlyContinue | Microsoft.PowerShell.Management\Stop-Process -Force -ErrorAction SilentlyContinue
          Microsoft.PowerShell.Utility\Start-Sleep -Seconds 3
        }
      }
    }
    if ($done) { say "Registered $name."; if ($wasBad) { $repairedBad++ } }
    else { if ($item.Core) { $failed += $name }; say "Could not register $name. $why" }
  }
}
if ($repairedBad -gt 0) { fixed 'Missing or damaged Start menu and taskbar apps were registered again.' }
if ($failed.Count -gt 0) {
  $list = ($failed | Microsoft.PowerShell.Utility\Select-Object -Unique) -join ', '
  say "Could not register core shell packages: $list."
  next 'Restart Windows and run Fix Start menu and taskbar again.'
  throw "Could not register: $list. Restart Windows and run this fix again."
}
exit 0
