# 给荣耀手机的 ADB 接口补上 adb 需要的 WinUSB 设备接口 GUID。
# 背景：Windows 给该接口绑的是通用的 winusb.inf，没有写入 DeviceInterfaceGUIDs，
# 于是 adb 枚举不到设备。这个脚本只补注册表项，不动驱动，不需要签名。
$ErrorActionPreference = "Stop"

$inst = "USB\VID_339B&PID_107D&MI_02\6&38A5C5E&0&0002"
$key = "HKLM:\SYSTEM\CurrentControlSet\Enum\$inst\Device Parameters"
$guid = "{F72FE0D4-CBCB-407d-8814-9ED673D0DD6B}"

if (-not (Test-Path $key)) {
    New-Item -Path $key -Force | Out-Null
    Write-Host "created $key"
}

New-ItemProperty -Path $key -Name "DeviceInterfaceGUID" -Value $guid -PropertyType String -Force | Out-Null
New-ItemProperty -Path $key -Name "DeviceInterfaceGUIDs" -Value @($guid) -PropertyType MultiString -Force | Out-Null

Get-ItemProperty -Path $key | Select-Object DeviceInterfaceGUID, DeviceInterfaceGUIDs | Format-List
Write-Host "done"
