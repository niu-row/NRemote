# NRemote

面向 Windows 与 macOS 的高画质、低延迟局域网远程桌面。两个平台共用协议，均提供主控与被控角色。产品目标是提供独立于账号和互联网服务的设备发现、远程控制、超级屏、分辨率与 DPI 跟随、多屏以及文件和音频协作能力。

NRemote 不依赖 UU远程的程序、驱动、私有协议或账号。当前为开发中的工程，已经接入实时桌面串流和键鼠控制代码，并已完成 Windows 与 macOS 的双向基础桌面串流验收；Windows 已在独立虚拟屏验证真实鼠标、键盘及按键释放；macOS 被控端实际输入和长期稳定性仍需验收。Windows 与 macOS 均已通过实际系统缩放、媒体重协商与断开恢复的双机验收。已接入两平台的手动文本剪贴板、独立双向文件传输、系统音频串流、显示模式租约与独立恢复进程，Windows 另提供可选虚拟显示提供方；Windows 已完成独立超级屏真实启用、DPI 切换、动态分辨率跟随、跨机串流、实际键鼠和断开恢复验收；反复切换及长期双机稳定性仍需验收，不要将当前构建作为正式远控产品部署。

## Windows 开发环境

- Windows 10（19041 及以上）或 Windows 11，x64。
- .NET 10 SDK；具体 SDK 版本约束见 `global.json`。
- Visual Studio 2022 C++ 桌面开发工具（MSVC、Windows SDK 10.0.26100.0）。
- CMake 3.24 或以上；可使用 Visual Studio 自带的 CMake。
- Git for Windows（含 Bash），Python 3.14+（首次构建提取固定版本 GNU Make）。
- 支持 D3D11 的显卡及对应驱动。硬件编码和解码能力以实际协商结果为准。

首次构建需还原 NuGet 依赖，并通过平台构建脚本按照 scripts/native-dependencies.json 获取固定版本的 libdatachannel、Mbed TLS、Opus 及其子模块。原生源码缓存在 artifacts/dependencies，后续构建复用缓存；运行时不需要这些源码或外部网络服务。Windows 另外从固定提交构建 FFmpeg n8.1.4（b591b1fc0f69af869a2462963b96ef8aeeb456b6），仅启用 HEVC 解码与 D3D11VA 所需库，不需要系统 HEVC 商店扩展；以 scripts/patches/ffmpeg-hevc-rext.patch 为固定提交回移 HEVC Main44410 的 D3D11VA 支持，并校验补丁后的源码树。托管依赖版本由 `Directory.Packages.props` 管理。

## Windows 构建与运行

在项目根目录使用 PowerShell：

```powershell
.\build.ps1 -Configuration Release
```

构建脚本核对原生依赖版本，构建 NRemote.Native.dll 和 datachannel.dll，复制第三方许可证，再构建 .NET 解决方案。应用输出位于：

```text
src/NRemote.App/bin/Release/net10.0-windows10.0.19041.0/NRemote.App.exe
```

直接运行该程序，或在完成构建后从 IDE 启动 NRemote.App。跨设备试用时需复制完整应用输出目录，并确保目标电脑安装兼容的 .NET 10 Desktop Runtime 和 VC++ 运行库。

## macOS 构建与运行

开发目标为 macOS 13 及以上，当前在 Apple Silicon M1 上完成编译及基础验证；Intel Mac 尚未实测。需要 Xcode Command Line Tools、.NET 10 SDK、CMake 3.24 及以上和 Git。构建脚本支持 PATH 或项目 artifacts/tools 中的 SDK 和 CMake。

~~~bash
bash build-macos.sh
~~~

输出为 artifacts/macos/Release/NRemote.app，包含 .NET 运行时和原生媒体库，可使用 Finder 打开。默认生成本地临时签名的开发应用，尚未完成 Developer ID 签名和公证。可通过环境变量 NREMOTE_SIGN_IDENTITY 指定本机已配置并获授权的稳定签名身份，例如 Developer ID Application 证书；临时签名的版本更新可能需要重新确认钥匙串授权。

主控使用 AppKit 窗口、VideoToolbox 硬件解码及 Metal 输出；被控使用 ScreenCaptureKit、VideoToolbox 硬件编码及 Core Graphics 输入。被控需本机用户授予 NRemote 屏幕录制权限，键鼠另需辅助功能权限。不得绕过系统授权。

macOS 主控可按被控端能力选择保持原分辨率、跟随主控显示器或跟随远控窗口（真实像素），并选择虚拟主屏、虚拟扩展屏及 DPI 跟随；macOS 被控在单活动、非镜像、未旋转的显示器上支持保持当前 Retina 比例的分辨率跟随，以及单独授权的原生逻辑桌面缩放（可同时切换采集像素）。只有可精确恢复的公开 Quartz 模式才宣告可变更。独立于显示模式的 DPI 写入、复杂显示拓扑修改及虚拟显示创建尚不支持。Windows 超级屏需要安装并登记独立虚拟显示提供方。独占超级屏将虚拟屏设为主屏并迁移普通应用窗口，保持物理屏连接；窗口迁移须单独授权，断开后恢复原显示布局及已记录窗口位置。虚拟扩展屏则保持原主屏及窗口布局。系统、受保护或不可移动窗口不强制迁移；本机手动调整优先。

运行 bash build-macos.sh --test 可执行共享协议、模拟显示租约恢复与原生合成画面硬件编解码测试；不能替代真实双机桌面、输入与持续性能验收。

## 连接与使用

1. 在同一 IPv4 局域网的两台电脑上运行应用。
2. 被控设备明确启用局域网被控；控制设备选择发现的设备或手动输入其局域网 IP。
3. 首次连接需通过可信渠道核对两台设备显示的完整配对码，再分别确认。配对仅验证设备身份；被控端可选择仅本次或始终允许，长期权限绑定设备证书指纹。已有配对不会自动获得长期授权。
4. 双击设备直接开启远程桌面；也可通过连接设置入口调整显示器、帧率、码率和权限。默认请求观看和键鼠控制，首次成功显示后保存设备连接配置；如需双向文本传输，另勾选“文本剪贴板”（Mac 为“允许文本剪贴板”）；需要远端系统声音时，另勾选“系统声音”。Windows 的手动分辨率、刷新率位于“高级显示设置”，选择自定义或虚拟扩展模式时自动展开。系统缩放是独立设置，勾选“允许连接中调整系统缩放”后由被控端批准；仅在实际可恢复的档位可用时开放。Windows 可另设初始 DPI。
5. 被控端已长期授权的权限无需再次批准；新增权限可选择仅本次或长期授权。获准后主控端打开实时远控窗口。 macOS 全屏使用原生沉浸式呈现，屏幕边缘不唤出系统菜单栏或 Dock；顶部小胶囊可左右拖动并记忆位置，点击展开远控设置和性能信息，再点击、按 Esc 或点击画面收起。展开面板不改变视频区域或远端分辨率。窗口顶部的“系统缩放”菜单用于调整被控端系统布局；Windows 显示 DPI 百分比，保持采集分辨率不变，手动比例保留且分辨率仍可自动跟随；macOS 显示逻辑桌面和对应原生采集像素，手动选择后暂停本次自动分辨率跟随。修改均通过独立显示租约在断开时恢复。画面适配提供自适应、1:1、填充、拉伸、自定义画面倍率及平移，不修改被控系统。键鼠仅在被控端授予控制权限、媒体已建立且本地启用控制时发送。Windows 键盘焦点不在所选被控屏幕时，释放会话已按下的键并忽略新的按键，点击所选屏幕中的窗口取得焦点后可继续输入。获得剪贴板权限后，可从远控工具栏“剪贴板”菜单发送本机文本或接收远端文本，接收操作将替换本机现有剪贴板。发送/接收均只在用户主动操作时读取或写入；仅支持非空纯文本、严格 UTF-8、不超过 128 KiB，不同步图片、文件、富文本或历史。 获得系统声音授权后，使用 Opus 48 kHz 双声道音轨；工具栏“静音”只控制本次会话在本机的音频播放，不修改远端或本机系统音量。Windows 采集默认播放端点（包括其他应用及可能的 NRemote 播放声音），Mac 采集 ScreenCaptureKit 系统声音并排除本进程；不采集麦克风。两端同时互控时避免声音回授。当前不支持指定音频设备、远程麦克风、设备热切换自动恢复或精确音视频时钟同步。
6. 被控端主界面显示正在共享或被控状态。关闭主窗口不停止服务；Windows 从托盘恢复窗口，Mac 从 Dock 或应用菜单恢复窗口。明确退出才结束应用。可配置用户登录后启动，并恢复被控状态。意外中断时，对仍获授权的设备有限次数自动重连；主动断开、系统休眠、停止服务、撤权及恢复失败使旧凭据失效。系统唤醒后刷新局域网发现并恢复已启用的被控监听，不自动恢复休眠前的键鼠控制。停止被控服务会结束当前会话；单独关闭桌面窗口会释放输入、停止视频，并在被控平台支持显示租约时恢复显示配置。

连接配置页顶部的“文件传输”支持发送本机文件或请求远端文件，无需先开启桌面。每次发送由源端明确选取文件，接收端明确选取新的保存路径；不会自动浏览远端目录、访问远端指定路径或覆盖已有文件。文件使用与控制连接独立的双向 TLS 连接，复用同一 TCP 监听端口。支持非空或空的单文件，最多 64 GiB，传输进度及双端取消；按 128 KiB 分块读写，接收端验证准确长度与 SHA-256 后原子提交。普通中断、拒绝及校验失败会清除未提交的 .nremote-*.part 暂存文件；进程被强制终止或掉电可能留下未完成暂存文件，应由本机用户检查并清理。收到保存确认前不能断定对端已经保存，故失败后不自动重试。当前不提供文件夹、批量传输或断点续传。

双端必须使用同一版本（控制协议 v8）。macOS 主控连接 Windows 被控时，在支持光标排除的 SDR 捕获路径上协商独立光标：传输远端形状、可见性及热点，由主控系统光标即时呈现；不支持时保留原视频光标路径。HDR 仍使用原采集路径。视频编码可自动选择或显式指定 H.264 Main、HEVC Main、HEVC 4:4:4、HEVC HDR10。自动仅优先选择双端支持的普通 HEVC，否则使用 H.264；高级画质需主动选择且不得静默降级。普通模式为 8-bit SDR 4:2:0；真彩为 10-bit HEVC RExt SDR 4:4:4，保留完整空间色度，不表示源桌面具有原生 10-bit 色深或无损压缩。HDR10 使用 10-bit 4:2:0、PQ、BT.2020，需源端原生 HDR 采集和接收端 HDR/EDR 输出。当前 Windows 仅在活动 HDR 输出上启用 HDR，macOS 源端需 Apple Silicon 与 macOS 15+。编码器、SPS、解码像素格式和显示能力不匹配时拒绝或结束会话。物理 HDR 端到端及持续 4K60 验收须在符合条件的设备上完成。显示设置在桌面请求时单独授权：保持原模式、跟随主控屏幕或窗口物理像素、自定义模式或虚拟扩展屏；DPI 可保持、跟随或指定。串流按被控端实际模式建立，跟随策略可在连接中根据主控窗口尺寸、屏幕位置和本地显示配置变化自动重协商，同一显示器内的模式变更需经被控端预先授权；不支持的目标模式保留当前画面，不会冒充真实分辨率。主机防火墙需在可信局域网允许 UDP 51190（发现）、TCP 51191（加密控制）及 UDP 51200–51399（ICE/DTLS-SRTP 媒体）。使用 TCP 会话双方的实际 IPv4 地址约束媒体候选，不配置公网 STUN/TURN 服务。不要向公网暴露端口。

两个平台的侧栏均提供局域网设备、可信设备和本机显示与引擎页面。可信设备页面按证书指纹管理长期权限。撤销或缩减权限会取消对应入站会话并使旧重连凭据失效。Mac 的本机显示检测为只读，连接过程中可取消尚未完成的连接请求。

Windows 的身份和可信设备数据位于 %LOCALAPPDATA%\NRemote，设备私钥由当前用户 DPAPI 保护。macOS 设备身份保存在当前用户 Keychain，可信设备记录位于用户应用支持目录。启动时在后台读取设备身份；若系统需要授权，点击本机设备区的“授权设备身份 / 重试”并完成系统确认。已有配对记录却找不到原身份时不会静默生成新证书。复制应用时不要复制其他设备的身份数据。

## macOS 显示配置与恢复

- 仅修改单活动、非镜像、未旋转、活动控制台下的可验证显示器模式；不改变其他显示拓扑。枚举完整 HiDPI 模式列表并确保原始精确模式仍可选。自动分辨率跟随保持当前 Retina 比例。会话内系统缩放只允许选择当前刷新率下实际宣告、可恢复的原生物理/逻辑模式；不支持时拒绝请求。
- 独立进程持有原始 UUID、Quartz 显示 ID、模式 ID、物理及逻辑像素与刷新率。修改前写入 ~/Library/Application Support/NRemote/mac-display-lease.json，采用 Quartz 的会话级配置，不写永久系统显示偏好；正常停止、管道关闭和心跳超时均尝试恢复。多次动态调整始终保存第一次修改前的模式。本地手动修改优先；原显示拓扑无法确认时保留恢复记录，不擅自修改其他屏幕。
- 存在遗留恢复记录时不再开放新的模式租约。可在“本机显示与引擎”页面选择“恢复显示”并确认；这会先结束被控服务。独立恢复入口为打包应用的 --recover-display，仅限本机使用。
- 运行 artifacts/macos/Release/NRemote.app/Contents/MacOS/NRemote.Mac.App --display-preflight 验证公开 Quartz 模式、原始模式可恢复性和独立进程，只预演，不提交真实显示配置。模拟恢复与实际预演不能代替本机可安全操作条件下的实际切换和断开恢复验收。

## Windows 显示配置与恢复

- 仅在 Windows 活动控制台会话修改可验证的显示模式，不自动覆盖其他显示器或克隆路径。
- 超级屏采用独立可选的 IddCx 提供方。固定上游发布、包 SHA-256、目录签名证书及成员哈希见 scripts/virtual-display-package.json；当前使用 MttVDD 11.30.4.434（上游 25.7.23 发布的 x64 驱动包）。NRemote 只管理经过本机管理员登记的确切设备实例及已验证驱动版本，不使用 UU 或其他虚拟适配器。
- 在具备本机操作条件的被控电脑上，先运行 scripts/prepare-virtual-display.ps1 准备已验证的驱动包与分辨率配置。默认预配置 14 种常用横屏及超宽屏尺寸，以及 30/60/90/120/144 Hz 刷新率，共 70 个展开模式；可在 80 个展开模式的上限内使用 -Mode @('3024x1964@60','2560x1600@120') 增加所需真实模式，随后核对目标驱动与编码器支持情况。准备操作只写工程缓存。
- 可先在管理员 PowerShell 中运行 scripts/manage-virtual-display.ps1 -Action Stage，仅将已校验的签名包暂存至 Windows 驱动仓库，不创建设备、不启动驱动、不重启。再运行 scripts/manage-virtual-display.ps1 -Action Install -WhatIf 预演安装；确认有本地恢复手段、关闭 NRemote 并退出可能受显示切换影响的远控后，运行 -Action Install，按提示确认。安装须确认真实独立监视器已出现，并将其安全断开至待用状态。已有独立兼容驱动时可用 -Action Enroll 明确登记；-Action Park 仅断开已登记的虚拟监视器；-Action Remove 只移除已登记实例。安装需要通过 Windows 自身签名策略，不导入额外信任证书、不关闭签名校验、不自动重启。
- 安装后在 Windows 显示设置中保留恰好一个专用可用的未启用虚拟输出，用于会话内激活；也可在无物理屏环境预先启用该独立虚拟输出。激活和捕获兼容性必须在目标机实测。本版本不会关闭原物理屏、全局重载 VDD 或在会话中修改其模式列表；未预配置的任意尺寸动态创建和从无活动显示器自动创建仍不支持。
- DPI 修改采用版本限制及读取结果交叉验证的 Windows 非公开每显示器缩放接口。未能验证时禁用；实际写入兼容性须在目标机验收。
- NRemote.DisplayGuard.exe 与主程序一起部署，持有独占租约，修改前保存 %LOCALAPPDATA%\NRemote\display-lease.json。正常结束、断开、主进程异常或心跳超时触发恢复；启动时检查遗留记录。切换期间始终保留最初的配置，逐次事务写入恢复记录；本地手动修改优先。升级程序前先结束并恢复已有显示租约。
- 紧急情况下在被控机选择“紧急恢复显示”，或在活动控制台运行 NRemote.DisplayGuard.exe --emergency-restore；仅恢复遗留记录运行 --recover。失败时保留记录供后续处理。驱动失效、设备移除或其他进程同时修改配置时不能保证恢复。

## Windows 必要验证

```powershell
.\build.ps1 -Configuration Release -Test
```

验证程序覆盖消息边界、证书身份校验、双向配对及拒绝连接、可信设备持久化和撤销、显示模式决策、物理像素坐标映射、显示及编码器枚举。

针对视频链路修改，可按需运行：

```powershell
dotnet run --project tests/NRemote.Tests/NRemote.Tests.csproj -c Release --no-build -- --video-loopback
dotnet run --project tests/NRemote.Tests/NRemote.Tests.csproj -c Release --no-build -- --desktop-encode
dotnet run --project tests/NRemote.Tests/NRemote.Tests.csproj -c Release --no-build -- --rtc-video
dotnet run --project tests/NRemote.Tests/NRemote.Tests.csproj -c Release --no-build -- --desktop-session
```

--video-loopback 验证生成图像的本机 GPU 编解码；--hevc-probe 验证普通 HEVC；--color-probe 验证 1080p/4K 真彩及 HDR10 GPU 编解码（含单像素色度保留检查），不等同实际 HDR 屏幕显示；--desktop-encode 验证实际桌面采集编码，不保存或传输；--rtc-video 使用生成图像验证本机 DTLS-SRTP 视频闭环和非授权 ICE 候选拒绝；--desktop-session 使用本机两个临时设备身份、实际桌面采集和隐藏窗口验证完整控制协商及媒体生命周期。最后两项需要本机私有 IPv4 网卡，所有媒体仅在本机内处理，不保存或发送至外部设备，不注入键鼠。短时闭环不能替代真实双机持续性能验收。普通文档修改无需重新执行视频探测。默认验证包含模拟显示租约、异常写入、日志重放、DPI 与本地修改保护。追加 --display-config 在合格物理或已登记虚拟显示上验证真实 CCD 模式可行性及独立守护进程预演，不执行真实显示切换。若唯一活动显示属于第三方驱动则跳过其模式变更验证。--desktop-session 使用真实 GPU 媒体链路与仅供测试的只读显示租约验证媒体代次更新、目标模式拒绝及 DPI 权限，不对真实桌面进行修改。

## 双机媒体验收

使用 tests/NRemote.Media.Tests 在两台已明确同意参与验收的电脑上测试实际桌面。两端各自先完成原生构建，再构建该项目（Windows 使用系统 dotnet；macOS 可使用 artifacts/tools/dotnet/dotnet）：

~~~text
dotnet build tests/NRemote.Media.Tests -c Release
~~~

一端运行 dotnet run --project tests/NRemote.Media.Tests -c Release --no-build -- --send LOCAL_IP PEER_IP；另一端运行相同命令，将 --send 改为 --receive，并交换 LOCAL_IP、PEER_IP。接收端可在命令末尾追加 30 或 60 指定请求帧率（默认 30）。使用两台设备的直连局域网地址。

发送端输出 NR_MEDIA_READY 及本次临时证书指纹和监听端口，接收端输出其临时证书指纹。在发送端终端输入接收端指纹；在接收端终端输入发送端指纹及端口（空格分隔）。默认只允许本次明确固定的对端及主显示器原有模式；拒绝输入、剪贴板、分辨率和 DPI 修改。验收结束自动停止共享并移除临时信任数据，不保存画面。运行期间画面仅在参与验收的两台设备之间经加密媒体通道传输。

双端显式追加 `--system-scale` 可验收真实系统缩放、媒体代次更新及断开后的原始显示恢复。此模式会暂时修改被控端显示布局，须确认具备独立恢复条件，不得对唯一活动的第三方虚拟屏执行。macOS 发送端还需追加 `--scale-helper=ABSOLUTE_APP_EXECUTABLE`（指向已构建的 NRemote.app/Contents/MacOS/NRemote.Mac.App），使用正式应用的独立恢复进程。Windows 发送端由测试构建自动携带恢复进程，必须使用带 PerMonitorV2 清单的 NRemote.Media.Tests.exe（不可直接 dotnet 加载 DLL）。先运行该 EXE 的 --list-displays 列出活动显示器和真实可恢复缩放档位；双端追加 --display-id=EXACT_ID 明确选择同一被控显示器，Windows 发送端禁止隐式选择主屏进行系统缩放验收。独立副屏的 DPI 验收同时核对其他活动输出的模式、位置及 DPI 未变。测试只选择实际宣告的相邻系统缩放档位，不注入键鼠，不保存画面。双端追加 --super-screen 可验收 Windows 被控端预先安装并处于待用状态的独立虚拟屏：请求 2880×1800@60 Hz、150% DPI，验证虚拟主屏、物理输出的模式及 DPI，随后调整 DPI、跟随至支持的 2560×1600@60 Hz 模式并保留手动 DPI，验证断开后虚拟屏恢复待用、原物理布局恢复。仅在独立虚拟屏验收时，双端可额外显式追加 --input-probe，在专用测试窗口中验证真实鼠标坐标、单击、滚轮、测试按键和断开释放；当前台窗口、指针或本地输入状态不符合预期时终止测试。该测试同样需要 --display-id 指定物理显示器。 双端可追加 --resize-rounds=0..8 重复往返分辨率切换，及 --hold-seconds=0..120 验证持续呈现和控制心跳；持续测试不注入键鼠。双端可在 --super-screen 测试时追加 --control-lease，以实际授予控制权限并验证每代媒体的控制租约重建和结束清理，测试端始终禁止注入键鼠；不能与 --input-probe 或 --mac-input-probe 合用。Windows 被控与 Mac 主控可在 --control-lease 或 --input-probe 模式追加 --separate-cursor，分别验收独立光标协商、查询或隔离测试窗口内的形状与画面光标排除。Mac 被控端的专用输入验收使用双端 --mac-input-probe（不修改显示配置、不与超级屏测试合用），要求单活动主屏、辅助功能权限及本地输入空闲，且测试窗口必须前台、无遮挡。任一前置条件不满足即停止，不注入后续事件。

验收程序验证实际桌面、双向 TLS 认证、ICE/DTLS-SRTP、硬件媒体管线、真实渲染及四种视口裁剪。输出首次渲染等待、短时实际渲染帧率、媒体流量、接收队列丢弃数和控制 RTT；这些不是端到端交互延迟、总网络丢包率或长期性能保证。不得把测试授权入口合并进正式客户端。

## 工程约定

- [架构与关键设计约束](docs/architecture.md)：模块职责、会话与显示设计、安全边界、性能和驱动要求。
- `src/NRemote.Protocol/nremote.proto`：协议消息的唯一结构定义。
- `src/NRemote.Native/Interop/nremote_native.h`：Windows 原生 ABI 定义；macOS 对应 src/NRemote.Mac.Native/Interop/nremote_mac.h。

按需维护可执行的构建说明和长期有效的设计约束。接口细节优先记录在接口定义和对应源码中，不复制成独立清单。不保留临时分析、重复的开发记录或过时的方案版本。

## License

NRemote 原创代码及文档采用 MIT 许可证（[LICENSE](LICENSE)）。FFmpeg HEVC RExt 回移补丁按其原有 LGPL-2.1-or-later 许可分发，见 [补丁](scripts/patches/ffmpeg-hevc-rext.patch) 及 [LGPL 许可正文](scripts/patches/COPYING.LGPLv2.1)。第三方依赖与虚拟显示驱动保留各自上游许可；仓库不包含其二进制构建产物或安装包。
