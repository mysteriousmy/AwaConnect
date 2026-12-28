# 纯命令行与图形界面混用

[English](Command-line.md) · [使用手册](Home-zh-CN.md) · [下载](https://github.com/mysteriousmy/AwaConnect/releases/latest)

[命令行完整参考](../cli.md)按任务列出快捷命令、高级命令和脚本接口。本页用最短路径连接一台无桌面电脑和一部手机。

## 电脑只跑 CLI，手机用界面

解压对应平台的 CLI 包，将它加入 PATH。桌面包里的 `agent/awaconnect` 可以直接用，Windows 需要 `.exe` 后缀。下面的 `Desk` 是电脑首次起的名字。

```bash
awaconnect start --name Desk
awaconnect pair
```

手机按[独立配对图解](First-connection-zh-CN.md)扫码。只有 IPv4 时优先回传应答文件，按[手动交换文件](../personal.md#手动交换文件)导入即可。同一可信 Wi-Fi 内也可点「尝试直接发送」并发送请求。终端太窄时，上一条改用 `awaconnect pair --png invite.png`。回到电脑执行 `awaconnect ls` 核对两端的八位配对码。确认后执行 `awaconnect accept 实际配对码`。不认识的设备执行 `awaconnect cancel-pair`。

```bash
awaconnect share moonlight --to Phone --for 2h
awaconnect ls
```

将 `Phone` 换成手机在列表里的名字。手机弹出共享窗口后点「一键连接」，按[串流教程](Remote-access-zh-CN.md)添加主机。提前撤回执行 `awaconnect unshare Moonlight`。保留后台时可以关掉桌面窗口，执行 `awaconnect stop` 会中断连接。

## 访问端也用终端

另一台电脑拿到邀请文件后，先执行 `awaconnect scan invite.png`。通过独立渠道核对邀请指纹，再传给 `--fingerprint`。邀请端仍然需要核对并同意。

```bash
awaconnect start --name Laptop
awaconnect scan invite.png --send --fingerprint "$checked_fingerprint"
# 对方确认并共享完成后
awaconnect ls Desk
awaconnect use Desk Moonlight
```

## 有中心账号

使用 `awaconnect auth login.png`，核对中心指纹，输入 `yes` 和隐藏的设备密码。首台设备在管理后台确认。后续设备可由管理设备执行 `awaconnect approve Phone`，输入申请方提供的八位数字。

**电脑用 CLI、手机用图形界面**。电脑登录后在等待确认期间执行 `awaconnect qr approval --png request.png`，把生成的 PNG 显示在屏幕上。[管理手机扫码](Personal-mode-zh-CN.md)或从相册识别，核对后点「确认加入」。用完删除图片。

## 高级选项

`awaconnect -h` 只列常用操作，`awaconnect --help` 展开全部命令。单独看某项用 `awaconnect share --help`。自动化调用可使用 `--json` 和标准输入。

```bash
awaconnect ls --json
printf '%s\n' '{"op":"diagnose"}' | awaconnect request
```

使用中心或支持协调的独立辅助节点时，在发起端执行 `awaconnect paths --traversal-retries 2` 设置换端口重试次数。可选 0 到 4 次，默认 2 次，首次另计。连接后用 `awaconnect nat --json` 查看[每轮探测结果](../cli.md#查看中心模式的-ipv4-打洞过程)。

更多用法见[高级命令索引](../cli.md#高级命令索引)。同一台电脑更换 CLI 和图形界面时，保持操作系统账号和数据目录一致。

## 在终端生成邀请

出现 `no_candidates` 表示当前没有可放进邀请的地址。先用 `awaconnect diagnose` 核对网络并尝试可信局域网。出现 `active_invite` 表示邀请还有效，可以继续用原二维码，也可以执行 `awaconnect cancel-pair` 取消。终端二维码显示不完整时，可用以下命令换成图片。请使用尚不存在的文件名，这会作废旧邀请和应答。

```bash
awaconnect pair --replace --png invite.png
```

[开机服务、登录自启和防火墙提示](System-service-zh-CN.md)

---

[返回目录](Home-zh-CN.md) · [下一篇](OpenWrt-zh-CN.md)
