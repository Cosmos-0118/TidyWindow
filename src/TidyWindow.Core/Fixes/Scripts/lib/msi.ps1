#use say, events
# What is wrong with how the Windows Installer service is set up, as sentences; nothing when it looks sound.
function installerFaults {
  if (-not (Microsoft.PowerShell.Management\Get-Service -Name msiserver -ErrorAction SilentlyContinue)) { return 'The Windows Installer service is not registered on this PC (error 1601 or 1719).' }
  $service = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\msiserver' -ErrorAction SilentlyContinue
  if ("$($service.ImagePath)" -notmatch 'msiexec\.exe"?\s+/V') { 'The Windows Installer service does not point at its program, so it cannot start.' }
  if (-not (Microsoft.PowerShell.Management\Test-Path -LiteralPath 'HKLM:\SOFTWARE\Classes\CLSID\{000C101C-0000-0000-C000-000000000046}')) { 'Windows Installer is not registered with Windows (error 1719).' }
}
# Times Windows could not start the service in the last two weeks. Wrap the call in @( ).
function installerStartFailures {
  $s = Microsoft.PowerShell.Management\Get-Service -Name msiserver -ErrorAction SilentlyContinue
  if (-not $s) { return }
  recent 'System' 'Service Control Manager' @(7000, 7009) 14 200 | Microsoft.PowerShell.Core\Where-Object { $_.Properties[0].Value -eq $s.DisplayName -or $_.Properties[1].Value -eq $s.DisplayName }
}
