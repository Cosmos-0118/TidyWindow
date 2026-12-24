# Reads what System File Checker and DISM last recorded, Windows' own damage flag, programs that could not load a damaged Windows
# file, free space and a pending restart. After the repair it reads what the repair itself recorded. Nothing is changed.
#use say, events, restart, cbs
$log = cbsText
$scan = lastScan $log
$repair = lastRepair $log
# "since" is the start of the fix while verifying, so only what this run wrote counts then.
$from = since 30
if ((verifying) -and (-not $scan -or $scan.Time -lt $from)) { say 'CBS.log holds no System File Checker result from this run, so the repair cannot be confirmed.'; next 'Restart Windows and run this fix again.'; exit 2 }
if ($repair -and $repair.Time -ge $from) {
  if ($repair.Code -ne '0x0') {
    problem ('DISM could not repair the component store on ' + $repair.Time.ToString('d') + ' (' + $repair.Code + '): ' + (dismMeaning $repair.Code) + '.')
    if (verifying) { if ($repair.Code -eq '0x80070070') { next 'Free space on the system drive, then run this fix again.' } else { next 'Check the internet connection and turn off any VPN, then run this fix again.'; nextFromIso } }
  } elseif ($repair.Detected -gt $repair.Repaired) { problem 'DISM found damage in the component store that it could not repair.'; if (verifying) { nextFromIso } }
  elseif ($repair.Repaired -gt 0 -and (verifying)) { fixed ('DISM repaired ' + $repair.Repaired + ' item(s) in the component store.') }
}
if ($scan -and $scan.Time -ge $from) {
  if ($scan.Cannot.Count -gt 0) {
    problem ('System File Checker could not repair ' + $scan.Cannot.Count + ' file(s) on ' + $scan.Time.ToString('d') + ': ' + (@($scan.Cannot.Keys | Microsoft.PowerShell.Utility\Select-Object -First 6) -join ', ') + '.')
    if (verifying) { nextFromIso }
  } elseif ($scan.Repaired -gt 0 -and (verifying)) { fixed 'System File Checker repaired damaged Windows files.'; next 'Restart Windows so the repaired files are used.' }
  else { good ('The last System File Checker scan (' + $scan.Time.ToString('d') + ') left no file unrepaired.') }
}
$servicing = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing' -ErrorAction SilentlyContinue
if ($servicing.Corrupt -gt 0) { maybe 'Windows has marked the store it repairs itself from as damaged.' }

$bad = @(recent 'System' 'Application Popup' @(26) 30 100 | Microsoft.PowerShell.Core\ForEach-Object { $text = ($_.Properties | Microsoft.PowerShell.Core\ForEach-Object { "$($_.Value)" }) -join ' '; if ($text -match '0xc000012f|0xc0000020|0xc000007b' -and $text -match '\\Windows\\(System32|SysWOW64|WinSxS)\\[^ :"]+\.(dll|exe|sys)') { $matches[0] } } | Microsoft.PowerShell.Utility\Select-Object -Unique)
if ($bad.Count -gt 0) { maybe ('A program could not load a Windows file that is damaged or does not fit: ' + (@($bad | Microsoft.PowerShell.Utility\Select-Object -First 3) -join ', ') + '.') }
$disk = @(recent 'System' 'Ntfs' @(55) 30 3) + @(recent 'System' 'Microsoft-Windows-Ntfs' @(55) 30 3)
if ($disk.Count -gt 0) { maybe ('Windows recorded file system damage ' + (period 30) + ', which can damage files again after they are repaired.'); next 'Run Check the drive for errors first.' }

$free = ([IO.DriveInfo]::new($env:SystemDrive)).AvailableFreeSpace
if ($free -lt 5GB) { maybe ('Only ' + [Math]::Round($free / 1GB, 1) + ' GB is free on ' + $env:SystemDrive + ', and the repair needs room to work.'); next 'Free some space first; the Cleanup page shows what is safe to remove.' }
$why = pendingRestart
if ($why) { maybe ('Windows says ' + $why + '. Repairs made before that restart often fail.'); if (-not (verifying)) { next 'Restart Windows, then run this fix.' } }
if ($script:wrong -eq 0) { good 'Windows has no record of damaged files it could not repair.' }
finish
