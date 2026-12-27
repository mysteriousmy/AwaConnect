# AwaConnect 技术栈可行性验证

> 本文保留选型时的原型记录。当前客户端使用 AwAUI 0.3.22，OpenWrt 已改用纯 Rust。实际构建、功能和验证范围见[当前状态](STATUS.md)和[平台说明](platforms.md)。

2026-12-23 · 配套[开发计划书 v2.0](AwaConnect-开发计划书.md) · 个人自用与开源自托管

**建议采用 .NET 11、C#、AwAUI、AwA.Arc 和 AotAnywhere。** 桌面应用与连接服务分别发布为 NativeAOT。OpenWrt 运行无头服务，Web 控制台按需安装。Android 已验证双进程原型，发布前还要解决长期后台运行和真机渲染。旧路由器优先由同一局域网内受支持的设备代理。

本次用最小程序验证了编译、启动、界面渲染和回环通信。还没有实现 AwaConnect 隧道、配对、授权、撤销或中继。下文的“通过”只适用于对应实验。

## 1. 发布与运行结果

主机为 Linux x64，SDK 为 .NET 11.0.100。桌面与 OpenWrt 使用 NativeAOT 11.0.1、[StuDev.AotAnywhere 1.2.1](https://www.nuget.org/packages/StuDev.AotAnywhere/1.2.1) 和 Zig 0.17.1。UI 使用 [AwAUI 0.3.8](https://github.com/AwAUI/AwAUI/tree/9062ca023bb65551da961185d8ce5f049c9c63c0) 与 [AwAUI.Arc 0.3.4](https://github.com/AwAUI/AwA.Arc/tree/306f82c9d7e336dce378db8522bee0320fea12c0)，组件命名空间为 `AwA.Arc`。

| 平台 | 发布目标 | 已验证 | 仍需验证 |
|---|---|---|---|
| Windows | `win-x64`、`win-arm64` | UI 和服务分别产出对应架构的 PE | 真实设备、服务安装、IPC 权限、签名和升级 |
| Linux | `linux-x64`、`linux-arm64` | 两套 ELF。x64 在 Xvfb 下渲染，终止 UI 前后，同一服务进程、同一 TCP 连接继续收发，WebUI 仍可加载 | ARM64 桌面、Wayland、用户注销和开机启动 |
| macOS | `osx-x64`、`osx-arm64` | UI 和服务分别产出对应架构的 Mach-O | Intel 和 Apple Silicon 实机、launchd、签名与公证 |
| Android | `android-x64`、`android-arm64` | 两种 APK 含对应架构的 NativeAOT 共享库。x64 模拟器验证渲染、独立前台服务和 WebUI | ARM64 真机、持续运行适用的服务类型、系统回收与恢复 |
| OpenWrt | `linux-musl-x64`、`linux-musl-arm64`、`linux-musl-arm` | 三种 QEMU 全系统环境通过，ARM32 范围见下节 | 具体路由器、固件、资源余量、长期运行和包升级 |
| OpenWrt | 32 位 x86、MIPS、MIPSel | 当前工具链无法发布，见下节 | 暂不承诺本机安装 |
| Web 控制台 | `net11.0-browser` | Chromium 渲染了和桌面、Android 共用的 `.awaui` 页面 | 中文字体、鉴权、实际交互与多浏览器 |

[AotAnywhere 的目标列表](https://github.com/StuDevLabs/AotAnywhere#supported-platforms)覆盖本次六个桌面目标和三个 musl 目标。它为已有 .NET 目标提供跨系统链接能力。目标还需要对应的 ILCompiler、运行时和平台依赖。Android 走 .NET Android workload，浏览器走 WebAssembly SDK。签名、公证、安装和运行验证需另外安排。

## 2. OpenWrt 的支持边界

使用 OpenWrt **25.12.7**、内核 6.12.122、musl 1.2.5，下载官方内核和根文件系统并核对 SHA-256。用 QEMU 全系统模式启动，禁用外部网卡。由 `procd` 以 UID 65534 启动服务，程序在回环地址完成 UDP 收发、Kestrel 健康检查、带证书校验的 TLS 1.3 握手，并逐个下载、比对 45 个预压缩 Web 文件。

| 固件目标 | CPU 模型 | 原生测试程序 | 含 Web 资源 | 测试进程峰值 RSS |
|---|---|---:|---:|---:|
| [x86/64](https://downloads.openwrt.org/releases/25.12.7/targets/x86/64/) | x86-64，QEMU max | 12.13 MiB | 15.36 MiB | 34.6 MiB |
| [armsr/armv8](https://downloads.openwrt.org/releases/25.12.7/targets/armsr/armv8/) | Cortex-A53 | 12.48 MiB | 15.71 MiB | 34.0 MiB |
| [armsr/armv7](https://downloads.openwrt.org/releases/25.12.7/targets/armsr/armv7/) | Cortex-A15 | 10.99 MiB | 14.22 MiB | 29.4 MiB |

表中数据来自 **128 MiB RAM、ext4 虚拟磁盘**的单次运行。代码和资源列按文件长度计算，未计调试符号、OpenSSL、证书、配置、升级空间和文件系统压缩。RSS 读取自 `/proc/self/status` 的 `VmHWM`，包含同进程的测试客户端及缓冲区。256 MiB 的 initramfs 测试也通过。128 MiB 下 ARM64 的 initramfs 在内核解包阶段失败，换磁盘根文件系统后通过。以上数据不能当作真机内存下限或完整产品的容量预算。[微软的 .NET 11 支持表](https://github.com/dotnet/core/blob/main/release-notes/11.0/supported-os.md)列出 musl 基线，OpenWrt 和 QEMU 均不能据此宣称已获厂商支持。

### TLS 与本机依赖

- 本次 musl 默认链接产物为静态 ELF。UDP 和 HTTP 成功，创建 ECDSA 密钥时无法加载 OpenSSL，即便固件已安装相应动态库也会失败。
- 保持 `PublishAot=true`，为这三个目标添加 `-dynamic` 后，安装官方 `libopenssl3` 3.5.10-r1 即可完成 TLS 测试。ARMv7 的包管理器还装入 `libatomic1` 14.3.0-r5。发布包要显式声明运行依赖。只查看 ELF 的 `NEEDED` 列表会漏掉运行时加载的库。
- 测试使用临时自签证书、专用信任根和主机名校验。真实自托管环境仍需验证 CA、时钟、DNS、设备双向认证及吊销。

### ARM32 必须核对指令集与用户空间

**当前候选为小端 ARMv7、硬浮点 ABI、NEON 和 D32 寄存器，加载器为 `/lib/ld-musl-armhf.so.1`。** 在相同 armsr/armv7 用户空间下，Cortex-A7 模型也通过。对照实验采用 armsr 内核与 mvebu/cortexa9 硬浮点根文件系统。启用 NEON/D32 时通过，关闭两者后报非法指令。给 Zig 加 `-mcpu=cortex_a9-neon-d32` 后，运行时仍在 GC 初始化阶段使用 D17。这个结果只约束本次工具链和构建。

| 抽查的 OpenWrt 25.12.7 目标 | 官方 libc 包内的加载器 | 结论 |
|---|---|---|
| [ipq40xx/generic](https://downloads.openwrt.org/releases/25.12.7/targets/ipq40xx/generic/packages/)、[sunxi/cortexa7](https://downloads.openwrt.org/releases/25.12.7/targets/sunxi/cortexa7/packages/) | `ld-musl-armhf.so.1` | 符合硬浮点条件，待真机验证 |
| [mvebu/cortexa9](https://downloads.openwrt.org/releases/25.12.7/targets/mvebu/cortexa9/packages/) | `ld-musl-armhf.so.1` | 同一用户空间内仍需检查 CPU 的 NEON/D32 |
| [mediatek/mt7629](https://downloads.openwrt.org/releases/25.12.7/targets/mediatek/mt7629/packages/)、[bcm53xx/generic](https://downloads.openwrt.org/releases/25.12.7/targets/bcm53xx/generic/packages/)、[kirkwood/generic](https://downloads.openwrt.org/releases/25.12.7/targets/kirkwood/generic/packages/) | `ld-musl-arm.so.1` | 当前硬浮点产物 ABI 不匹配 |

识别设备时记录 `ubus call system board`、`cat /etc/openwrt_release`、`ls -l /lib/ld-musl-*`、`cat /proc/cpuinfo`、`df -h` 和 `free`。按[包架构](https://downloads.openwrt.org/releases/25.12.7/packages/)声明兼容范围。不要仅按 `uname -m` 或芯片名称选择包。

### x86 32 位、MIPS 和 MIPSel

| 尝试的 RID | .NET 11.0.100 返回结果 |
|---|---|
| `linux-musl-x86`、`linux-x86` | `NETSDK1203`，目标不支持 AOT |
| `linux-musl-mips`、`linux-musl-mipsel` | `NETSDK1083`，SDK 不识别目标 |
| `linux-musl-armel`、`linux-musl-armv6` | `NETSDK1203`，目标不支持 AOT |

截至验证日，未查到能维护这些目标的 .NET 11 NativeAOT 社区发行包。[OpenWrt SDK 安装脚本](https://github.com/ovo-liqing/dotnet-sdk-openwrt/blob/main/dotnet-sdk-installer.sh)选择已有 ARM、ARM64 或 x64 包。[Bootlin 交叉编译项目](https://github.com/czirok/dotnet-aot-xc)同样依赖已有 RID。[Linux x86 的社区讨论](https://github.com/dotnet/runtime/issues/83509)涉及 CoreCLR，[MIPS64 的移植](https://github.com/gsvm/coreclr)基于旧版 CoreCLR，架构和运行时均不符合这里的要求。

如果保持全 C# NativeAOT，优先让同网段的 NAS、小主机或其他受支持设备运行 Agent，只转发所有者批准的目标。旧路由器必须本机部署时，才考虑另写精简实现，例如使用 [Go 工具链](https://go.dev/src/internal/platform/zosarch.go)的 `linux/386`、`linux/mips`、`linux/mipsle`。这会放宽客户端技术栈约束，并增加第二套协议与安全回归工作，本次未实施。

## 3. 服务、UI 与连接的边界

- **服务端中心**采用 C# 和 ASP.NET Core 11，保留原计划中单一所有者、设备登记、信令、可关闭的自有中继。中心可用常规 .NET 运行时。NativeAOT 要求放在客户端。按[微软支持周期](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)，.NET 11 是 STS，支持至 2028-11-14。运行时安全更新后需重新编译并发布 NativeAOT 客户端。
- **Agent** 持有设备身份、连接、映射、授权与重连状态。桌面 UI 退出只断开管理会话。「关闭窗口」和「停止服务」应是两个明确操作。Windows 使用 [Windows Service](https://learn.microsoft.com/en-us/dotnet/core/extensions/windows-service) 和限制用户访问的命名管道，Linux 使用 [systemd](https://www.freedesktop.org/software/systemd/man/latest/systemd.service.html)，macOS 使用 [launchd](https://developer.apple.com/library/archive/documentation/MacOSX/Conceptual/BPSystemStartup/Chapters/CreatingLaunchdJobs.html)，Unix 侧用受权限保护的域套接字。若需要注销后继续运行，选择系统级服务并使用独立低权限身份。
- **桌面 UI 与浏览器 UI** 共享组件、主题、视图状态和管理接口定义，各自提供平台宿主与传输适配。桌面通过本机 IPC，浏览器通过同源管理 API。UI 不持有设备私钥。Web 可单独关闭，默认仅回环监听，启用时验证用户、会话、Host、Origin 和 CSRF 令牌。远程管理优先用已有安全通道。
- **Web 资源** 随本地发行包提供，浏览器执行 WASM。最小英文页面使用 Card、Badge 和 Button，原始文件 9.89 MiB，Brotli 3.23 MiB，gzip 3.97 MiB。实验只存 45 个 `.br` 文件，服务返回对应的 MIME 和 `Content-Encoding: br`。生产需处理不支持 Brotli 的客户端、缓存、中文字体与离线资源。建议 OpenWrt 将资源拆成可选包，避免每个 CPU 包重复携带。
- **Android** 使用同一个 APK 内的 Activity 与 `android:process=":agent"` 私有服务进程，跨进程接口仅供本应用使用。保留连接逻辑为纯 .NET 类库，避免引用桌面宿主。桌面和路由器可用 [ASP.NET Core NativeAOT](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/native-aot?view=aspnetcore-11.0) 的轻量 Kestrel 宿主。两个 Android RID 直接引入 `Microsoft.AspNetCore.App` 均报 `NETSDK1082`，本次改用 `HttpListener` 实验，仅暴露回环测试页和健康检查。

### Android 的实测限制

Android API 36 x64 模拟器中，默认 GLES 路径出现黑屏，使用 [AwAUI 的 `UseSoftwareRenderer()`](https://github.com/AwAUI/AwAUI/blob/9062ca023bb65551da961185d8ce5f049c9c63c0/src/Mobile/AwAUI.Android.App/AndroidAppBuilder.cs) 后正常渲染。前台 Activity 启动[私有服务进程](https://developer.android.com/guide/topics/manifest/service-element)，随后移除界面任务并结束自身进程。服务端同一条回环 TCP 连接又成功收发约 65 秒，直至测试自行结束。宿主机 Chromium 经模拟器端口转发加载 WebUI，截图与 Linux 服务提供的页面一致。

测试采用有时间上限的 [`shortService`](https://developer.android.com/develop/background-work/services/fgs/service-types)，只验证进程隔离。长期运行需要与真实用途匹配的前台服务类型、通知和启动条件。[后台超时规则](https://developer.android.com/develop/background-work/services/fgs/timeout)限制部分类型。用户强制停止、系统回收、休眠与切网均需分别验证。只有实际实现三层 VPN 时才考虑 [VpnService](https://developer.android.com/develop/connectivity/vpn)。微软将 [.NET 11 Android NativeAOT](https://learn.microsoft.com/en-us/dotnet/core/compatibility/maui/11/mobile-code-generation) 列为实验性选项，建议保留实验发布标签。

## 4. 对连接方案的影响

三个 OpenWrt 环境都得到 `QuicConnection.IsSupported == false`。微软的 [QUIC 依赖说明](https://learn.microsoft.com/en-us/dotnet/fundamentals/networking/quic/quic-overview)指出 Linux 需要额外的 MsQuic。即使补齐库，[.NET 11.0.1 的公开接口](https://github.com/dotnet/runtime/blob/v11.0.1/src/libraries/System.Net.Quic/ref/System.Net.Quic.cs)也只提供端点配置，未提供接管现有 UDP socket 或收发 [QUIC DATAGRAM](https://github.com/dotnet/runtime/issues/53533) 的公开接口。指定相同端口无法证明复用了 ICE 已验证的套接字。

建议优先验证两个真实 Agent 的端到端双向认证、映射授权和自有 TCP 中继。已可达的局域网或 IPv6 端点可先测 TCP/TLS 直连。公网 NAT 穿透继续作为独立必测项，要求传输库能延续已验证的 UDP 路径，并验证受限网络下的中继回退。设备认证失败时直接拒绝。只有完成这些测试，才决定 QUIC 的平台覆盖和 UDP 映射能力。

## 5. 复测要点

NativeAOT 服务测试项目使用以下关键设置。动态链接选项只用于本次验证过的三个 musl 目标。固定版本用于复现，正式发行应重新确认安全补丁。

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <Sdk Name="StuDev.AotAnywhere" Version="1.2.1" />
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <RuntimeFrameworkVersion>11.0.1</RuntimeFrameworkVersion>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <IsAotCompatible>true</IsAotCompatible>
    <PublishAot>true</PublishAot>
    <StripSymbols>true</StripSymbols>
    <InvariantGlobalization>true</InvariantGlobalization>
    <OptimizationPreference>Size</OptimizationPreference>
  </PropertyGroup>
  <ItemGroup Condition="'$(RuntimeIdentifier)' == 'linux-musl-x64' Or
                        '$(RuntimeIdentifier)' == 'linux-musl-arm64' Or
                        '$(RuntimeIdentifier)' == 'linux-musl-arm'">
    <LinkerArg Include="-dynamic" />
  </ItemGroup>
</Project>
```

1. 服务测试使用 `WebApplication.CreateSlimBuilder`，只监听回环地址和随机端口。分别测试 UDP 回送、HTTP 健康检查、临时证书的 TLS 1.3 握手和 `QuicConnection.IsSupported`。工程配置中的不变区域性仅用于服务探针。
2. 对每个 RID 运行 `dotnet publish -c Release -r <RID>`，检查 AOT 与裁剪警告。用 `file` 和 `readelf -l` 核对 CPU、ELF 与动态加载器。在无 OpenSSL、安装 OpenSSL、改回默认链接三种情况下重复通信检查。
3. 用对应目标的内核与根文件系统启动隔离虚拟机。通过固件包管理器安装依赖，由 `procd` 启动，确认 UID 不为 0。记录 `UDP=True`、`HTTP=OK`、`TLS=Tls13`、`QUIC=False` 和资源逐字节比对结果。本次资源共 3,383,769 字节。
4. 桌面和 Android 分别记录 UI 与服务 PID。建立 TCP 连接后结束 UI，沿原连接继续收发，重新请求健康检查并加载 WebUI。后续还要测试用户权限、重启、自启动、UI 重连、升级和回滚。
5. 真机准入应覆盖可用闪存、带负载的内存与吞吐、设备身份保护、互相认证、断网恢复和撤权。以上最小程序没有覆盖计划书中的完整 M0 验收。

### 附录 · 可直接复测的 OpenWrt 回环程序

将上面的 XML 保存为独立空目录下的 `DocProbe.csproj`，将下面的 C# 保存为同目录的 `Program.cs`。例如在构建主机运行 `dotnet publish DocProbe.csproj -c Release -r linux-musl-arm64`，将发布目录内的 `DocProbe` 复制到对应的测试设备执行。另两个 RID 见第 1 节。程序只测试回环通信，不接入任何实际内网服务。测试证书及其信任范围仅在本进程内有效。

这段精简程序在三个架构的隔离 OpenWrt 环境中都返回退出码 0，输出含 `DynamicCode=False`、`UDP=True`、`HTTP=OK`、`TLS=Tls13` 和 `QUIC=False`。QUIC 仅报告当前环境的能力，不参与成功判定。第 2 节的体积与内存数据采用另含 Web 文件回读测试的版本。

<details>
<summary>展开 Program.cs</summary>

```csharp
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

Console.WriteLine($"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture}");
Console.WriteLine($"DynamicCode={RuntimeFeature.IsDynamicCodeSupported}");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var ct = timeout.Token;

using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
{
    var message = "Awa"u8.ToArray();
    await udp.SendAsync(message, (IPEndPoint)udp.Client.LocalEndPoint!, ct);
    var received = await udp.ReceiveAsync(ct);
    if (!received.Buffer.SequenceEqual(message)) throw new IOException("UDP payload mismatch");
    Console.WriteLine("UDP=True");
}

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
await using (var app = builder.Build())
{
    app.MapGet("/health", () => Results.Text("OK"));
    await app.StartAsync(ct);
    using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
    var body = await http.GetStringAsync(app.Urls.Single() + "/health", ct);
    if (body != "OK") throw new IOException("Unexpected health response");
    Console.WriteLine("HTTP=OK");
    await app.StopAsync(ct);
}

using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
var names = new SubjectAlternativeNameBuilder();
names.AddDnsName("localhost");
request.CertificateExtensions.Add(names.Build());
var now = DateTimeOffset.UtcNow;
using var cert = request.CreateSelfSigned(now.AddHours(-1), now.AddHours(1));
var trust = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust };
trust.CustomTrustStore.Add(cert);

using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
using var outgoing = new TcpClient();
var connect = outgoing.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
using var incoming = await listener.AcceptTcpClientAsync(ct);
await connect;
using var server = new SslStream(incoming.GetStream());
using var client = new SslStream(outgoing.GetStream());
await Task.WhenAll(
    server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
    {
        ServerCertificate = cert,
        EnabledSslProtocols = SslProtocols.Tls13
    }, ct),
    client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
    {
        TargetHost = "localhost",
        EnabledSslProtocols = SslProtocols.Tls13,
        CertificateChainPolicy = trust
    }, ct));
Console.WriteLine($"TLS={client.SslProtocol}");
if (OperatingSystem.IsLinux()) Console.WriteLine($"QUIC={QuicConnection.IsSupported}");
```

</details>
