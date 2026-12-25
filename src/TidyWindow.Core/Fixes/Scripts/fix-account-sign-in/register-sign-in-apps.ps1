# Registers Microsoft.AAD.BrokerPlugin and Microsoft.Windows.CloudExperienceHost again from their system manifests without deleting any saved credentials or tokens.
#use apps
$sysApps = "$env:SystemRoot\SystemApps"
$failed = 0; $repairedBad = 0
foreach ($item in @(
  @{ Name = 'Microsoft.AAD.BrokerPlugin'; Title = 'Work and school sign-in broker'; Folder = "$sysApps\Microsoft.AAD.BrokerPlugin_cw5n1h2txyewy" },
  @{ Name = 'Microsoft.Windows.CloudExperienceHost'; Title = 'Microsoft account sign-in host'; Folder = "$sysApps\Microsoft.Windows.CloudExperienceHost_cw5n1h2txyewy" }
)) {
  $pkg = app $item.Name
  $wasBad = (-not $pkg) -or [bool](appProblem $pkg)
  $manifest = if ($pkg) { Microsoft.PowerShell.Management\Join-Path $pkg.InstallLocation 'AppXManifest.xml' } else { Microsoft.PowerShell.Management\Join-Path $item.Folder 'AppXManifest.xml' }
  if (-not [IO.File]::Exists($manifest)) { say "$($item.Name) manifest was not found on this PC."; continue }
  try {
    Appx\Add-AppxPackage -DisableDevelopmentMode -ForceApplicationShutdown -Register $manifest
    if ($wasBad) { $repairedBad++ }
    say "Registered $($item.Name)."
  } catch {
    $failed++
    say ("Could not register $($item.Name): " + (reason $_))
  }
}
if ($repairedBad -gt 0) { fixed 'Missing or damaged Windows sign-in apps were registered again without touching saved credentials.' }
if ($failed -gt 0) { exit 1 }
exit 0
