# Registers Microsoft Store and Store Purchase App again, including when this account has lost them.
#use register-app
$failed = 0
foreach ($item in @(
  @{ Name = 'Microsoft.WindowsStore'; Title = 'Microsoft Store'; Family = 'Microsoft.WindowsStore_8wekyb3d8bbwe' },
  @{ Name = 'Microsoft.StorePurchaseApp'; Title = 'Store Purchase App'; Family = 'Microsoft.StorePurchaseApp_8wekyb3d8bbwe' }
)) {
  $before = app $item.Name
  $wasBad = (-not $before) -or [bool](appProblem $before)
  if (registerApp $item.Name $item.Title $item.Family) {
    if ($wasBad) { fixed "$($item.Title) was registered again." }
  } else {
    $failed++
  }
}
if ($failed -gt 0) { exit 1 }
exit 0
