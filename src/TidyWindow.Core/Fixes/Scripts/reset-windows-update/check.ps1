# Reads why updates are failing: the update services, settings that block or pause updates, free space and recent update errors.
# After the repair it also does a real search for updates through the Windows Update Agent. Nothing is changed or installed.
#use say, services, update
foreach ($name in 'wuauserv', 'bits', 'cryptsvc', 'UsoSvc') {
  $s = service $name
  if ($s -and $s.StartType -eq 'Disabled') { problem ($s.DisplayName + ' is turned off, so updates cannot work.') 'enable' }
}
$installer = service 'TrustedInstaller'
if ($installer -and $installer.StartType -eq 'Disabled') { problem 'Windows Modules Installer, which installs updates, is turned off.'; next 'Open services.msc and set Windows Modules Installer to Manual.' }
updateBlockers
$repairable = $false
foreach ($failed in @(failedUpdates 14 | Microsoft.PowerShell.Utility\Select-Object -First 5)) {
  $why = updateError $failed.Code
  $text = $failed.Name + ' failed with ' + $failed.Code + ' on ' + $failed.Last.ToString('d') + ': ' + $why.Why + '.'
  if ($why.Kind -eq 'database' -and (beforeTheDatabase $failed.Last)) { say ($text + ' The update database has been made again since.') }
  # Only what this fix can put right is called a problem here; the rest is explained with the fix that fits.
  elseif ('database', 'reset', 'unknown' -contains $why.Kind -and -not $failed.Store) { problem $text; $repairable = $true }
  else { maybe $text; next (updateNext $why.Kind $failed.Title) }
}
if (-not (verifying)) {
  if ($script:wrong -eq 0) { good 'The update services are not turned off and no recent update failure calls for a reset.' }
  # The downloads are only cleared for an error that clearing them can help with, so only that gives 1.
  if ($repairable) { exit 1 }
  exit 0
}

# The proof: a real search. Its exit code decides whether the database is reset too, so only an error that reset can help gives 1.
if (@('wuauserv', 'bits', 'cryptsvc' | Microsoft.PowerShell.Core\ForEach-Object { service $_ } | Microsoft.PowerShell.Core\Where-Object { $_.StartType -eq 'Disabled' }).Count -gt 0) { exit 0 }
say 'Asking Windows Update for updates. This can take a few minutes.'
try {
  $session = Microsoft.PowerShell.Utility\New-Object -ComObject Microsoft.Update.Session
  $result = $session.CreateUpdateSearcher().Search('IsInstalled=0 and IsHidden=0')
} catch {
  $inner = $_.Exception; while ($inner.InnerException) { $inner = $inner.InnerException }
  $code = hexCode $inner.HResult
  $why = updateError $code
  problem ('Windows Update cannot search for updates (' + $code + '): ' + $why.Why + '.')
  # A network, clock or policy error is not something the stronger reset would change.
  if ('network', 'clock', 'disabled', 'restart', 'space' -contains $why.Kind) { next (updateNext $why.Kind); exit 0 }
  next 'Restart Windows and check for updates in Settings. If it still fails, run Repair Windows system files.'
  exit 1
}
if ($result.ResultCode -ne 2 -and $result.ResultCode -ne 3) { problem 'The search for updates ended without a proper answer.'; exit 1 }
good ('Windows Update answered a real search: ' + $result.Updates.Count + ' update(s) waiting.')
if ($result.Updates.Count -gt 0) { next 'Open Settings > Windows Update to install them. If one fails again, run Find out why updates fail.' }
if ($repairable) { exit 1 }
exit 0
