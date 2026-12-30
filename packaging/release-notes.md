## 下载

| 系统 | 文件 |
|---|---|
| macOS 14 起，Apple 芯片 | `RemoteOne-VERSION-macos-arm64.dmg` |
| macOS 14 起，Intel | `RemoteOne-VERSION-macos-x64.dmg` |
| Windows 10 1809 起 | `RemoteOne-VERSION-windows-x64.exe` |
| Windows，ARM 处理器 | `RemoteOne-VERSION-windows-arm64.exe` |
| Debian 12、Ubuntu 22.04 起 | `RemoteOne-VERSION-linux-x64.deb` |
| Debian、Ubuntu，ARM 处理器 | `RemoteOne-VERSION-linux-arm64.deb` |

Linux 上用 `sudo apt install ./文件名.deb` 安装。

安装包没有用苹果或微软的开发者证书签名，第一次打开会被系统拦下：

- macOS：先打开一次，再到“系统设置 → 隐私与安全性”点“仍要打开”。
- Windows：在 SmartScreen 提示里点“更多信息 → 仍要运行”。

`SHA256SUMS.txt` 是各安装包的校验值。详细说明见 [README](https://github.com/Linlccc/RemoteOne/blob/vVERSION/README.md)。
