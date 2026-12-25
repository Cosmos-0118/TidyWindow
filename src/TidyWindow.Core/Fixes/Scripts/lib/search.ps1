#use say, events
# Entries of Windows Search that mean its database is damaged, unless it has built a new index since.
function indexDamage([int]$days = 7) {
  $bad = @(recent 'Application' 'Microsoft-Windows-Search' @(4138, 7010, 7040, 7042) $days 20)
  if ($bad.Count -eq 0) { return }
  $newest = $bad[0]
  $built = @(recent 'Application' 'Microsoft-Windows-Search' @(1005) $days 1)
  if ($built.Count -gt 0 -and $built[0].TimeCreated -gt $newest.TimeCreated) { return }
  $newest
}
# Whether the index answers a search, asked the way programs ask it: 'yes', 'empty', or the reason it did not.
function askIndex {
  try {
    $connection = Microsoft.PowerShell.Utility\New-Object -ComObject ADODB.Connection
    $connection.Open('Provider=Search.CollatorDSO;Extended Properties=''Application=Windows'';')
    $rows = $connection.Execute('SELECT TOP 1 System.ItemName FROM SystemIndex')
    $empty = [bool]$rows.EOF
    $connection.Close()
    if ($empty) { 'empty' } else { 'yes' }
  } catch { reason $_ }
}
