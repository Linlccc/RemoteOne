# 生成 Windows 安装包，需要 Inno Setup 6：packaging/windows/build.ps1 [x64|arm64]
param([ValidateSet('x64', 'arm64')][string]$Arch = 'x64')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location "$PSScriptRoot/../.."
$version = dotnet msbuild src/RemoteOne -getProperty:Version
$publish = Join-Path ([IO.Path]::GetTempPath()) "remoteone-$([guid]::NewGuid())"
try {
    dotnet publish src/RemoteOne -c Release -r "win-$Arch" -o $publish
    & "${env:ProgramFiles(x86)}/Inno Setup 6/ISCC.exe" /Q "/DVersion=$version" "/DArch=$Arch" "/DPublish=$publish" packaging/windows/RemoteOne.iss
}
finally { Remove-Item -Recurse -Force $publish -ErrorAction Ignore }
"artifacts/RemoteOne-$version-windows-$Arch.exe"
