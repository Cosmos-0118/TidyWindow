# Checks whether Microsoft Store or Store Purchase App is missing or damaged for this account. Nothing is changed.
#use apps
$bad = 0
foreach ($item in @(@{ Name = 'Microsoft.WindowsStore'; Title = 'The Microsoft Store app' }, @{ Name = 'Microsoft.StorePurchaseApp'; Title = 'The Store Purchase app' })) {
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
if ($bad -eq 0) { good 'The Microsoft Store apps are registered and healthy.' }
finish
