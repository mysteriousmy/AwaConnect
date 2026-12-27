# Linux 窗口残缺的复现与验证

首次记录于 2026-12-23，窗口验证更新于 2026-12-25 · .NET 11 NativeAOT · Linux x64

## 现象与处置

窗口宽 942、高 1010 时，有时能看到背景、滚动条和一条流量图，导航和文字却消失了。测试时本机 IPC 仍能读取会话，回显连接继续收发。只重建界面即可恢复。不要为此清空配置或重新配对。

桌面、Android 和浏览器使用 AwAUI 0.3.22，共享 UI 引用 AwAUI.Arc.Primitives 0.3.9。Linux 桌面启动时，若用户没有显式指定渲染器，就在当前进程中优先使用 Vulkan。没有可用 Vulkan 驱动时由框架回退到软件渲染。可用 `--software` 单独检查软件路径。页面和弹窗保留位移动画，遮罩单独变色，避免对整页做透明度合成。下文 GLES 对照与开销数据保留当时的 0.3.10 实验结果。

## 无边框窗口

在 早期测试构建 上，用[窗口交互测试](../../tests/AwaConnect.Lab/Titlebar.cs)分别启动私有 Xfwm4 和嵌套 niri。检查初始尺寸、拖动、弹窗上方的窗口按钮、最大化后屏幕最右上角的关闭热区、双击最大化与还原、八个方向的缩放、最小化与恢复，以及 390 × 530 下的关闭操作。X11 额外核对窗口管理器返回的四边尺寸均为零，niri 核对恢复后的进程 ID。

```bash
# 在下方图形回归依赖之外，X11 需要 xfwm4、xprop 和 dbus-run-session。
tests/ui/render.sh --titlebar --backend x11
tests/ui/render.sh --titlebar --backend wayland
```

Windows x64 的程序包在隔离的 Wine 环境中检查了最大化、还原、关闭和重新接管同一后台。Windows 11 的 DWM 边框与分屏菜单、macOS 的原生按钮位置仍需相应系统实机复核。

### 在当前设备上查版本

进入「偏好设置 → 本机控制 → 版本信息」。AwAUI 和 AwA.Arc 的版本取自编译引用，平台名和渲染后端取自活动窗口。图中的 `GPU (Vulkan)` 是 AwAUI 返回的后端名称。测试使用 Mesa lavapipe，它在 CPU 上执行 Vulkan。这一行不能说明设备使用的是哪一块物理显卡。缺少驱动时实测会显示 `Software (Vulkan fallback)`，显式选择软件路径则为 `Software`。

![在隔离的 Wayland 桌面查看界面版本和渲染后端](../media/versions.png)

Linux 构建目录中也可以运行 `./artifacts/linux-x64/desktop/AwaConnect --version`，只打印客户端和两个 UI 依赖的版本，不创建窗口、身份或服务。

## 确认修复是否生效

在[构建完成](../build.md)的 Linux x64 工作区中，用普通用户运行。测试依赖 C 编译器、X11 开发库、Xvfb、xvfb-run、xauth、xdotool、xclip、ImageMagick（保存截图时）、iproute2、procps、util-linux，以及可用的无特权用户命名空间。Wayland 还需要 wl-paste 和支持在 X11 窗口中运行的 niri。所有操作均在独立显示器和网络命名空间中进行。

```bash
export AWA_AGENT="$PWD/artifacts/linux-x64/agent/awaconnect"
export AWA_RUST_AGENT="$AWA_AGENT"
export AWA_SERVER_EXE="$PWD/artifacts/linux-x64/server/awaconnect-server"

# 传入本机 Mesa lavapipe 的绝对路径，只在测试环境使用软件 Vulkan ICD。
tests/ui/render.sh --backend wayland --lavapipe /usr/share/vulkan/icd.d/lvp_icd.json
tests/ui/render.sh --backend x11 --lavapipe /usr/share/vulkan/icd.d/lvp_icd.json

# 不指定 ICD 时，测试故意提供不存在的驱动路径，确认回退。
tests/ui/render.sh --backend wayland
tests/ui/render.sh --backend x11
tests/ui/render.sh --backend wayland --software
tests/ui/render.sh --backend x11 --software
```

回归用例对首屏的标题、按钮、概览、流量、设备卡片分别检查可见像素。打开「添加映射」后，保持指针停在按钮上，按 Esc 返回，持续检查显示，重复两次。再切到「服务映射」，切回概览，将窗口改为 1240 × 824 后恢复原尺寸。测试还检查渲染器日志与正常退出，并通过独立显示器的私有剪贴板核对「版本信息」与 NuGet 锁文件、渲染路径是否一致。

![图形回归环境中的 942 × 1010 Wayland 窗口](../media/wayland.png)

### 点击输入框边缘

此前，高 44 像素的输入框只有中间 24 像素高的区域可以编辑。点到上下内边距时，外框收到点击，内部编辑器失去焦点。Chromium 的可访问性树显示编辑区高度为 24，原生 X11 中按相同位置输入也无法保存。现把内边距移入 Arc 的编辑控件，并在表单出现校验提示时保持编辑区的标识稳定。

[窗口测试](../../tests/AwaConnect.Lab/Render.cs)分别点击名称和目标字段靠近边缘的位置，输入测试名称与回环地址。保存后通过本机管理接口确认名称和地址准确、协议为 TCP、允许列表为空，两条既有连接的标识未变，再删除测试映射。[浏览器测试](../../tests/ui/console.mjs)还会检查编辑高度、焦点、无效地址提示与更正后的保存结果。

## GLES 对照

以下两条命令专供复现或比较候选修复。它们刻意绕过应用的 Vulkan 默认值。在当前锁定包上可能以 `focus after dialog disappeared` 失败。不要在用户会话中强制指定此后端来验证正常安装。

```bash
tests/ui/render.sh --backend wayland --gles
tests/ui/render.sh --backend x11 --gles
```

- 在同一组测试数据和窗口尺寸下，原版 GLES 在全页透明度合成或弹窗关闭后的键盘焦点状态中能触发裁剪。单独试验 0.3.13 时也见过相同现象。移除全页透明度只能减少触发条件。
- 临时实验使用 NuGet 元数据中记录的 [AwAUI 源码版本](https://github.com/AwAUI/AwAUI/tree/d15f1e8f6b241dd190d9fd967d5c90a89c23bf62)。在实验副本上，把 `.page` 的透明度固定为 0.965，强制先绘制离屏图层，再绘制窗口。观察到窗口内图层上下颠倒、裁剪位置不合预期。放弃默认帧缓冲直出，强制先绘制到 FBO 再整体复制，可以避开问题。
- 另一个实验保留直出，只在普通四边形管线中从顶点传递高精度的逻辑 Y 坐标，片元使用 `floor(vLogicalY) + 0.5` 取得像素中心。使用相同的临时透明度，在 Mesa llvmpipe 26.3.1 上，修改版 NativeAOT 通过上述两种窗口系统的像素与交互检查，原版在首屏失败。独立的 Gamescope 无头会话中，RX 9070 XT 的 radeonsi 渲染也能看到修改前后的差异。
- 正常产品使用锁定的 NuGet 包。正式桌面程序在同一块显卡上使用 RADV Vulkan，Wayland 和 XWayland 首屏均正常。对真实显卡的图形正确性检查只覆盖首屏，另有下文的性能采样。完整交互回归在隔离的虚拟显示器上完成。Intel 核显的 Gamescope 截图进程异常退出，未取得可用验证结果。

这些对照可以缩小排查范围。它们没有证明所有 GLES 驱动共用一个故障根因。实验未覆盖透视管线、移动设备、所有滤镜与像素精度场景。应用构建没有引入自定义 AwAUI 包或要求本机存在另一个仓库。

## 动画和进程开销

给前面的命令加上 `--profile` 可同时检查流量图持续更新、短时动效、停止状态和「减少动效」开关。测试观察实际窗口像素，模拟器使用 CPU 处理图形。数据来自本次 Linux x64 NativeAOT 程序包及两个实时回显会话。主机为 Core Ultra 7 270K Plus、系统报告约 46.5 GiB 物理内存。结果用于排查回归，不能保证其他主机的帧率和资源占用。

[六组原始测量](data/linux-ui.json)只统计 UI 进程。每个后端单独启动一次，先启动临时中心与设备。首屏时间从创建界面进程到标题和主图区域通过像素检查，含采样间隔。X11 先按默认尺寸启动，随后调整到 942 × 1010，Wayland 直接以此尺寸启动。动效列为指针进入后 2.25 秒内实际观察到的主图右侧图像变化次数除以时间，可能漏帧，不能当作精确显示器刷新率。六组在动效结束后和打开「减少动效」后都观察到零次图像变化，流量图另行验证。

| 显示环境 | 首屏毫秒 | 实时流量 CPU | 动效 CPU | 图像变化/秒 | 动效 PSS MiB |
| --- | ---: | ---: | ---: | ---: | ---: |
| Wayland · Vulkan 模拟 | 276 | 4.00% | 163.80% | 62.2 | 137 |
| Wayland · 自动回退 | 103 | <0.17% | 4.88% | 62.2 | 69 |
| Wayland · 软件 | 105 | <0.17% | 5.77% | 61.7 | 68 |
| X11 · Vulkan 模拟 | 293 | 3.83% | 156.07% | 58.5 | 165 |
| X11 · 自动回退 | 92 | 0.17% | 7.54% | 61.2 | 76 |
| X11 · 软件 | 204 | 0.17% | 6.66% | 59.9 | 71 |

CPU 以一个逻辑核心为 100%，按进程用户和内核累计时间差计算，主机时钟刻度为 10 毫秒。6 秒内未测到增加时用 <0.17% 标记。PSS 取 `smaps_rollup`，共享页按共享进程分摊，未计独显显存、合成器、采样进程或后台服务。只看到 `GPU (Vulkan)` 却发现 CPU 偏高时，可以用 `--software` 比较。lavapipe 的渲染在 CPU 上完成。

为了单独验证物理显卡，在仅有临时账号数据的 Gamescope 无头会话中，使用 RX 9070 XT、RADV 和原始 NuGet 包，给本地实验构建加上每秒计数。XWayland 中，动画停止后，5.1 秒的实时流量窗口测得单核 0.20%、约 54 MiB PSS。向 Gamescope 发送的模拟指针移动未能稳定触发动效。因此另在 Wayland 的实验构建上将入场动效延长到 13.8 秒，以便持续观测。完整的连续区间记录到每秒约 60 次画布重绘请求，6.1 秒和 2.3 秒的 UI 进程 CPU 分别为 2.79% 和 3.48%，PSS 约 71 MiB。停止后 6.1 秒为 0.16%。实验计数和延长动画均未打入交付程序。

连续打开和关闭版本弹窗 50 次后，X11 软件渲染和 Wayland 模拟 Vulkan 的文件描述符数分别保持为 22 和 32。内存受引擎缓存、驱动和垃圾回收影响。不能用一次弹窗实验推断没有泄漏。

### 窗口长时间运行

在[桌面进程测试](../../tests/AwaConnect.Lab/DesktopPeer.cs)中，可以加长界面重新接管后台后的观察时间。下面用五分钟预检。使用与上面相同的窗口尺寸，私有 X11 软件渲染，一台已核验设备和两项映射。保持原直连及中继会话，每分钟在持续转发和静置间切换。静置区间结束时仍会做一次连通性检查。终端每分钟输出进程的 RSS、PSS、线程、文件描述符、CPU 和图表变化情况。

```bash
AWA_DESKTOP_TEST_SECONDS=300 ./scripts/verify.sh desktop
```

每个区间都检查窗口、概览、设备在线状态和映射行的可见像素。收发期间流量图必须变化。关闭窗口后由第三个界面进程再次接管，前后核对 Agent PID、两条原会话 ID、目标连接数及回显数据。测试还覆盖切换启动目录、空或相对的 `XDG_STATE_HOME`、缺值和重复的命令行路径参数。
