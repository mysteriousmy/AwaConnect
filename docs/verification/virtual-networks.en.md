# Virtual networking and routed LANs

[简体中文](virtual-networks.md) · [Advanced mode](../wiki/Advanced-mode.md) · [NAT lab results](connectivity-lab.md)

Dual stack, discovery, bridges and exit routing have been available since v0.2.0 and require compatible peers. Subnet aliases are available starting in v0.2.2. Update the receiving service, adapter and UI together. An older gateway that already shares a LAN can remain in place. Back up first. Older builds may reject profiles containing aliases or extended network settings.

## Recover a paired device after both addresses change

If the independent pairing is still valid, try connecting first. One reachable candidate, local discovery or a configured helper may be enough. A successful mobile network change alone cannot identify the path taken.

When both sides lose every address, select the other device on each side. Open **更新连接地址 → 生成地址二维码** to generate a fresh code. Exchange the images privately, then use **导入新地址** to scan or import the other device's code. The CLI command is `awaconnect pair --peer Phone` with the actual peer name. Connect again. This preserves the pairing, permissions and expiry. Use a new invitation to add a different phone.

If both codes contain only private addresses on unrelated networks, or both NATs randomize every mapping, direct connectivity may still fail. Guest Wi‑Fi and AP isolation may prevent local discovery. Use an authorized network, a reachable fixed endpoint, a helper or a center with relay enabled. Virtual discovery requires an established channel.

## One PC and two phones

In Personal mode, use **我的设备 → 添加设备** on the PC to show an invitation. Scan with the next phone and confirm the matching code on the PC. Existing connections continue. Each of the up to 64 independent peers has its own expiry and access grants. New phones start without access to your apps. Use the device details to update an address, disconnect temporarily or unpair one phone. Older receivers may need **跨网络配对选项** and a manual reply. Back up older data before starting a new build.

Under **共享 → 虚拟组网**, select both phones. Each phone can reach the PC. To let them reach each other, enable **允许成员互访**. Only the selected devices in this group receive the additional unicast routes. Each participant still needs to bring up its adapter or system VPN. There is no extra pairing or approval between members. The same virtual addresses work with either path.

- The PC forwards traffic by default when member access is enabled. Keep it online.
- **高级选项 → 优先直连** lets the PC coordinate a temporary QUIC connection between members. This reveals connection addresses to other authorized members. Each client tries at most eight direct member connections. Traffic falls back through the PC when direct connectivity fails. Member paths do not grant catalog or app access.

Choose one command, substituting the verified device IDs.

```bash
awaconnect publish-mesh --name Family --allow "$phone1,$phone2"
awaconnect publish-mesh --name Family --allow "$phone1,$phone2" --interconnect
awaconnect publish-mesh --name Family --allow "$phone1,$phone2" --interconnect --member-direct
```

### Reach another private subnet

A Linux or OpenWrt publisher such as `192.168.10.20` can reach `192.168.5.0/24` via a dedicated private route through `192.168.10.1`. Verify forwarding, the route and access to the target before sharing. In **共享 → 家庭内网**, enter `192.168.5.0/24` and select the phone. Activate the adapter and accept the network on the phone. Use the address shown on the receiver. When the original address is free it stays `192.168.5.20`. New receivers can use [local aliases for overlapping networks](../wiki/Advanced-mode.md).

Use a /32 for one NAS. The target's firewall still applies. The gateway's own services are excluded. A default route alone is insufficient. Ambiguous routes and mismatched next hops are rejected. This grant is separate from inter-member access.

### Share several private prefixes

Upgrade both peers to v0.2.3 for multiple subnets in one IP session. Use the gateway address by default, or make the client's virtual IP routable on the return path. Choose extra protocols only with original destinations and native sources. Inbound initiation needs its own approval. See [the subnet guide](../wiki/Subnet-routing.md).

The [isolated Linux test](../../tests/AwaConnect.Lab/MultiSubnet.cs) verifies split gateway routes, individual aliases, SNAT and preserved source at the destination, return routing, selective protocol delivery, fragmentation and path MTU feedback. A separate compatibility test uses a v0.2.2 peer. An Android 16 x86_64 emulator installed three routes in one VPN, including an alias and a single host. Ping succeeded for all three destinations in direct-only and relay-only modes. A neighboring host stayed unreachable. Withdrawing the share removed the routes. One early catalog request failed during setup and the next fresh run succeeded at the first attempt. A Windows 10 x64 VM (19045) running the local cross-build also reached all three hosts over direct QUIC using one Wintun adapter. We blocked the guest's independent path to the test LAN first. The adjacent host stayed unreachable. Revoking the grant removed all three routes and the active adapter. PowerShell captured the JSON result of `start` while the agent remained active. The table below covers the earlier single-subnet feature. [Detailed test record](0.2.3.md).

Additional Linux tests used 13 prefixes covering 44 routes to 44 addresses on one test host. TCP checks passed for every address with SNAT and with the client's virtual IP preserved. Two simultaneous clients had distinct source IPs. Removing one left the other connected to all 44 addresses. GRE test datagrams passed with `1,6,17,47` and were denied by the standard policy. Unsolicited inbound packets remained blocked. An Android 17 x86_64 emulator using 16 KiB pages also passed the three-route direct VPN and withdrawal tests.

Six OpenWrt 25.12.7 VMs (x86_64, i386, ARM64, ARMv7, MIPS and MIPSel) upgraded the released v0.2.2 agent, Web and LuCI packages together to test-signed v0.2.3 packages. The device IDs, startup choices and existing mappings survived. Direct and relayed TCP and UDP worked before and after the upgrade. All six tested the LuCI backend and stale next-hop approvals. The x86_64 VM also exercised gateway forwarding over TUN. The standard VM check uses two package revisions of one version.

## Pick the smallest grant

Personal mode keeps the existing steps. For Moonlight, share the app and leave the virtual adapter off. In advanced mode, open the family or two-device network form and expand **高级选项**. Verify the peer, addresses and routes on each device before starting. Older peers can still discover ordinary apps and default IPv4 offers.

| Profile | CLI | Scope |
| --- | --- | --- |
| IPv4 | `--kind classic` (default) | Ordinary virtual IP or a private network. Only this profile allows `--subnet` |
| Dual stack | `--kind dual` | Adds one IPv6 host route per authorized edge |
| Discovery | `--kind discovery` | Dual stack with selected UDP broadcasts and multicast groups |
| Isolated bridge | `--kind bridge` | Two Linux or OpenWrt peers, a private TAP and a dedicated /28 bridge per side |
| Internet exit | `--kind exit` | Public IPv4 through a Linux or OpenWrt gateway, consumed on Android or by a selected Linux account |

The MTU defaults to 1420 and accepts 1280 through 1500. One shared adapter uses the smallest requested MTU. Every edge retains its own approved limit. Dual stack supports TCP, UDP and ICMP echo. IP fragments, IPv4 options, IPv6 extension headers and router advertisements are excluded.

## Publish and review

Use verified full device IDs. These examples are alternatives. Before elevating any adapter command, inspect the full plan, including all additional edges, local socket, PID, device IDs and arguments. Only launch the trusted local helper. Do not execute command text received from a peer.

```bash
awaconnect publish-network --peer "$peer" --name Desk --kind dual --mtu 1380
awaconnect publish-mesh --allow "$peer,$second" --name Game --kind discovery
awaconnect network-plan --id "$route"
```

Each [ULA address](https://www.rfc-editor.org/rfc/rfc4193.html) is derived from the device fingerprint and virtual IPv4 address. Use `local6` and `remote6` in the plan or copy addresses from the network details. Each IPv6 peer route is a single `/128`. No physical IPv6 subnet is shared.

Choose the virtual adapter inside the application or bind to its address. An application confined to a physical interface may still require manual IP entry. A node only sends discovery to its own authorized discovery peers. It never rebroadcasts on another peer's behalf.

On a two-device discovery link, copy **网段广播地址** from the share details. For instance, `10.220.0.5` and `10.220.0.6` use `10.220.0.7` for broadcast. The adapter checks the entire `/30` for conflicting routes before startup. Multi-peer networks use individual host routes and have no common directed broadcast address.

- IPv4 supports limited broadcast, directed broadcast on a two-device link, mDNS on `224.0.0.251` port 5353 and administratively scoped `239.0.0.0/8`.
- IPv6 supports mDNS on `ff02::fb` port 5353, SSDP on `ff02::c` port 1900 and transient link-local groups in `ff12::/16`. The source must be the authorized virtual address.
- Discovery uses UDP source and destination ports of 1024 or higher, with a burst of 32 frames and a refill rate of 64 per second. Ordinary unicast and app mappings do not consume that allowance.

## Attach virtual machines

```bash
awaconnect publish-network --peer "$peer" --name Lab --kind bridge --host 10.213.4.1
```

Both ends need Linux bridge support, TAP and full iproute2. Pick an unused /28 in `10.0.0.0/8` and its first usable address. Start both adapters. The bridge name on each host is `awb` followed by the first 12 characters of its local route ID. Only the new TAP is attached automatically. Use your VM manager to attach a dedicated virtual NIC and configure its static IP and MAC. Keep physical interfaces separate.

| Example | Publisher | Client |
| --- | --- | --- |
| Host | `10.213.4.1` | `10.213.4.2` |
| VM range | `10.213.4.3` through `10.213.4.7` | `10.213.4.8` through `10.213.4.14` |
| Example VM | `10.213.4.3/28` | `10.213.4.8/28` |
| Required MAC for that example | `02:ac:0a:d5:04:03` | `02:ac:0a:d5:04:08` |

The MAC is `02:ac` followed by the four IPv4 bytes in hexadecimal. The bridge admits address-bound ARP, scoped IPv4 unicast and discovery. VLAN, STP, DHCP, IPv6 and arbitrary Ethernet frames are excluded. Detach the VM NICs before stopping.

## Use a public IPv4 exit

```bash
awaconnect publish-network --peer "$peer" --name HomeExit --kind exit
```

Use a trusted Linux or OpenWrt gateway with TUN, nftables, full iproute2, a single main default route and IPv4 forwarding already enabled. The gateway installs scoped forwarding and source NAT, and blocks access to the gateway itself through the exit grant. Existing firewall rules may restrict it further. The application does not enable forwarding globally.

Approve the gateway first, then add and explicitly start the exit on the client. An authenticated channel must be ready before traffic switches. Disconnecting releases the exit. Traffic can resume over the ordinary network. There is no kill switch.

- **Android** uses the [system VPN](https://developer.android.com/reference/android/net/VpnService.Builder) and may replace another VPN. AwaConnect itself, IPv6 and [excluded IPv4 destinations](../../src/Core/src/mesh/exit-exclusions.txt) remain outside. DNS settings stay unchanged and the operating system selects the resolver path.
- **Linux** routes public IPv4 for one non-root UID different from the agent UID. When the desktop runs as the agent user, choose a separate account for the intended app. Append `--exit-uid 1001` to the reviewed local `adapter` argument array, replacing 1001 with that account's UID. Specific routes take precedence. Priorities 32500 and 32501 must be free. The main default route stays intact.
- **OpenWrt** can publish the exit from the device web console. Check the role, MTU and digest using `awa-network show` before `awa-network up`. LuCI reports the adapter status. Changes to the profile or MTU invalidate the previous startup approval.

The exit operator can see destination addresses and unencrypted content. Other sites see the gateway's public address. Only grant access to trusted devices and keep application encryption enabled. Use the Disconnect control or `awaconnect network-down --id "$route"`. An abrupt kill may leave bridge, firewall or policy entries for the administrator to inspect.

## Verification scope

### Overlapping LANs on Windows and Android

On 2026-12-30 we ran local source builds on an isolated network. The Linux gateway and each receiver used the same LAN prefix, `10.0.2.0/24`. Services behind the gateway simulated three hosts and returned distinct labels, `HOME15`, `HOME16` and `HOME20`. A local service on the receiver returned `LOCAL`. All four listened on TCP and UDP port `18888`. We checked each reply against the expected host and request.

| Receiver | Local and remote access | Additional checks |
| --- | --- | --- |
| Windows 10 x64, 19045.7058 | `10.0.2.15` returned `LOCAL` while `10.230.2.15` returned `HOME15` | Wintun worked over a direct connection and the HTTP/2 relay. Switching to `10.231.2.0/24` in the desktop app preserved access to all three hosts |
| Updated Windows 7 SP1 x64, 7601 | The same addresses and port returned the expected labels | Wintun started, reconnected after a manual stop and removed the route on withdrawal |
| Android 16, API 36, x86_64 emulator | `10.0.2.16` returned `LOCAL` while `10.230.2.16` returned `HOME16` | A separate app tested TCP and UDP after system VPN consent. Restarting the VPN retained the prefix. Withdrawal removed the route and blocked remote access while the local service kept working |

All three receivers passed TCP, UDP and ping to `10.230.2.15`, `.16` and `.20`. Android used the system shell for ping. On both Windows guests, we checked route removal and local access after stopping the adapter and after withdrawing the grant. These tests cover virtualized receivers only. They do not measure public NAT traversal or physical ARM64 devices.

**Unpatched Windows 7 SP1** previously crashed during Wintun startup. The client now checks [system DLL loader support](https://learn.microsoft.com/en-us/windows/win32/api/libloaderapi/nf-libloaderapi-loadlibraryexw) before asking for elevation. If support is missing, the desktop shows an update prompt. `awaconnect network plan HomeLAN --json` still returns the plan with `data.requiresWindowsUpdate` set to `true`. `network up` returns `windows_update_required` without adding a route. The test guest passed after installing [KB4490628 and KB4474419](https://support.microsoft.com/en-us/servicing/os/windows/2020/09/2019-sha-2-code-signing-support-requirement-for-windows-and-wsus) and rebooting. Other images may have different patch and driver requirements.

### Linux lab and physical device coverage

A Linux x64 VM without external network interfaces ran the local NativeAOT agent using real TUN/TAP devices in isolated network namespaces. The multi-device and routed subnet cases also ran in isolated Linux x64 network namespaces. The web console was checked at desktop and phone widths. The new adapters have not been exercised on physical Android, Windows, macOS or OpenWrt devices. The [NAT experiments](connectivity-lab.md) measured app forwarding separately.

| Case | Observed behavior |
| --- | --- |
| `IndependentHousehold` | Both phones reach the same PC. A separate grant between them can be revoked without disturbing the PC connections |
| `ForwardMembers` and `DirectMembers` | Both address families work. The unrelated guest remains isolated. Blocking the direct path restores forwarding through the PC using the same virtual IPs |
| `RoutedLan` | Verified two addresses and TCP echo on the remote subnet. A default route alone and an unexpected next hop were blocked |
| `SubnetAliases` | Both LANs used `192.168.1.0/24`. Local and remote `.20:8080` remained distinct. TCP, UDP and ping passed to both remote hosts. Occupied prefixes were skipped, restart kept the choice, a modified adapter plan failed and withdrawal preserved local access |
| `IndependentAliases` | Two independent pairs reached one NAS at once. The overlapping receiver used an alias, the other used the real IP and stayed connected after the first stopped |
| `TwoGateways` | Two gateways both shared `192.168.77.20/32`. One receiving adapter routed to both using distinct IPs, including a v0.2.1 gateway over relay. Pausing kept the address reserved. After withdrawing one grant the other still worked. CLI rejected an out-of-range lookup |
| `DualRoutes` | IPv4 and IPv6 echo, IPv6 TCP and UDP worked directly at MTU 1280 and via relay at 1500. Conflicts, out-of-range values and modified launch arguments were rejected |
| `ScopedDiscovery` | Two authorized peers in a four-node group received announcements. The unicast-only peer received none. No forwarding between peers occurred. Revoking a peer left other links usable |
| `DirectedBroadcast` | The two-device broadcast went to the virtual interface. A route conflict prevented startup. Stopping removed the route |
| `BridgeGuests` | Two isolated guests exchanged ARP, IPv4 echo and broadcast. Stopping removed both bridges |
| `ExitPolicy` | TCP and UDP from the selected account used the exit. Other users and LAN routes stayed local. Revocation restored routing and removed the added firewall rules |
| `LegacyCatalog` | A v0.1.2 peer saw only the compatible ordinary network and successfully used it |

In an isolated Linux guest, follow the [build guide](../build.md) and run `scripts/verify.sh mesh` as an ordinary user. It runs all listed cases except `ExitPolicy` and `LegacyCatalog`. For those two, prepare a legacy agent and map an additional unused non-root UID and GID in the guest's user namespace. For example, with ID 1001, run `scripts/lab virtual_links --exit-uid 1001 --legacy /path/to/v0.1.2/awaconnect` in that isolated environment. Keep production machines and saved identities out of this lab.
