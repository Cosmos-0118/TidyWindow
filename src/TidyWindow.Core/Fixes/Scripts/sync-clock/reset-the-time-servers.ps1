# Sets the time servers back to time.windows.com and pool.ntp.org, only when one of them answers this PC. A PC joined to a work
# domain is left alone.
#use say, time
if ((CimCmdlets\Get-CimInstance -ClassName Win32_ComputerSystem).PartOfDomain) { say 'This PC is joined to a domain, so its time comes from the domain. The time server list was left alone.'; exit 0 }
$answers = $false
foreach ($server in 'time.windows.com', 'pool.ntp.org') { if ($null -ne (ntpOffset $server)) { $answers = $true; break } }
if (-not $answers) { say 'Neither time server answers this PC, so changing the list would not help and it was left alone.'; exit 0 }
& "$env:SystemRoot\System32\w32tm.exe" /config '/manualpeerlist:time.windows.com,0x8 pool.ntp.org,0x8' /syncfromflags:manual /update
if ($LASTEXITCODE -ne 0) { say 'Windows did not accept the new time servers.'; exit 1 }
say 'The time servers are now time.windows.com and pool.ntp.org.'
