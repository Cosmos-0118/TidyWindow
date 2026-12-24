#use say
# Entries of a Windows log from the last days, newest first; none when there are none or the log cannot be read. Wrap the call in @( ).
# Always name the provider: the same number means something else for another one.
function recent([string]$log, [string]$provider, [int[]]$ids, [int]$days = 7, [int]$most = 50) {
  $filter = @{ LogName = $log; ProviderName = $provider; Id = $ids; StartTime = (since $days) }
  try { Microsoft.PowerShell.Diagnostics\Get-WinEvent -FilterHashtable $filter -MaxEvents $most -ErrorAction Stop } catch { }
}
# A value of a log entry by its name.
function eventValue($entry, [string]$name) { foreach ($d in ([xml]$entry.ToXml()).Event.EventData.Data) { if ($d.Name -eq $name) { return $d.'#text' } } }
# Times a service stopped without being asked to (Service Control Manager 7031 and 7034), newest first. Wrap the call in @( ).
function serviceStops([string[]]$services, [int]$days = 7) {
  $titles = @(foreach ($s in $services) { $found = Microsoft.PowerShell.Management\Get-Service -Name $s -ErrorAction SilentlyContinue; if ($found) { $found.DisplayName } })
  if ($titles.Count -eq 0) { return }
  recent 'System' 'Service Control Manager' @(7031, 7034) $days 300 | Microsoft.PowerShell.Core\Where-Object { $titles -contains $_.Properties[0].Value }
}
# Times a program crashed (Application Error 1000), newest first; the name of the part it crashed in is Properties[3]. Wrap the call in @( ).
function programCrashes([string[]]$programs, [int]$days = 7) {
  recent 'Application' 'Application Error' @(1000) $days 300 | Microsoft.PowerShell.Core\Where-Object { $programs -contains $_.Properties[0].Value }
}
