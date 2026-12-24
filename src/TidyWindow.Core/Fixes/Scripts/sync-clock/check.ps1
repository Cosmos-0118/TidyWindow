# Compares this PC's clock with a time server, and reads the Windows Time service, the time zone and whether the PC belongs to a
# work domain. Nothing is changed.
#use say, services, time
$s = service 'w32time'
$off = $s -and $s.StartType -eq 'Disabled'
if ($off) { problem 'The Windows Time service is turned off, so Windows never corrects the clock.' 'enable' }
$domain = [bool](CimCmdlets\Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction SilentlyContinue).PartOfDomain
say ('Time zone: ' + (Microsoft.PowerShell.Management\Get-TimeZone).DisplayName + '. If that is not where you are, change it in Settings > Time & language.')
$offset = $null; $web = $false
foreach ($server in 'time.windows.com', 'pool.ntp.org') { $offset = ntpOffset $server; if ($null -ne $offset) { break } }
if ($null -eq $offset) { $offset = webOffset; $web = $true }
if ($null -eq $offset) { say 'Neither a time server nor a website answered, so the clock could not be compared.'; if ($script:wrong) { exit 1 }; exit 2 }
$size = [Math]::Abs($offset)
$way = 'fast'; if ($offset -gt 0) { $way = 'slow' }
if ($web) { say 'Time servers did not answer, so a website''s clock was used. A firewall or provider may block time sync (UDP port 123).' }
if ($size -le 60) { good ('The clock is right: within ' + (spanText $size) + ' of ' + $(if ($web) { 'a web server.' } else { 'a time server.' })) }
else {
  problem ('The clock is ' + (spanText $size) + ' ' + $way + '. That causes website certificate errors and failed sign-ins.')
  $quarters = [Math]::Round($size / 900)
  if ($quarters -ge 2 -and $size -lt 90000 -and [Math]::Abs($size - $quarters * 900) -lt 90) { maybe 'The clock is off by whole quarter hours. That is usually a wrong time zone with the time set by hand, or a second system such as Linux keeping the hardware clock in UTC.'; next 'Check the time zone first. With Linux on the same PC, make both systems treat the hardware clock the same way.' }
  if ($size -gt 86400) { next 'The date is more than a day off. If it goes wrong again after the PC was unplugged, replace the battery on the motherboard.' }
  if ($domain) { next 'This PC takes its time from a work domain. If it stays wrong, tell your administrator.' }
  if ($web) { next 'If the clock stays wrong, allow UDP port 123 in the firewall or router, or set the time by hand in Settings.' }
}
# The stronger repairs wait for this exit code, so only a wrong clock gives 1, not a service that is turned off.
if ($size -gt 60) { exit 1 }
exit 0
