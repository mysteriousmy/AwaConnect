# 从外地串流、远程桌面、SSH 和访问 NAS

[English](Remote-access.md) · [使用手册](Home-zh-CN.md) · [下载](https://github.com/mysteriousmy/AwaConnect/releases/latest)

以下把家中运行目标程序的电脑称为 **Desk**，笔记本电脑称为 **Laptop**，手机称为 **Phone**。先完成[扫码配对](First-connection-zh-CN.md)或[账号加入](Personal-mode-zh-CN.md)。AwaConnect 负责传输，每个应用自己的密码、密钥或 PIN 仍需核对。

## Android 用 Moonlight 串流

1. 家中电脑启动 Sunshine 等兼容主机，先验证服务在本地可用。AwaConnect 选「共享此设备 → 应用共享 → 串流」，只允许 Phone，开始共享。
2. 手机上看「可用服务」弹窗。错过时点 Desk 旁的「连接」或「查看共享」。

![收到 Moonlight 共享，点一键连接](images/incoming.png)

3. 点 **① 一键连接**。确认整组映射都建立了。应用映射无需开启系统 VPN。

![查看共享和本机 Moonlight 入口](images/stream.png)

4. **①** 重新打开对端的共享清单。**② 本机入口** 是这部手机准备好的监听。点开检查 TCP 47984、47989、48010 和 UDP 47998、47999、48000、48010。48010 分别用于两种协议。
5. 在**这部手机**上打开 Moonlight，手动添加 `127.0.0.1:47989`。再在家中 Sunshine 中完成 PIN 配对。`127.0.0.1` 指的是当前设备，如果在另一台机器中输入就连到那台机器自己的回环端口了。
6. 先用 Wi-Fi，再切移动数据试。串流时观察路径和实时流量。能识别主机却没画面时，重点检查四个 UDP 监听、手机后台策略、主机防火墙和 Sunshine 服务。

**用另一台电脑访问时**，在访问端执行 `awaconnect use Desk Moonlight`，分别看本机入口和 Sunshine HTTP 结果。串流时执行 `awaconnect watch Desk` 查看路径、速率和延迟。[终端输出图解](Command-line-zh-CN.md)

### 只有挂小窗时能连

在 AwaConnect 点「设置 → 后台运行 → 允许后台运行」，按系统提示确认。厂商仍限制后台时，从「应用详情」只给 AwaConnect 开启允许后台活动。通知图标还在也可能已经被系统冻结。收起小窗、回到 Moonlight 实际连接一次才能确认。允许后台活动可能增加耗电。

## 其他常见场景

| 场景 | 家中电脑 | 外地电脑 |
| --- | --- | --- |
| 远程桌面 | 主机系统已开启远程桌面，选「远程桌面」预设 | 在远程桌面客户端输入 `127.0.0.1:23389` |
| SSH | 「SSH」预设，或 `awaconnect share ssh --to Laptop --for 2h` | `awaconnect use Desk ssh`，再执行 `ssh -p 24022 alice@127.0.0.1` |
| 本地网页 | `awaconnect share tcp://127.0.0.1:8080 --to Laptop --name Notes` | `awaconnect use Desk Notes --port 18080`，打开 `http://127.0.0.1:18080/` |
| NAS | 单个应用目标填 `192.168.10.20`，或用[单主机路由](Advanced-mode-zh-CN.md) | 端口映射用本机入口。点对网用接收端显示的访问 IP，重叠网段可选「查询虚拟 IP」。HTTPS 保留主机名校验 |

请替换示例中的设备名、用户名和地址。无需额外向公网开放远程桌面、SMB、SSH 或 Sunshine 的业务端口。用完后可在家中电脑撤回共享。

---

[返回目录](Home-zh-CN.md) · [下一篇](Advanced-mode-zh-CN.md)
