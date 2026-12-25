#use devices
# Real cameras that are plugged in. Scanners share the Image class, so there only those with the USB video driver count. Wrap the call in @( ).
function cameras {
  PnpDevice\Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object {
    ($_.Class -eq 'Camera' -or $_.Class -eq 'Image') -and -not (virtualDevice $_) -and ($_.Class -eq 'Camera' -or (PnpDevice\Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_Service' -ErrorAction SilentlyContinue).Data -eq 'usbvideo')
  }
}
