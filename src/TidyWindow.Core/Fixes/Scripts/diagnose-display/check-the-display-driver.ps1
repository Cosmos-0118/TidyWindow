# Reads why the screen may flicker or go black: display driver resets Windows recorded, the graphics driver, and how the screen is connected.
#use devices, events
$cards = @(CimCmdlets\Get-CimInstance -ClassName Win32_VideoController -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.PNPDeviceID -like 'PCI\*' -or $_.PNPDeviceID -like 'ACPI\*' })
foreach ($card in $cards) {
  $code = [int]$card.ConfigManagerErrorCode
  $mode = if ($card.CurrentRefreshRate) { ", showing $($card.CurrentHorizontalResolution)x$($card.CurrentVerticalResolution) at $($card.CurrentRefreshRate) Hz" } else { '' }
  say "$($card.Name), driver $($card.DriverVersion)$(if ($card.DriverDate) { ' of ' + $card.DriverDate.ToString('yyyy-MM-dd') })$mode"
  $driver = (PnpDevice\Get-PnpDeviceProperty -InstanceId $card.PNPDeviceID -KeyName 'DEVPKEY_Device_Service' -ErrorAction SilentlyContinue).Data
  if ($code -eq 22) { maybe "$($card.Name) is switched off in Device Manager." }
  elseif ($code -ne 0) { problem "$($card.Name) has an error (code $code). $(deviceHint $code)" }
  elseif ($driver -eq 'BasicDisplay') { problem 'Windows is using its basic display driver, not the one of the graphics maker.'; next 'Install the graphics driver from AMD, Intel or NVIDIA, or from the PC maker.' }
  elseif ($card.DriverDate -and $card.DriverDate -lt [DateTime]::Now.AddYears(-2)) { maybe "The driver of $($card.Name) is more than two years old."; next 'Install a newer graphics driver from the maker.' }
  else { good "$($card.Name) reports no error." }
}
$resets = @(recent 'System' 'Display' @(4101) 14 100)
# Windows Error Reporting keeps a record when the graphics card stopped answering (LiveKernelEvent 117 and 141); it can list one report many times.
$reports = @(recent 'Application' 'Windows Error Reporting' @(1001) 14 1000 | Microsoft.PowerShell.Core\Where-Object { $_.Properties.Count -gt 19 -and $_.Properties[2].Value -eq 'LiveKernelEvent' -and $_.Properties[5].Value -in '117', '141' })
$hangs = @($reports | Microsoft.PowerShell.Utility\Group-Object { $_.Properties[19].Value } | Microsoft.PowerShell.Core\ForEach-Object { $_.Group[-1] })
$times = @(@($resets) + $hangs | Microsoft.PowerShell.Core\ForEach-Object { $_.TimeCreated })
if ($times.Count -eq 0) { good "Windows recorded no display driver reset $(period 14)." }
else {
  $days = @($times | Microsoft.PowerShell.Core\Where-Object { $_ -gt [DateTime]::Now.AddDays(-7) } | Microsoft.PowerShell.Core\ForEach-Object { $_.Date } | Microsoft.PowerShell.Utility\Select-Object -Unique).Count
  $last = ($times | Microsoft.PowerShell.Utility\Sort-Object -Descending | Microsoft.PowerShell.Utility\Select-Object -First 1).ToString('yyyy-MM-dd HH:mm')
  $text = "The graphics driver stopped answering and was reset $($times.Count) time(s) $(period 14), last on $last."
  if ($days -ge 2) { problem ($text + ' It happened on several days this week.') } else { maybe $text }
  next 'Install the newest graphics driver from the maker (a clean install). If it goes on: remove any overclock, check the card is seated and powered, and watch its temperature.'
}
$links = @{ 0 = 'VGA'; 4 = 'DVI'; 5 = 'HDMI'; 6 = 'the built-in panel'; 10 = 'DisplayPort'; 11 = 'the built-in panel'; 15 = 'a wireless display' }
foreach ($monitor in @(CimCmdlets\Get-CimInstance -Namespace 'root/wmi' -ClassName WmiMonitorConnectionParams -ErrorAction SilentlyContinue)) {
  if ($null -eq $monitor.VideoOutputTechnology) { continue }
  $tech = [int64]$monitor.VideoOutputTechnology -as [int]
  $link = if ($null -ne $tech) { $links[$tech] }
  if ($link) { say "A screen is connected by $link." }
}
next 'If one screen flickers or stays black: push both ends of its cable in, try another cable or port, and try a lower refresh rate (Settings > System > Display > Advanced display). Win+Ctrl+Shift+B restarts the graphics driver.'
finish
