# Changelog · 变更记录

## 0.1.1 · 2026-12-27

[Download and upgrade](releases/v0.1.1.md) · [Illustrated guide](wiki/Home.md) · [图文教程](wiki/Home-zh-CN.md) · [验证记录](verification/0.1.1.md)

- Install the agent as a boot service under the existing profile or start the desktop at sign-in. Inspect and remove them independently from the desktop or CLI.
- Check the firewall before asking for permanent inbound rules. Review the actual listener, address family and scope. Rules stay until you change or remove them.
- Install a LuCI app on OpenWrt for pairing, shares, startup and firewall controls. A separate optional Web console stays on loopback.
- Use DEB, AppImage or pacman packages on x64 and ARM64. Download names now put the platform first.
- Reconnect after a route change, release a revoked virtual adapter when the original notification cannot reach the client, and wait for the old process to finish during a fast restart.
- Build, verification, release and handbook tools use C# and the pinned .NET 11 SDK.

### 中文说明

- 桌面和命令行都可设置开机运行的系统服务，以及登录后打开界面或启动后台。沿用本机账号和配对数据。
- 运行时先检查防火墙，再按实际监听提出永久规则。用户确认后才写入，可在停止服务后单独移除。
- 新增 OpenWrt LuCI 应用。配对、共享、开机启动和放行规则都在路由器管理页操作。本地 Web 控制台可单独安装。
- Linux x64 和 ARM64 提供 DEB、AppImage、pacman 及便携归档。下载文件按平台和架构命名。
- 修复切网后直连恢复不稳定、撤销组网时可能残留本机路由，以及快速重启时后台偶发退出的问题。
- 构建、验证、签名发布和图文手册生成工具迁至 C# 与 .NET 11。
