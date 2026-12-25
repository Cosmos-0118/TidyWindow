#use say
# A Store or Windows app of this account, the newest when there are several; nothing when the account does not have it.
function app([string]$name) { Appx\Get-AppxPackage -Name $name -ErrorAction SilentlyContinue | Microsoft.PowerShell.Utility\Sort-Object { [version]$_.Version } -Descending | Microsoft.PowerShell.Utility\Select-Object -First 1 }
# Why an app cannot open: its registration is damaged, or files it needs are gone. Nothing when it looks fine.
function appProblem($package) {
  if ("$($package.Status)" -ne 'Ok') { return "Windows marks it as $($package.Status)" }
  if (-not $package.InstallLocation -or -not [IO.Directory]::Exists($package.InstallLocation)) { return 'its folder is gone' }
  if (-not [IO.File]::Exists([IO.Path]::Combine($package.InstallLocation, 'AppxManifest.xml'))) { return 'its manifest is gone' }
}
# How often a program crashed in the last days, from the Application log.
function crashes([string[]]$programs, [int]$days = 7) {
  $filter = @{ LogName = 'Application'; ProviderName = 'Application Error'; Id = 1000; StartTime = (since $days) }
  try { @(Microsoft.PowerShell.Diagnostics\Get-WinEvent -FilterHashtable $filter -MaxEvents 300 -ErrorAction Stop | Microsoft.PowerShell.Core\Where-Object { $programs -contains $_.Properties[0].Value }).Count } catch { 0 }
}
