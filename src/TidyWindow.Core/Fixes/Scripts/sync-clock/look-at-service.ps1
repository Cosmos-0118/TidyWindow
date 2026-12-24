# Tells a broken Windows Time service apart from a blocked network: its settings are only rebuilt when a time server answers this
# PC and the clock is still wrong.
#use say, time
if ((CimCmdlets\Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction SilentlyContinue).PartOfDomain) { say 'This PC takes its time from a domain, so the Windows Time settings are left as they are.'; exit 0 }
$service = Microsoft.PowerShell.Management\Get-Service -Name w32time -ErrorAction SilentlyContinue
if ($service.StartType -eq 'Disabled') { say 'The Windows Time service is turned off, which this leaves as it is.'; exit 0 }
$offset = $null
foreach ($server in 'time.windows.com', 'pool.ntp.org') { $offset = ntpOffset $server; if ($null -ne $offset) { break } }
if ($null -eq $offset) { say 'No time server answers, so the cause is the network and not the Windows Time settings.'; exit 0 }
if ([Math]::Abs($offset) -le 60) { say 'The clock is right now.'; exit 0 }
say 'A time server answers, yet Windows did not correct the clock, so the settings of the time service are rebuilt.'
exit 1
