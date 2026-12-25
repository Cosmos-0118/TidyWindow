#use say
# Why Windows is waiting for a restart, in a few words; nothing when it is not.
function pendingRestart {
  $base = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\'
  if (Microsoft.PowerShell.Management\Test-Path -LiteralPath ($base + 'Component Based Servicing\RebootPending')) { return 'a Windows update or feature change is waiting for a restart' }
  if (Microsoft.PowerShell.Management\Test-Path -LiteralPath ($base + 'WindowsUpdate\Auto Update\RebootRequired')) { return 'Windows Update is waiting for a restart' }
  $names = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations -ErrorAction SilentlyContinue).PendingFileRenameOperations
  if ($names) { 'an install or update is waiting for a restart to replace files' }
}
