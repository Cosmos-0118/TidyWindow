# Reads the health of Microsoft Defender: which antivirus is in charge, real time protection, how old the virus definitions are,
# tamper protection, a restart it waits for and threats still on record. Nothing is changed.
#use say
$others = @(CimCmdlets\Get-CimInstance -Namespace 'root\SecurityCenter2' -ClassName AntiVirusProduct -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.displayName -notmatch 'Windows Defender|Microsoft Defender' } | Microsoft.PowerShell.Core\ForEach-Object { $_.displayName } | Microsoft.PowerShell.Utility\Select-Object -Unique)
$s = $null
try { $s = Defender\Get-MpComputerStatus } catch { }
if (-not $s -or -not $s.AMServiceEnabled -or -not $s.AntivirusEnabled -or "$($s.AMRunningMode)" -eq 'Not running') {
  if ($others.Count -gt 0) { good (($others -join ', ') + ' protects this PC, so Microsoft Defender is off. Scan with that one instead.'); exit 0 }
  if (-not $s) { say 'Microsoft Defender did not answer, so its state could not be read.'; next 'Open Windows Security to see whether this PC is protected.'; exit 2 }
  problem 'No antivirus is protecting this PC: Microsoft Defender is off and no other one is registered.'
  $policy = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows Defender' -ErrorAction SilentlyContinue
  if ($policy.DisableAntiSpyware -eq 1) { next 'A policy turns Defender off (DisableAntiSpyware). Undo the tool or setting that added it.' }
  next 'Open Windows Security > Virus & threat protection and turn protection on. If it will not turn on, run Fix a blank Windows Security window.'
  exit 1
}
if ("$($s.AMRunningMode)" -ne 'Normal') { say ('Defender runs in ' + $s.AMRunningMode + ' mode; another antivirus is the main one. A scan started here still runs.') }
elseif (-not $s.RealTimeProtectionEnabled) { problem 'Real-time protection is off, so files are not checked as they arrive.'; next 'Turn it on in Windows Security > Virus & threat protection > Manage settings.' }
else { good 'Microsoft Defender is on and protecting in real time.' }
$age = [int]$s.AntivirusSignatureAge
if ($age -gt 7 -and $age -lt 65535) { problem ('The virus definitions are ' + $age + ' days old.'); next 'If they do not update, run Find out why updates fail.' }
else { say ('Virus definitions ' + $s.AntivirusSignatureVersion + ', ' + $age + ' day(s) old.') }
if (-not $s.IsTamperProtected) { maybe 'Tamper protection is off, so other programs can change Defender''s settings.'; next 'Turn it on in Windows Security > Virus & threat protection > Manage settings.' }
if ($s.RebootRequired) { problem 'Defender needs a restart to finish removing something.'; next 'Restart Windows.' }
if ($s.FullScanRequired) { maybe 'Defender asks for a full scan.' 'full' }
$threats = @(Defender\Get-MpThreat -ErrorAction SilentlyContinue)
$active = @($threats | Microsoft.PowerShell.Core\Where-Object { $_.IsActive })
foreach ($threat in @($active | Microsoft.PowerShell.Utility\Select-Object -First 5)) { problem ('A threat is still active: ' + $threat.ThreatName + '.') }
if ($active.Count -gt 0) {
  next 'Open Windows Security > Virus & threat protection > Protection history and choose Remove or Quarantine for each.'
  next 'If it comes back, run Microsoft Defender Offline scan under Virus & threat protection > Scan options; the PC restarts and scans before Windows loads.'
} elseif ($threats.Count -gt 0) {
  say ($threats.Count.ToString() + ' threat(s) on record, none still active:')
  foreach ($threat in @($threats | Microsoft.PowerShell.Utility\Select-Object -First 8)) { say ('  ' + $threat.ThreatName) }
  foreach ($found in @(Defender\Get-MpThreatDetection -ErrorAction SilentlyContinue | Microsoft.PowerShell.Utility\Sort-Object InitialDetectionTime -Descending | Microsoft.PowerShell.Utility\Select-Object -First 5)) { say ('  ' + $found.InitialDetectionTime + ': ' + ($found.Resources -join '; ')) }
} else { good 'No threats were found.' }
finish
