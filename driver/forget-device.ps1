# Deletes Windows' records of the (unplugged) iD14, so the next plug-in is treated as a new
# device and gets the best-matching driver from the driver store (id14.inf).
# Only touches devices that are NOT present.
$ErrorActionPreference = 'Continue'
$log = Join-Path $PSScriptRoot 'forget-device.log'
Start-Transcript -Path $log -Force | Out-Null
$all = Get-PnpDevice | Where-Object { $_.InstanceId -like 'USB\VID_2708&PID_0002*' -or $_.InstanceId -like 'HID\VID_2708&PID_0002*' }
if ($all | Where-Object Present) { "iD14 is connected - unplug it first. Nothing removed."; Stop-Transcript | Out-Null; exit 1 }
# children (HID, interfaces) before the composite parents
$order = $all | Sort-Object @{e={ if ($_.InstanceId -like 'HID\*') {0} elseif ($_.InstanceId -match '&MI_') {1} else {2} }}
foreach ($d in $order) { pnputil /remove-device "$($d.InstanceId)" }
"remaining:"; Get-PnpDevice | Where-Object InstanceId -like '*VID_2708&PID_0002*' | Select-Object InstanceId
Stop-Transcript | Out-Null
