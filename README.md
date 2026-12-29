# RemoteOne

简洁的跨平台远程桌面客户端，支持 RDP 和 VNC，被控端无需安装额外软件。基于 C# 15、.NET 11 和 [AwAUI](https://github.com/AwAUI/AwAUI)。

## 被控端准备

| 系统 | 打开什么 | 协议 |
|---|---|---|
| Windows 专业版 / 企业版 | 设置 → 系统 → 远程桌面 | RDP |
| macOS | 系统设置 → 通用 → 共享 → 屏幕共享 | VNC（用户名和密码填 Mac 登录账户） |
| Linux | 桌面环境自带的远程桌面，或另装 RDP / VNC 服务 | RDP 或 VNC |

Windows 家庭版不能作为 RDP 被控端。

## 运行

需要 .NET SDK 11。Linux 上还需要 ALSA（`libasound.so.2`，桌面发行版通常自带），缺少时 RDP 无法使用。

```sh
dotnet run --project src/RemoteOne
dotnet test RemoteOne.slnx
```

## 结构

- `src/RemoteOne.Core`：会话、协议和存储，不依赖界面框架。
  - `Vnc/`：自己实现的 RFB 客户端。认证支持无密码、VNC 密码、Apple 账户；编码支持 ZRLE、CopyRect、Raw。
  - `Rdp/`：基于 [IronRDP](https://github.com/Devolutions/IronRDP)，支持 NLA（NTLM）登录；对方不支持 NLA 时（如 xrdp）用 TLS。
- `src/RemoteOne`：AwAUI 界面。
- `tests/RemoteOne.Tests`：用假服务器测试协议，并在无窗口后端上测试界面。

## 多个会话

每条连接占一个标签，可以同时连多台电脑。切到别的标签后，原来的会话在后台继续。连接失败或中途断开时标签会保留，可以直接重连，或带着原来的内容回到表单修改。

## 连接和凭证

连接过的电脑会自动留在列表里，下次点“连接”即可。列表可以分组和折叠，也可以按名称、地址、用户名或分组搜索；只剩一台时按回车直接连接。用户名和密码可以存成凭证，给多条连接共用；改一次密码，用它的连接都会生效。不使用凭证的连接每次询问密码。

## 剪贴板

默认双向同步，可以在每个连接里关掉。

- RDP：同步文本和图片。本地复制的文件不会提供给远端。
- VNC：只同步文本。对方要支持“扩展剪贴板”（如 TigerVNC）才能发送中文，否则只能发送西文字符。切回 RemoteOne 窗口或切换标签时才读取本地剪贴板，并且只发给当前标签。

## 声音

RDP 默认在本机播放远端的声音，可以在每个连接里关掉。不使用麦克风。

## 安全

- 密码默认只留在内存里，标签关闭后不再保留。选择保存时，密码存进 macOS 钥匙串或 Windows 凭据管理器，不写进 RemoteOne 自己的文件。Linux 上不保存密码，每次连接时填写。
- RDP 服务器的证书无法验证时会先让你确认指纹，确认前不发送密码；以后证书变化会再次提醒。
- VNC 的画面、按键和剪贴板不加密，只应在可信局域网或 VPN 里使用。

## 还不支持

麦克风、VNC 的声音、文件传输、RDP 的 Kerberos 登录与网关、VNC 的 TLS（VeNCrypt）。
