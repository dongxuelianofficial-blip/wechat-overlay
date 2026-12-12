# 微信窗口浮层 · WeChat Overlay

给已安装的微信桌面客户端加三个浮层控件。两个下拉箭头共用麦克风列表，太阳和月亮用于切换微信日夜外观。浮层跟随微信窗口移动，在切到其他应用时收起。项目独立于腾讯微信。打开麦克风列表后，点击微信窗口的空白处可收起列表，保留当前输入设备。

## 下载

| 系统 | 压缩包 | 启动入口 |
| --- | --- | --- |
| Windows 11 x64 | `WeChatOverlay-windows-x64.zip` | 解压后双击 `WeChatOverlay.exe` |
| Linux X11 | `WeChatOverlay-linux.tar.gz` | 解压后双击 WeChatOverlay.desktop 或 `./launch.sh` |
| macOS 12 及以上 | `WeChatOverlay-macos.zip` | 解压后打开 `WeChatOverlay.app` |
| macOS 源码启动版 | `WeChatOverlay-macos-source.zip` | 在已安装 Xcode 命令行工具的 Mac 上双击 `Build-Mac.command` |

GitHub 的 **Releases** 放版本包。提交和 PR 的临时包在 **Actions → 对应构建 → Artifacts**。

## Linux 使用方法

1. 登录 X11 桌面会话，打开 Linux 微信并进入聊天。XWayland 下只有微信窗口本身可被 X11 看到时才可以使用。
2. 准备一次运行依赖。以 Ubuntu 和 Debian 为例。

   ~~~bash
   sudo apt install python3 python3-tk libx11-6 pulseaudio-utils
   ~~~

   可选安装 `python3-gi gir1.2-atspi-2.0` 来访问微信公开的设置控件。PipeWire 桌面可通过兼容 PulseAudio 的 `pactl` 使用麦克风功能。
3. 解压后进入压缩包创建的目录。双击启动器，或在终端执行 `./launch.sh`。文件管理器要求时，将启动器设为允许运行。
4. 按设置界面提示校准两个麦克风箭头和标题栏按钮的位置。校准数据保存在当前用户目录，下次启动自动加载。
5. 点任一个箭头选择输入。程序只尝试把识别为当前微信进程的录音流移到所选设备。微信需要先打开一条录音流，选择才有实际效果。程序运行期间会处理后续录音流。

Linux 的原生主题操作取决于微信是否通过 AT-SPI 公开外观设置。浮层无法确认设置时会提示使用微信内置外观菜单。原生 Wayland 不在当前支持范围。

## macOS 使用方法

1. 优先下载 Releases 里的 `WeChatOverlay-macos.zip`，解压并把 `WeChatOverlay.app` 移到「应用程序」。
2. 打开微信和浮层。首次运行时在 **系统设置 → 隐私与安全性 → 辅助功能**内允许浮层观察并操作微信窗口。之后回到微信。
3. 按工具提示校准位置。点麦克风箭头可以打开输入设备菜单。选择输入时会显示其作用范围。
4. macOS 目前通过 Core Audio 修改 **macOS 默认输入**。其他跟随系统默认输入的应用也可能随之切换。微信如果已显式选定设备，需在微信设置里改回跟随系统。
5. 日月按钮尝试操作微信公开的原生外观设置。微信版本没有公开所需控件时，按提示在微信设置里切换。

源码启动版需要在 Mac 上安装一次 Xcode 命令行工具。可在终端运行 `xcode-select --install`。安装完成后，解压到一个可写目录并双击 **Build-Mac.command**。它会在本机编译并打开应用。

GitHub 构建的应用没有 Developer ID 签名和 Apple 公证。若系统拦截预编译下载包，可以使用源码启动版在本机编译。[Apple 的 macOS 分发说明](https://developer.apple.com/macos/distribution)

## Windows 使用方法

在 Windows 11 x64 上打开腾讯微信 4.x，解压后双击 `WeChatOverlay.exe`，再切回微信。左侧麦克风旁和发送旁的箭头会打开同一份输入设备列表。麦克风偏好写入微信进程的输入路由，录音中切换时需结束当前录音再开始。

发语音前，点任一个箭头并选「试音当前麦克风」。浮层会显示设备和输入电平，约三秒自动停止。试音只处理即时电平，关闭窗口可提前结束。试音结果用于确认输入设备是否有信号，微信发出的声音还会受它自己的录音设置影响。

置顶图钉左边的太阳或月亮切换微信自带的浅色、深色，并同步 Windows 绘制的标题栏和边框。主题切换依赖本机的简体中文 OCR 和微信相应菜单。临时设置窗口会移出屏幕，刚打开时可能闪现。通知区的「退出微信浮层」用于关闭工具。

Windows 自绘定位图形随构建生成。应用运行时只在本机内存里读取定位所需的小块画面及本次操作的设置窗口。

## GitHub 开源与自动化

把源码包完整解压到一个目录，确认保留 `.github/workflows/`。在 GitHub 创建空仓库后，从该目录初始化、提交并推送。

~~~bash
git init -b main
git add .
git commit -m "Initial open source release"
git remote add origin https://github.com/YOUR-ACCOUNT/wechat-overlay.git
git push -u origin main
~~~

首次发布适合先用预览标签。推送带 `v` 前缀的版本标签后，自动化会构建发布包并创建 GitHub Release。

~~~bash
git tag v0.1.0-alpha.1
git push origin v0.1.0-alpha.1
~~~

普通提交和拉取请求会运行构建与基础验收并保留 Artifacts。Release 同时附带 SHA256SUMS.txt，用于核对三个平台压缩包。预览标签用于收集不同微信版本、桌面环境和音频设备的实测反馈。个人签名、公证和发布凭据由仓库维护者管理。

### 本地构建

| 系统 | 命令 |
| --- | --- |
| Windows | `pwsh -File windows/package.ps1 -OutputDir dist` |
| Linux | `bash packaging/package-linux.sh dist` |
| macOS 12 及以上 | `bash macos/package.sh dist` |

Windows 源码构建需要 Windows SDK。Linux 可用 `python3 linux/wechat_overlay.py --self-test` 跑无需微信的基础测试。macOS 原生构建需要 macOS 与 Xcode 工具链。Mac 源码启动版在本机编译，GitHub 的 macOS 构建生成可直接解压的通用应用包。自动化验收可以覆盖构建和包结构，微信登录后的实际录音、外观操作和不同 DPI 仍要在相应系统上实测。


### 当前验收范围

- Windows 原生 x64 便携包编译通过。自绘定位图形已在 Windows 11 的微信 4.2.1.11 浅色和深色窗口画面上核对。
- Linux 已在 Ubuntu 24.04 上运行路由和配置自测，并用隔离 Xvfb 测试窗口验证三个控件、移动、缩放和前台切换。正式 Linux 微信的实际语音录制仍需实机验收。
- macOS 源码和启动器已完成语法及压缩包校验。原生编译、辅助功能和微信录音行为由 macOS 构建与实机验收确认。


## 许可

项目原创源码使用 [MIT License](LICENSE)。微信客户端和商标归各自权利人所有。发布包只包含此项目的程序、构建代码和说明。
