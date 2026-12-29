# 静默安装后启动，看到窗口才算通过，最后卸载。只在 CI 上运行。
param([string]$Installer)
$ErrorActionPreference = 'Stop'
Set-Location "$PSScriptRoot/../.."
function Run($file, $arguments) {
    $process = Start-Process $file $arguments -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "$file 返回 $($process.ExitCode)" }
}
Run $Installer '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
$folder = "$env:LOCALAPPDATA\Programs\RemoteOne"
if (-not (Test-Path "$folder\RemoteOne.exe")) { throw '没有装到预期的位置' }
if (-not (Test-Path "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\RemoteOne.lnk")) { throw '开始菜单里没有' }
[Runtime.InteropServices.NativeLibrary]::Load("$folder\DevolutionsIronRdp.dll") | Out-Null

$app = Start-Process "$folder\RemoteOne.exe" -PassThru
foreach ($i in 1..30) {
    Start-Sleep 1
    $app.Refresh()
    if ($app.HasExited) { throw "程序退出了：$($app.ExitCode)" }
    if ($app.MainWindowTitle -eq 'RemoteOne') { break }
}
Start-Sleep 2
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$screen = [Windows.Forms.Screen]::PrimaryScreen.Bounds
$image = [Drawing.Bitmap]::new($screen.Width, $screen.Height)
[Drawing.Graphics]::FromImage($image).CopyFromScreen($screen.Location, [Drawing.Point]::Empty, $screen.Size)
$image.Save("$PWD\artifacts\windows.png")
$app.Refresh()
if ($app.MainWindowTitle -ne 'RemoteOne') { throw '没有出现窗口' }
$app.Kill()
$app.WaitForExit()

# 卸载程序会把自己复制出去再运行，等文件真正消失
Run "$folder\unins000.exe" '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
foreach ($i in 1..20) { if (-not (Test-Path "$folder\RemoteOne.exe")) { break }; Start-Sleep 1 }
if (Test-Path "$folder\RemoteOne.exe") { throw '没有卸载干净' }
'窗口正常出现，卸载干净'
