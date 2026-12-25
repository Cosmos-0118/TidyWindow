# Reads whether the power plan in use lets Windows put USB ports to sleep (USB selective suspend).
#use say
$power = 'HKLM:\SYSTEM\CurrentControlSet\Control\Power'
$group = '2a737441-1930-4402-8d77-b2bebba308a3'
$setting = '48e6b7a6-50f5-4782-a5d4-53bb8f07e226'
$plan = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath "$power\User\PowerSchemes" -Name ActivePowerScheme -ErrorAction SilentlyContinue).ActivePowerScheme
# A plan only stores what was changed; everything else is the plan's default.
function planValue([string]$name) {
  $value = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath "$power\User\PowerSchemes\$plan\$group\$setting" -Name $name -ErrorAction SilentlyContinue).$name
  if ($null -eq $value) { $value = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath "$power\PowerSettings\$group\$setting\DefaultPowerSchemeValues\$plan" -Name $name -ErrorAction SilentlyContinue).$name }
  $value
}
$pluggedIn = planValue 'ACSettingIndex'
$onBattery = planValue 'DCSettingIndex'
$battery = @(CimCmdlets\Get-CimInstance -ClassName Win32_Battery -ErrorAction SilentlyContinue).Count -gt 0
if ($pluggedIn -eq 0 -and (-not $battery -or $onBattery -eq 0)) { good 'USB power saving is off.'; finish }
maybe 'USB power saving is on. That is how Windows ships, and it is a usual reason a USB device drops out or does not wake.' 'suspend'
exit 1
