# Checks whether TCP window scaling heuristics are disabled (0) so they are only changed when wrong. Nothing is changed.
#use say
$tcp = NetTCPIP\Get-NetTCPSetting -SettingName Internet -ErrorAction SilentlyContinue
if (-not $tcp) { $tcp = NetTCPIP\Get-NetTCPSetting -SettingName InternetCustom -ErrorAction SilentlyContinue }
if ($tcp -and [int]$tcp.ScalingHeuristics -ne 0) { problem 'The TCP setting called window scaling heuristics is on, but Windows keeps it off by default.' }
else { say 'TCP window scaling heuristics are already disabled.' }
finish
