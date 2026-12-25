#use say
# Camera or microphone access as Settings > Privacy & security keeps it: 'Allow' or 'Deny'. $hive is HKLM: for this whole PC, or the one of the signed-in account.
function consent([string]$hive, [string]$capability, [string]$below = '') {
  (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath ($hive + '\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\' + $capability + $below) -Name Value -ErrorAction SilentlyContinue).Value
}
# True when a company or a tool forced access off for every app (LetAppsAccessCamera, LetAppsAccessMicrophone = 2).
function forcedOff([string]$name) {
  (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppPrivacy' -Name $name -ErrorAction SilentlyContinue).$name -eq 2
}
