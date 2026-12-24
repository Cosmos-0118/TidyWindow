#use say
# How far this PC's clock is from a time server, in seconds. A positive number means the PC is behind. Only asks; sets nothing.
function ntpOffset([string]$server) {
  $udp = [Net.Sockets.UdpClient]::new()
  try {
    $udp.Client.ReceiveTimeout = 2000
    $udp.Connect($server, 123)
    $request = [byte[]]::new(48); $request[0] = 0x1B
    $sent = [DateTime]::UtcNow; $watch = [Diagnostics.Stopwatch]::StartNew()
    $null = $udp.Send($request, 48)
    $from = [Net.IPEndPoint]::new([Net.IPAddress]::Any, 0)
    $answer = $udp.Receive([ref]$from)
    $half = $watch.Elapsed.TotalSeconds / 2
    # Stratum 0 is the server saying it will not answer.
    if ($answer.Length -ge 48 -and $answer[1] -ne 0) {
      $whole = [double]$answer[40] * 16777216 + [double]$answer[41] * 65536 + [double]$answer[42] * 256 + [double]$answer[43]
      $part = ([double]$answer[44] * 16777216 + [double]$answer[45] * 65536 + [double]$answer[46] * 256 + [double]$answer[47]) / 4294967296
      $real = [DateTime]::new(1900, 1, 1, 0, 0, 0, [DateTimeKind]::Utc).AddSeconds($whole + $part)
      ($real - $sent.AddSeconds($half)).TotalSeconds
    }
  } catch { } finally { $udp.Close() }
}
# The same from the date a website sends, for networks that block time servers. Good to a second or two.
function webOffset {
  try {
    $request = [Net.WebRequest]::Create('http://www.msftconnecttest.com/connecttest.txt')
    $request.Timeout = 3000; $request.AllowAutoRedirect = $false
    $reply = $request.GetResponse()
    $date = $reply.Headers['Date']; $reply.Close()
    if ($date) { ([DateTime]::Parse($date, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal) - [DateTime]::UtcNow).TotalSeconds }
  } catch { }
}
function spanText([double]$seconds) {
  $t = [TimeSpan]::FromSeconds([Math]::Abs($seconds))
  if ($t.TotalDays -ge 1) { [string][Math]::Floor($t.TotalDays) + ' day(s)' } elseif ($t.TotalHours -ge 1) { [string][Math]::Floor($t.TotalHours) + ' h ' + $t.Minutes + ' min' } elseif ($t.TotalMinutes -ge 1) { [string]$t.Minutes + ' min ' + $t.Seconds + ' s' } else { [string][Math]::Round($t.TotalSeconds, 1) + ' s' }
}
