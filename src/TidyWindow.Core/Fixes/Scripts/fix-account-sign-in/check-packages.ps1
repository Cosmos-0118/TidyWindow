# Checks specifically whether the Windows sign-in broker apps are missing or damaged for this account. Nothing is changed.
#use apps
$bad = 0
foreach ($item in @(
  @{ Name = 'Microsoft.AAD.BrokerPlugin'; Title = 'Work and school account sign-in support' },
  @{ Name = 'Microsoft.Windows.CloudExperienceHost'; Title = 'Microsoft account sign-in window' }
)) {
  $pkg = app $item.Name
  if (-not $pkg) {
    say "$($item.Name) is not registered for this account."
    problem "$($item.Title) is not registered for your account."
    $bad++
  } else {
    $why = appProblem $pkg
    if ($why) {
      say "$($item.Name) $($pkg.Version): $why."
      problem "$($item.Title) is damaged."
      $bad++
    }
  }
}
if ($bad -eq 0) { good 'Windows sign-in apps are registered and healthy.' }
finish
