<img src="packaging/logo.svg" width="128" alt="RemoteOne 的标志">

# RemoteOne

简洁的跨平台远程桌面客户端，支持 RDP、VNC 和 SSH（命令行与文件传输），被控端无需安装额外软件。基于 C# 15、.NET 11 和 [AwAUI](https://github.com/AwAUI/AwAUI)。

## 被控端准备

| 系统 | 打开什么 | 协议 |
|---|---|---|
| Windows 专业版 / 企业版 | 设置 → 系统 → 远程桌面 | RDP |
| macOS | 系统设置 → 通用 → 共享 → 屏幕共享 | VNC（用户名和密码填 Mac 登录账户） |
| Linux | 桌面环境自带的远程桌面，或另装 RDP / VNC 服务 | RDP 或 VNC |
| 只用命令行 | macOS：共享 → 远程登录；Linux：安装并启动 `openssh-server`；Windows：在可选功能里添加“OpenSSH 服务器” | SSH |

Windows 家庭版不能作为 RDP 被控端。

## 安装

| 系统 | 文件 | 怎么装 |
|---|---|---|
| macOS 14 起 | `RemoteOne-版本-macos-arm64.dmg`（Apple 芯片）或 `-x64.dmg`（Intel） | 打开后把 RemoteOne 拖进“应用程序” |
| Windows 10 1809 起 | `RemoteOne-版本-windows-x64.exe` 或 `-arm64.exe` | 双击安装，只装给当前用户，不需要管理员权限 |
| Debian 12、Ubuntu 22.04 起 | `RemoteOne-版本-linux-x64.deb` 或 `-arm64.deb` | `sudo apt install ./文件名.deb` |

安装包用 NativeAOT 编译成机器码，不需要安装 .NET。

安装包没有用苹果或微软的开发者证书签名，从网上下载后第一次打开会被系统拦下：

- macOS：先打开一次，再到“系统设置 → 隐私与安全性”点“仍要打开”。
- Windows：在 SmartScreen 提示里点“更多信息 → 仍要运行”。

## 从源码运行

需要 .NET SDK 11。Linux 上还需要 ALSA（`libasound.so.2`，桌面发行版通常自带），缺少时 RDP 无法使用。

```sh
dotnet run --project src/RemoteOne
dotnet test RemoteOne.slnx
```

## 打包

在对应的系统上运行，结果在 `artifacts/`。版本号在 `Directory.Build.props`。

```sh
packaging/macos/build.sh arm64     # 或 x64
packaging/linux/build.sh x64       # 或 arm64，在 Ubuntu 22.04 上运行，需要 clang 和 zlib1g-dev
packaging/windows/build.ps1 x64    # 或 arm64，需要 Inno Setup 6 和 Visual Studio 的 C++ 桌面开发组件
```

改动影响打包的 PR 会在 CI 上打出全部安装包，并实际安装、启动一次。其他改动可以在 Actions 里手动运行“安装包”。

发布新版本：先把 `Directory.Build.props` 里的版本号改好并合并到 `master`，等 CI 通过，再推送同名标签：

```sh
git fetch origin
git tag v0.2.0 origin/master
git push origin v0.2.0
```

CI 会打包并检查六种安装包，全部通过后自动发布到 GitHub Releases；有一个失败就不发布。发布说明的固定部分在 `packaging/release-notes.md`，更新内容按合并的 PR 自动生成。

只和开发有关的 PR（如 CI、改版本号）打上 `skip-changelog` 标签，就不会写进更新内容。标签要在推送版本标签之前打好。

## 结构

- `src/RemoteOne.Core`：会话、协议和存储，不依赖界面框架。
  - `Vnc/`：自己实现的 RFB 客户端。认证支持无密码、VNC 密码、Apple 账户，以及 VeNCrypt 的证书加密（X509 系列）；编码支持 ZRLE、CopyRect、Raw。
  - `Rdp/`：基于 [IronRDP](https://github.com/Devolutions/IronRDP)，支持 NLA（NTLM，或填写域控制器后用 Kerberos）登录；对方不支持 NLA 时（如 xrdp）用 TLS。
  - `Ssh/`：基于 [SSH.NET](https://github.com/sshnet/SSH.NET)。
- `src/RemoteOne`：AwAUI 界面，终端用 AwAUI.Arc.Terminal。
- `tests/RemoteOne.Tests`：用假服务器测试协议，并在无窗口后端上测试界面。系统里有 `sshd` 时会临时启动一个，用真实连接测试 SSH 的登录、跳板机、ssh-agent、端口转发和文件传输。

## 多个会话

每条连接占一个标签，可以同时连多台电脑。切到别的标签后，原来的会话在后台继续。连接失败或中途断开时标签会保留，可以直接重连，或带着原来的内容回到表单修改。

连上之后因网络中断时会自动重连，间隔逐渐拉长，最多 6 次。登录失败、证书不受信任时不会自动重试。

全屏时工具栏会收起来，点画面顶部的小按钮可以叫出。

界面跟随系统的浅色和深色。

## 连接和凭证

连接过的电脑会自动留在主页上，点一下卡片就连接，已经连着的会切到它的标签。点铅笔可以修改，点星标可以收藏到最前面。列表可以分组和折叠，也可以按名称、地址、用户名或分组搜索；只剩一台时按回车直接连接。用户名和密码可以存成凭证，给多条连接共用；改一次密码，用它的连接都会生效。不使用凭证的连接每次询问密码。

## SSH

- 登录方式是密码或密钥。密钥可以手动选择，`~/.ssh` 里已有的会直接列出来；支持 OpenSSH、PEM 和 PuTTY（`.ppk`）格式。程序只记住密钥文件的位置，不复制它的内容；密钥有口令时才会询问。
- 系统里运行着 ssh-agent 时，密钥一栏可以选 `ssh-agent`，用它保管的密钥登录；写成 `ssh-agent:位置` 可以指定另一个（如密码管理器提供的）。
- 第一次连接时会显示服务器的指纹，确认之前不会登录。在服务器上运行 `ssh-keygen -lf` 加公钥文件（如 `/etc/ssh/ssh_host_ed25519_key.pub`）可以看到用来核对的指纹。
- 复制和粘贴：Mac 上是 Cmd+C、Cmd+V，Windows 和 Linux 上是 Ctrl+Shift+C、Ctrl+Shift+V。远端的程序不能改写本机剪贴板。
- 切到别的标签时继续接收输出，能往回翻 1 万行。断开或重连后，之前的内容不保留。
- 连到 Mac 后输入的中文变成 `<00e4>` 这样的乱码，是因为远程登录时系统没有设置语言。在那台 Mac 的 `~/.zshenv` 里加一行 `export LANG=zh_CN.UTF-8`，再重新连接。

命令行（Mac 上把 Ctrl 换成 ⌘）：

- `Ctrl` 加 `+`、`-`、`0` 放大、缩小和还原文字，也可以用工具栏上的按钮，大小会记住。
- `Ctrl+Shift+F`（Mac 上是 `⌘F`）查找，回车跳到更早的结果，`Shift` 加回车相反。

文件：点工具栏上的文件夹图标，在命令行旁边打开文件面板。

- 可以上传、下载文件和整个文件夹，也可以直接拖进来上传；双击进入文件夹，按着 `Ctrl` 或 `⌘` 点击可以多选。
- 下载遇到同名文件时另取名字，上传会覆盖同名文件时先询问。没传完的文件不会留下。
- 切换到别的标签时传输继续进行，断开或关闭标签时停止。

其他选项：

- 跳板机：先登录列表里的另一条 SSH 连接，再由它去连这台，可以连着用好几级。跳板机用它自己保存的密钥或凭证登录。
- 端口转发：“本机 → 服务器”（`ssh -L`）、“服务器 → 本机”（`ssh -R`）和 SOCKS 代理（`ssh -D`），连接期间有效，监听的端口只接受所在电脑自己的连接。
- 网络中断后大约半分钟能发现，然后自动重连。

## 导入和导出

在主页或凭证页点“导出”，勾选要放进文件的内容：连接、凭证、凭证的密码。

- 可以选择加密文件：设置文件密码后，整个文件都会加密（AES-256-GCM，密钥由 PBKDF2 生成）。忘记文件密码后无法找回。
- 不加密时文件是可读的 JSON，选中的凭证密码也会以明文写在里面。
- 导入后，连接会自动用上同一个文件里的凭证。本机已有的连接和凭证不会被覆盖，只补上缺少的凭证和密码。
- 连接不会因为用户名相同就使用本机的其他凭证，避免别人给的文件把你的密码发到他指定的地址。
- 导入的连接不会自带麦克风和文件权限，需要时自己打开。
- SSH 密钥只导出文件的位置，换一台电脑要把密钥文件也放过去。
- 跳板机要和用到它的连接一起在文件里，导入后才保持关联。“服务器 → 本机”的端口转发会让服务器访问这台电脑的网络，导入时不保留，需要时请自己添加。

也可以导入微软远程桌面的 `.rdp` 文件，或在连接表单的“其他选项”里导出一条 `.rdp`。`.rdp` 文件不含密码。

## 数据存放位置

| 系统 | 目录 |
|---|---|
| macOS | `~/Library/Application Support/RemoteOne` |
| Windows | `%APPDATA%\RemoteOne` |
| Linux | `~/.config/RemoteOne` |

目录里有 `connections.json`（连接）、`credentials.json`（凭证的名称、用户名和密钥文件的位置）、`trusted-certificates.json`（信任过的证书和 SSH 服务器指纹）和 `view.json`（分组的折叠状态和命令行的字号），都不含密码。密码加密后在 `passwords.json`，密钥在 `passwords.key`；缺了任何一个，密码都要重新填写。

## 其他选项

在连接表单的“其他选项”里：

- RDP：固定桌面尺寸、关闭远端壁纸和动画、麦克风、复制粘贴文件、Kerberos 域控制器。
- VNC：必须加密、让远端桌面跟随窗口改变尺寸。后者会影响正在看同一桌面的其他人，默认关闭。
- 只看不操作：不发送鼠标、键盘和剪贴板。
- 在 Mac 上把 Command 键当作 Ctrl。
- 网络唤醒：填写对方的网卡地址后可以发送唤醒消息。对方要在主板和系统里开启这个功能。

## 剪贴板

默认双向同步，可以在每个连接里关掉。

- RDP：同步文本和图片。打开“复制粘贴文件”后，本机复制的文件也能粘贴到远端；这时远端能读取本机剪贴板里的文件，所以默认关闭。Linux 上不支持文件。
- VNC：只同步文本。对方要支持“扩展剪贴板”（如 TigerVNC）才能发送中文，否则只能发送西文字符。切回 RemoteOne 窗口或切换标签时才读取本地剪贴板，并且只发给当前标签。

## 声音

RDP 默认在本机播放远端的声音，可以在每个连接里关掉。麦克风默认不提供给远端，打开后系统会询问权限。

## 安全

- 密码默认只留在内存里，标签关闭后不再保留。选择保存时，密码用 AES-256-GCM 加密后写进数据目录，三个系统都一样，不使用系统的密码库。密钥也在这个目录里，所以能读取整个目录的人或程序可以解出密码；不要把它分享或同步给别人。在 macOS 和 Linux 上，这两个文件只允许当前用户读取。
- SSH 全程加密。服务器的指纹和上次不同时会提醒，不会直接登录。
- RDP 服务器的证书无法验证时会先让你确认指纹，确认前不发送密码；以后证书变化会再次提醒。
- VNC 服务器提供证书加密时会自动使用，证书的确认方式和 RDP 相同；否则画面、按键和剪贴板都不加密，只应在可信局域网或 VPN 里使用。打开“必须加密”后，不能加密就不连接。TigerVNC 默认的匿名 TLS 不能防冒充，也不受 .NET 支持，按不加密处理。

## 还不支持

RDP 网关、重定向到其他主机、Linux 上的文件复制粘贴（IronRDP 没有提供）；VNC 的声音和文件传输；SSH 的代理转发（agent forwarding），以及读取 `~/.ssh/config`。

Kerberos 登录还没有在真实的域环境里验证过。
