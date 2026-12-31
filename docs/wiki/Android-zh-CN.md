# 安卓手机连接电脑并串流

[English](Android.md) · [使用手册](https://mysteriousmy.github.io/AwaConnect/index-zh-CN.html)

下面用一台叫 **Desk** 的电脑和一部叫 **Android** 的手机演示。电脑可以只装命令行，手机使用图形界面。桌面用户可以跟着[电脑端图解](https://mysteriousmy.github.io/AwaConnect/first-connection-zh-CN.html)完成相同操作。图中的名字和地址是测试示例，请以自己的设备显示为准。

**使用自建中心时**，先[把手机设为管理设备](Personal-mode-zh-CN.md)。电脑登录后点「显示确认二维码」，手机点「新设备申请 → 这台电脑 → 扫一扫」，核对完整指纹后确认。然后直接看下方第 3 步的 Moonlight 共享。

## 1. 让手机找到电脑

从[下载页](https://mysteriousmy.github.io/AwaConnect/downloads-zh-CN.html)选择 Android 安装包。大多数手机使用 arm64。安装前核对签名。升级时直接覆盖安装即可保留设备身份和配对。

先把电脑和手机连到互通的局域网，再在电脑终端运行下面的命令。第二条会显示一张 10 分钟有效的邀请二维码。

```bash
awaconnect start --name Desk
awaconnect pair
```

![① 若系统询问附近设备权限，允许访问以便在局域网发现和连接设备](images/android-nearby.png)

![② 在手机首页点右上方的扫码图标](images/android-start.png)

部分系统还会询问通知权限。允许后可从通知栏查看服务状态。请只把邀请发给要配对的设备。

## 2. 扫码并核对配对码

![③ 直接扫码，或者从相册识别电脑导出的二维码](images/android-album.png)

如果终端显示不完整，可在电脑上改用 `awaconnect pair --replace --png invite.png` 生成图片，私下传到手机。点击「从相册识别」选择原图即可，无需相机权限。这条命令会作废旧邀请。若图片文件已存在，请换个文件名。

未检测到共同的公网 IPv6 时，先按[独立配对图解](First-connection-zh-CN.md)回传应答。两端在同一可信 Wi-Fi 时也可以选「尝试直接发送」，继续下面的操作。

核对邀请设备名称和指纹，点「发送配对请求」。电脑执行 `awaconnect ls`，比对两边显示的全部 8 位配对码，一致才输入 `awaconnect accept <配对码>`，把尖括号一起替换。收到陌生请求时取消邀请。遇到超时，按[手动应答步骤](https://mysteriousmy.github.io/AwaConnect/first-connection-zh-CN.html)继续。

## 3. 只给这部手机共享 Moonlight

先在电脑确认 Sunshine 等串流服务可用。手机点设备列表中的「连接」，等状态变为「已连接」。电脑执行 `awaconnect ls` 确认手机的实际名称，再共享两小时。

```bash
awaconnect share moonlight --to Android --for 2h
```

![④ 电脑新增共享后，手机的「可用服务」中点「一键连接」](images/android-new.png)

![⑤ 看到「本机入口」和「入口就绪」，点进去查看要填的地址](images/android-connected.png)

如果当时只完成了配对，还没连通，点「连接」或「查看共享」获取最新列表。弹窗只展示对方授权的服务，点「一键连接」才会创建本机入口。

## 4. 切到 Moonlight

在「本地访问」查看 47989 的检查结果，或点「测试」。显示「47989 已响应」说明 Sunshine 控制端口有返回。点「访问诊断」查看最近一次请求用了哪种连接方式。HTTP/2 中继会在请求结束后释放通道。界面显示「入口就绪 · 按需连接」时，直接打开 Moonlight 即可。实际串流还会使用其他 TCP 和 UDP 端口。

![⑥ 复制 Moonlight 地址，⑦ 需要切到其他应用时点「允许后台运行」](images/android-stream.png)

![⑧ 系统弹窗中按需点「允许」，这可能增加耗电](images/android-power.png)

在**这部手机**的 Moonlight 中点「+」手动添加主机，粘贴「Moonlight 地址」，图中为 `127.0.0.1:47989`。首次按 Moonlight 提示在主机确认 PIN。应用端口转发用不到系统 VPN。打开虚拟组网才会请求 VPN。

把 AwaConnect 完全收起后试一次连接。如果只在小窗时能连接，返回「本地访问 → 应用详情」，检查系统是否冻结了本应用。不同厂商的开关可能叫「允许后台活动」或「无限制」。只针对 AwaConnect 调整。系统在内存紧张时仍可能回收进程，重新打开应用，检查入口是否就绪再重试。

一加或 OPPO 手机上，即使已忽略 Android 电池优化，厂商仍可能冻结应用。打开当前安装的 AwaConnect 的「应用详情 → 耗电管理」，选择「完全允许后台行为」。这可能增加后台耗电。收起 AwaConnect，等待至少 10 秒，再用 Moonlight 验证。

## 5. 撤回共享并核对

在电脑执行 `awaconnect unshare moonlight`。保持设备在线，等待手机收到更新。

![⑨ 共享生效时有 3 个 TCP 入口和 4 个 UDP 入口](images/android-ports.png)

![⑩ 这是最后一个共享被撤回后的首页，设备仍已连接，流量图下方的入口已移除](images/android-revoked.png)

「已连接」指两台设备间的连接。「入口就绪」指手机可以把本地应用的请求转发过去。撤回最后一个共享后两台设备可以继续保持连接。以后只要配对仍有效，就能再次按需共享。

## 用一个系统 VPN 访问多个内网

先让 Linux 或 OpenWrt 网关按[多网段教程](Subnet-routing-zh-CN.md)授权这台手机并启动网卡。在手机打开网关的「查看共享」，添加网络一次。在「我的设备 → 本机入口」打开该条目。高级模式可到「映射 → 我的访问」。

![⑪ 核对每段的本机访问地址，⑫ 检查并启动 Android 系统 VPN](images/android-subnets.png)

1. ⑪ 在「本机访问地址」逐行核对。示例中，第一段和手机当前网络冲突，访问远端 `10.0.2.35` 时要用 `10.230.2.35`。另外两项保留原地址。可点「查询虚拟 IP」换算。
2. ⑫ 点「检查并启动」，核对所有地址和设备指纹，向下滚动到「同意并启动」。首次使用按 Android 提示允许 VPN。系统可能断开另一条 VPN。
3. 在目标应用中使用刚核对的访问 IP 和原端口。示例中的 `172.24.30.25/32` 只开放这一台主机。断开该连接会同时移除这条共享下的全部路由。

单独的 Moonlight、SSH 等应用映射无需开启系统 VPN。

更多例子见[远程桌面、SSH 与 NAS](https://mysteriousmy.github.io/AwaConnect/remote-access-zh-CN.html)。需要共享整个网段时，请看[高级模式](https://mysteriousmy.github.io/AwaConnect/advanced-mode-zh-CN.html)。
