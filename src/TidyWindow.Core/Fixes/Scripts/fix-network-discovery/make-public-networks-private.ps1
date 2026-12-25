# Changes connected Public networks to Private so Windows allows network discovery on a trusted home or office network.
#use say
$changed = 0
foreach ($network in @(NetConnection\Get-NetConnectionProfile -ErrorAction SilentlyContinue)) {
  if ($network.NetworkCategory -eq 'Public') {
    NetConnection\Set-NetConnectionProfile -InterfaceIndex $network.InterfaceIndex -NetworkCategory Private
    fixed ($network.Name + ' is now set to a Private network.')
    $changed++
  }
}
if ($changed -eq 0) { say 'No connected network was set to Public, so nothing was changed.' }
exit 0
