# Downloads Defender's newest virus definitions. Skipped when another antivirus has turned Defender off.
#use say
$s = $null
try { $s = Defender\Get-MpComputerStatus } catch { }
if (-not $s -or -not $s.AMServiceEnabled -or -not $s.AntivirusEnabled) { say 'Microsoft Defender is not on, so this was skipped.'; exit 0 }
Defender\Update-MpSignature
say 'Definitions are up to date.'
