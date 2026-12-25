# Checks whether Receive-Side Scaling (RSS) is enabled (1) so it is only changed when wrong. Nothing is changed.
#use say
$off = NetTCPIP\Get-NetOffloadGlobalSetting -ErrorAction SilentlyContinue
if ($off -and [int]$off.ReceiveSideScaling -ne 1) { problem 'Receive-Side Scaling (RSS, which spreads network work across processor cores) is turned off.' }
else { say 'Receive-Side Scaling (RSS) is already enabled.' }
finish
