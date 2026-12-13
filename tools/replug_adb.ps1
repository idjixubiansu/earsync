# 让 Windows 重新枚举手机 USB 设备，使刚写入的 DeviceInterfaceGUIDs 生效。
$ErrorActionPreference = "Continue"
$parent = "USB\VID_339B&PID_107D\AVXB6R6107003324"
Write-Host "disabling $parent"
pnputil /disable-device "$parent"
Start-Sleep -Seconds 3
Write-Host "enabling $parent"
pnputil /enable-device "$parent"
Start-Sleep -Seconds 2
pnputil /enum-devices /instanceid "$parent" | Select-Object -First 6
