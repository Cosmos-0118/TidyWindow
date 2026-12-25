# Checks whether Receive Window Auto-Tuning is set to Normal (3) so it is only changed when wrong. Nothing is changed.
#use say
$tcp = NetTCPIP\Get-NetTCPSetting -SettingName Internet -ErrorAction SilentlyContinue
if (-not $tcp) { $tcp = NetTCPIP\Get-NetTCPSetting -SettingName InternetCustom -ErrorAction SilentlyContinue }
if ($tcp -and [int]$tcp.AutoTuningLevelLocal -ne 3) { problem ('Receive Window Auto-Tuning is ' + $tcp.AutoTuningLevelLocal + ' instead of Normal.') }
else { say 'Receive Window Auto-Tuning is already Normal.' }
finish
