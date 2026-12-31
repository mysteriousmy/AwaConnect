# AwaConnect 图文使用手册

[English](Home.md) · [使用手册](Home-zh-CN.md) · [下载](https://github.com/mysteriousmy/AwaConnect/releases/latest)

**建议先用两台设备、一个应用试通。** 教程中 `Desk` 是家中电脑，`Phone` 或 `Laptop` 是发起访问的设备。先在自己的 Wi-Fi 下验证一遍，出门前再把手机切到移动数据试一次。

![已经加入个人网络的家中电脑](images/home-hero.png)

## 从哪一章开始

| 你的情况 | 先读 | 准备条件 |
| --- | --- | --- |
| 只有电脑和手机 | [独立配对](First-connection-zh-CN.md) | 两端能核对屏幕上的配对码，网络有可达路径 |
| 长期使用多台自己的设备 | [Windows 或 Linux 部署中心](Self-hosting-zh-CN.md) → [个人模式](Personal-mode-zh-CN.md) | 管理员和设备账号各一个 |
| 新电脑登录后不想手输确认码 | [把手机设为管理设备，扫码批准电脑](Personal-mode-zh-CN.md) | 设备账号和自己掌管的手机 |
| 有 Docker 主机或 NAS | [Docker 与 Compose 一键部署](Docker-zh-CN.md) | Linux x64 或 ARM64 和可直达的域名或 IP |
| 临时让朋友接入、指定端口或精细授权 | [高级模式](Advanced-mode-zh-CN.md) | 逐台批准、互认身份并明确授权 |
| 一台网关共享多个内网或按来源记录访问 | [多网段与回程路由](Subnet-routing-zh-CN.md) | 能到达目标地址的 Linux 或 OpenWrt 网关 |
| 电脑没有桌面，想和手机配对或排查串流 | [终端菜单、扫码、流量和组网图解](Command-line-zh-CN.md) | CLI 包或桌面版自带的命令行 |
| 家里的路由器 | [OpenWrt](OpenWrt-zh-CN.md) | 准确的软件包架构和恢复路由器的方法 |

## 按用途查找

- [安装 Linux 包、开机运行、登录自启与永久防火墙规则](System-service-zh-CN.md)

- [Moonlight 串流、远程桌面、SSH 和 NAS](Remote-access-zh-CN.md)
- [分清直连、中继、入口就绪和已连接](Troubleshooting-zh-CN.md)
- [虚拟组网、访问网关后的主机和两端网段重叠](Advanced-mode-zh-CN.md)
- [设置主题、升级、验签和恢复访问](Updates-zh-CN.md)

截图中的黄色编号对应图下的操作说明。截图使用隔离的演示环境，设备名称、指纹、配对码、端口和日期都仅供示意。窄屏设备的导航在底部。

## 判断有没有成功

**已配对**表示双方已确认设备身份。**已共享**表示发布端已授权某项服务。**入口就绪**表示访问端在本机监听。**已连接**表示后台之间有可用通道。最后一步始终是从实际应用访问一次。

---

[返回目录](Home-zh-CN.md) · [下一篇](First-connection-zh-CN.md)
