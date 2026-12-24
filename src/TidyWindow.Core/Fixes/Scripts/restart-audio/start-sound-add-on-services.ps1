# Starts the sound add-on services (Realtek, Waves, Nahimic, Dolby, DTS, Conexant) that are installed, should be running and are stopped.
#use services
foreach ($name in 'RtkAudioUniversalService', 'RtkAudUService', 'WavesSysSvc', 'WavesAudioService', 'NahimicService', 'DolbyDAXAPI', 'DTSApo4Service', 'CxAudioSvc', 'CxUtilSvc') {
  $service = service $name
  if (-not $service) { continue }
  if ($service.StartType -eq 'Disabled') { say ($service.DisplayName + ' is turned off and was left that way.') }
  elseif ($service.Status -eq 'Running') { say ($service.DisplayName + ' is running.') }
  elseif ($service.StartType -eq 'Automatic') {
    try { Microsoft.PowerShell.Management\Start-Service -Name $name -WarningAction SilentlyContinue; fixed ($service.DisplayName + ' was stopped and is running again.') }
    catch { problem ($service.DisplayName + ' would not start: ' + (reason $_)) }
  }
}
finish
