#use say
# The devices allowed to wake the PC, as powercfg names them.
function armedDevices { @(& "$env:SystemRoot\System32\powercfg.exe" /devicequery wake_armed | Microsoft.PowerShell.Core\ForEach-Object { "$_".Trim() } | Microsoft.PowerShell.Core\Where-Object { $_ -and $_ -ne 'NONE' }) }
# The armed devices of one class (Mouse, Net). powercfg adds a number such as (002) to names that occur more than once.
function armedOfClass([string]$class) {
  $names = @(PnpDevice\Get-PnpDevice -Class $class -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\ForEach-Object { "$($_.FriendlyName)" })
  @(armedDevices | Microsoft.PowerShell.Core\Where-Object { $names -contains ($_ -replace '\s*\(\d{3}\)$', '') })
}
