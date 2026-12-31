# Share multiple subnets and preserve client addresses

[简体中文](Subnet-routing-zh-CN.md) · [Handbook](Home.md) · [OpenWrt walkthrough](OpenWrt.md)

One gateway can share a storage subnet such as `172.24.10.0/24` and a single host on a second subnet such as `172.24.30.25`. The recipient adds **one network**. If a single web page is all you need, [share that port](Remote-access.md) instead.

| Goal | Choose on the gateway | Address to use |
| --- | --- | --- |
| Reach several hosts | Personal mode, default options | Original address or the local alias for a conflicting subnet |
| Identify each client in service logs | Advanced options → Preserve source IP | Use the displayed access address as usual |
| Carry an additional IPv4 unicast protocol | Preserve source IP → Protocol numbers | Original addresses must be usable |
| Initiate connections from the LAN | Preserve source IP → Allow LAN initiation | LAN hosts connect to the client's virtual IP |

Use **v0.2.3 or later on both endpoints**. Older peers still see compatible shares. Grants with multiple routes or new policy fields stay hidden from them. Back up your profiles before upgrading and review any saved gateway startup plans again. All addresses below are examples.

## 1. Verify the gateway

- Pair the client with a Linux or OpenWrt gateway with TUN, nftables and IPv4 forwarding enabled. Give each connecting device its own identity.
- Our gateway's LAN IP is `172.24.10.1`. The storage subnet is directly attached. The next hop for the second network is `172.24.10.2`. Test an actual service on each network from the gateway and check the target firewalls first.
- Select 1–64 non-overlapping private IPv4 prefixes per grant, each between `/16` and `/32`. A single address means `/32`. Grant only the destinations needed. A default route alone cannot qualify an address as locally reachable.

## 2. Select addresses and devices

In personal mode on the gateway, choose **共享 → 家庭内网** (Share → Home LAN), name the share, enter both destinations and select the approved devices. This grants access to hosts behind the gateway. The advanced point-to-subnet form shown below also exposes the gateway's virtual IP. Router users can [use LuCI directly](OpenWrt.md).

```text
172.24.10.0/24, 172.24.30.25/32
```

![Two address ranges, the local route picker and advanced options](images/lan-routes.png)

1. ① Separate entries with commas or newlines. You can paste a single `AllowedIPs = …` line containing just the desired private destinations. Omit tunnel administration addresses, default routes and unrelated entries. Never paste a full configuration or a key.
2. ② **从本机路由选择** lists candidates by interface and next hop. For one host, narrow the selection to its `/32`.
3. ③ Leave advanced options closed for ordinary use. Select the recipient, save, review every egress interface, next hop and peer, then start the adapter. A grant spanning more specific routes can have several rows in the plan.
4. When sharing with several devices in personal mode, each receives an independent grant. Edit or revoke one without changing the rest. Switch to advanced mode to change source, protocol or direction.

## 3. Add the network once

On the client open **我的设备 → Gateway → 查看共享** (My devices → Gateway → View shares). Add the network, then open its entry under **本机入口**. In advanced mode, find it under **服务映射 → 我的访问**.

![Look up a remote host, copy the local access IP and review the adapter](images/lan-lookup.png)

1. ① Select **查询虚拟 IP** and enter the original host address. ② Copy **使用此 IP 访问**. This is a local address calculation.
2. ③ Choose **检查并启动**, check each range and approve the system adapter prompt. See [Android VPN setup](https://mysteriousmy.github.io/AwaConnect/android.html) for phones. Start both endpoints.
3. The first subnet in this example keeps its original addresses. Only `172.24.30.25` conflicts. Its local alias is `10.230.30.25`. For a service on port `8080`, open `http://10.230.30.25:8080/` on this client. Use the address shown on your device and keep the original port.
4. Try a known service on each subnet. Verify that an excluded host is still outside this grant. After a Wi-Fi change you can stop the adapter, change just the conflicting alias and review again.

## 4. Show each client's virtual IP in logs

By default, the LAN sees the gateway's address (SNAT). For per-device logging or access rules, open **高级选项** on the gateway in advanced mode. On an existing share use **管理内网授权**.

![Preserve the source, specify IP protocol numbers and control inbound initiation](images/lan-policy.png)

1. ① Choose **保留源 IP**. The destination sees the AwaConnect virtual IP of the client. Return traffic for that IP, for example `10.90.3.2/32`, must pass back through the AwaConnect gateway.
2. When that gateway is already the target's default router, verify its route and forwarding rules. Otherwise add a static route to the router handling the replies. Set destination `10.90.3.2/32` and next hop to the directly reachable LAN IP of the AwaConnect gateway, here `172.24.10.1`. Repeat per client. The receiver's conflict alias is unrelated to this return route.
3. ② Select **标准** for common apps. ③ Under **按协议号**, for instance, `1,6,17,47` selects ICMP, TCP, UDP and GRE. The list **replaces** the standard selection. These are IP protocol numbers. HTTPS on TCP port `443` uses protocol `6`.
4. ④ By default the client initiates traffic and replies can return. Enable **允许内网主动访问** only when selected LAN hosts should initiate connections to the client. Check the client's firewall and service bindings too. This applies to every subnet in the grant.

Standard mode handles TCP, UDP, ping and related ICMP errors for recent flows. A custom list accepts 1–32 numbers. **全部** covers 1–254. ICMP type and association checks still apply. Extra protocols need the original addresses and cannot be combined with receiver aliases. This feature carries IPv4 unicast. It does not extend layer 2, route IPv6 subnets or change the default route. Protocols with embedded addresses or special bidirectional requirements still depend on application and OS support.

**Check the return path** by opening an authorized service and checking the target's logs for the expected virtual IP. There is no automatic fallback to SNAT. If requests arrive without replies, examine return routing, upstream address translation and firewalls. If you cannot change the route, choose **网关地址** manually.

## 5. Work from a terminal

Run these commands on the Linux gateway. Set `laptop_id` to the verified full device ID of the paired client. The gateway is named `Gateway` in this example.

```sh
awaconnect lan-routes
awaconnect publish-mesh --name Storage --allow "$laptop_id" --routes 172.24.10.0/24,172.24.30.25/32
awaconnect network plan Storage
awaconnect network up Storage
```

On the receiver run the following commands.

```sh
awaconnect use Gateway Storage
awaconnect network ls
awaconnect network lookup Storage 172.24.30.25
awaconnect network plan Storage
awaconnect network up Storage
```

To change the second alias only, run `awaconnect network down Storage` followed by `awaconnect network alias Storage next --subnet 172.24.30.25/32`. Review the plan again before starting. Use `auto` for automatic selection or `off` to restore the original range.

On the gateway find the full service ID for one recipient in `data.services` from `awaconnect status` and set `share_id` to that value. The next example narrows the grant to one host, preserves the source and restricts protocols. Resolve conflicts and prepare the return path first.

```sh
awaconnect update-lan --id "$share_id" --routes 172.24.30.25/32 --preserve-source --protocols 1,6,17,47
```

`update-lan` replaces the entire set of destinations and routing options for that grant. Omitted options return to their defaults. Add `--allow-inbound` only if LAN hosts should initiate traffic. A change closes that grant's sessions. Refresh the share list, add the revised share on the client and review both plans before restarting. Remove any manually added return routes when you revoke access.

## Troubleshooting

| Symptom | First check |
| --- | --- |
| New share missing | Both agent versions, selected recipient and refreshed catalog |
| Gateway refuses to start | Forwarding, TUN, nftables, explicit private routes, interfaces and next hops. Review again after a routing change |
| Only one subnet fails | Compare real address, local alias, next hop and target firewall for that range |
| Small pings work, large transfers stall | Check path MTU and related ICMP delivery. Adjust the link MTU if necessary |
| Custom protocols rejected | Preserve the source, remove alias dependencies, verify numbers and direction |
| Adapter did not return after reboot | Review and approve the new gateway plan. See [OpenWrt](OpenWrt.md) |
