$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Definition
$csc  = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$src  = Join-Path $root 'src\DeviceBattery.cs'

if (-not (Test-Path $csc)) { throw "找不到 C# 编译器: $csc" }
if (-not (Test-Path $src)) { throw "找不到源码: $src" }

# 优先输出正式的 DeviceBattery.exe；若正在运行（文件被占用）则退回 .new.exe
$primary = Join-Path $root 'DeviceBattery.exe'
$out = $primary
$locked = $false
try {
    $fs = [System.IO.File]::Open($primary, 'Open', 'ReadWrite', 'None')
    $fs.Close()
} catch {
    if (Test-Path $primary) { $locked = $true }
}
if ($locked) {
    $out = Join-Path $root 'DeviceBattery.new.exe'
    Write-Output '注意：DeviceBattery.exe 正在运行，先输出为 DeviceBattery.new.exe（退出托盘程序后再编译可覆盖）'
}
if (Test-Path $out) { Remove-Item $out -Force }

$cargs = @(
    '/nologo',
    '/target:winexe',
    '/optimize+',
    '/platform:anycpu',
    "/out:$out",
    '/r:System.dll',
    '/r:System.Core.dll',
    '/r:System.Windows.Forms.dll',
    '/r:System.Drawing.dll'
)

$ico = Join-Path $root 'app.ico'
if (Test-Path $ico) { $cargs += "/win32icon:$ico" }
$cargs += $src

$log = & $csc $cargs 2>&1
if ($log) { $log | ForEach-Object { Write-Output $_ } }

if (Test-Path $out) {
    $fi = Get-Item $out
    Write-Output ("OK  ->  " + $fi.FullName)
    Write-Output ("SIZE= " + [math]::Round($fi.Length / 1KB, 1) + " KB")
    if ($locked) {
        Write-Output ''
        Write-Output '!! 注意：正在运行的仍然是旧版本。'
        Write-Output '!! 请右键托盘图标 -> 退出，然后重新运行 build.bat 才会覆盖 DeviceBattery.exe'
    }
    exit 0
} else {
    Write-Output 'BUILD FAILED'
    exit 1
}
