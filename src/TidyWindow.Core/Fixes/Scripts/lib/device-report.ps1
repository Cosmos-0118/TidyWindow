#use devices
# Says everything that is known about one device that reports an error: what it is, what the code means, its driver and where it is.
function reportDevice($device, [string]$option = '') {
  $code = [int]$device.ConfigManagerErrorCode
  $kind = if ($device.Class) { $device.Class } else { 'unknown kind' }
  $text = (deviceName $device) + ' (' + $kind + ') reports error code ' + $code + '.'
  if (virtualDevice $device) { maybe ($text + ' It is a software device.') } else { problem $text $option }
  if ($device.ProblemDescription) { say ('  Windows says: ' + $device.ProblemDescription) }
  say ('  Next step: ' + (deviceHint $code))
  say ('  Driver: ' + (deviceDriver $device.InstanceId))
  say ('  Id: ' + $device.InstanceId)
}
