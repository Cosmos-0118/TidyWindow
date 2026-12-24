# Runs a Defender full scan of every file. Skipped when another antivirus has turned Defender off.
#use say
$s = $null
try { $s = Defender\Get-MpComputerStatus } catch { }
if (-not $s -or -not $s.AMServiceEnabled -or -not $s.AntivirusEnabled) { say 'Microsoft Defender is not on, so this was skipped.'; exit 0 }
Defender\Start-MpScan -ScanType FullScan
say 'Full scan finished.'
