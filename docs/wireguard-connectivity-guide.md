# WireGuard 本地与云服务器联通配置

适用于一台 Windows 同屏电脑和一台你能管理的 Ubuntu 云服务器。配置完成后，云服务器可经 WireGuard 访问桌面 API。本手册用示例地址演示，实施前请确认所选网段与两端已有的局域网、云 VPC 和第三方 VPN 网段均无重叠。

桌面端可从「API 管理 → 服务 → WireGuard 私网连接」打开配置向导。下文也可用于手动配置与排查。

## 1. 明确地址和端口

| 项目 | 示例值 | 用途 |
| --- | --- | --- |
| 自有云服务器公网地址 | `vps.example.com` | 换成你的云服务器公网 IPv4 或指向它的域名 |
| 云服务器 WireGuard 地址 | `10.77.0.1/30` | 云端访问桌面 API 时使用的隧道源地址 |
| Windows WireGuard 地址 | `10.77.0.2/30` | 桌面 API 的监听地址 |
| WireGuard 外部端口 | `UDP 51820` | Windows 向云服务器发起连接 |
| 桌面 API 端口 | `TCP 8765` 或 `TCP 8766` | `8765` 用于隧道内 HTTP 连通测试，`8766` 用于隧道内 HTTPS |

整条链路为 `云服务器 10.77.0.1 → WireGuard → Windows 10.77.0.2 → 同屏控制台 API`。Windows 主动连接云服务器，云安全组放行 WireGuard 的 UDP 端口即可建立隧道。两台机器是隧道端点，云端调用 API 时直接访问 Windows 的 VPN 地址。 [WireGuard 快速入门](https://www.wireguard.com/quickstart/)

## 2. 安装 WireGuard 并准备 Windows 公钥

1. 在 Windows 下载并安装官方客户端。
2. 打开 WireGuard，选择「添加空隧道」，命名为 `wg-mirror`。客户端会生成密钥对。
3. 复制窗口显示的 **Windows 公钥**，稍后录入云服务器。保留编辑器里已经生成的 `PrivateKey`。两端只交换公钥，各自的私钥保存在本机。 [WireGuard 官方下载](https://www.wireguard.com/install/) · [Windows 客户端文档](https://git.zx2c4.com/wireguard-windows/about/docs/enterprise.md)

在 Ubuntu 云服务器上执行以下命令。需要能登录服务器、使用 `sudo`，并能管理该服务器的云安全组。

```bash
sudo apt update
sudo apt install wireguard
sudo install -d -m 700 /etc/wireguard
```

## 3. 配置云服务器

在 Ubuntu 的 Bash 中执行以下命令，按提示粘贴 **Windows 公钥**。命令在云端生成私钥并写入 `/etc/wireguard/wg-mirror.conf`，最后只显示**云服务器公钥**。已有同名配置时会拒绝覆盖。 [WireGuard 密钥生成](https://www.wireguard.com/quickstart/) · [wg-quick 配置说明](https://git.zx2c4.com/wireguard-tools/about/src/man/wg-quick.8)

```bash
read -r -p '输入 Windows 公钥: ' windows_public_key
if [[ "$windows_public_key" =~ ^[A-Za-z0-9+/]{43}=$ ]]
then
    sudo sh -c '
        set -euC
        umask 077
        server_private_key=$(wg genkey)
        cat > /etc/wireguard/wg-mirror.conf <<CONFIG
[Interface]
Address = 10.77.0.1/30
ListenPort = 51820
PrivateKey = $server_private_key

[Peer]
PublicKey = $1
AllowedIPs = 10.77.0.2/32
CONFIG
        printf "%s\n" "$server_private_key" | wg pubkey
    ' sh "$windows_public_key"
else
    printf '%s\n' 'Windows 公钥格式不正确。' >&2
fi
unset windows_public_key
```

在自有云服务器的安全组新增 `UDP 51820` 入站规则。若按来源公网 IP 放行，用 Windows 访问自有云时的**实际公网出口地址**。第三方 VPN 打开后，这个出口可能变化。在已启用 UFW 的服务器上同步放行。以下 `198.51.100.20` 是示例，请换成实际出口地址。

```bash
sudo ufw allow from 198.51.100.20 to any port 51820 proto udp
```

启动 WireGuard，并设置为随云服务器开机启动。

```bash
sudo systemctl enable --now wg-quick@wg-mirror
sudo wg show wg-mirror
```

服务启动时尚未显示握手是正常的。Windows 激活隧道后再检查。修改配置文件后，用 `sudo systemctl restart wg-quick@wg-mirror` 重新加载接口和路由。 [Ubuntu WireGuard 运维](https://ubuntu.com/server/docs/how-to/wireguard-vpn/common-tasks/)

## 4. 完成 Windows 隧道配置

回到 Windows 的空隧道编辑器，在已有 `[Interface]` 段保留原 `PrivateKey`，补上 `Address`。将 `[Peer]` 中两个占位值替换为上一步获得的**云服务器公钥**和你的**自有云服务器公网地址**。保存后点「激活」。

```ini
[Interface]
PrivateKey = <Windows 已生成的私钥>
Address = 10.77.0.2/30

[Peer]
PublicKey = <云服务器公钥>
AllowedIPs = 10.77.0.1/32
Endpoint = vps.example.com:51820
PersistentKeepalive = 25
```

两端 `AllowedIPs` 都指向对端的单个 VPN 地址。Windows 把发往 `10.77.0.1` 的流量交给该隧道，现有互联网和设备局域网流量按原路由处理。保活包用于维持 Windows 所在网络的 NAT 映射。 [WireGuard 配置参数](https://git.zx2c4.com/wireguard-tools/about/src/man/wg.8) · [Windows 路由行为](https://git.zx2c4.com/wireguard-windows/about/docs/netquirk.md)

回到云服务器检查：

```bash
sudo wg show wg-mirror
ip route get 10.77.0.2
```

`latest handshake` 应显示最近握手时间。路由输出应包含 `dev wg-mirror` 和 `src 10.77.0.1`。如果平时会同时开第三方 VPN，保持它已连接，再重复检查握手、路由和下节的 API 测试。

## 5. 验证桌面 API

在 Windows 打开同屏控制台，进入「API 管理 → 服务」，开启服务，监听地址设为 `10.77.0.2`，启用 HTTP `8765`。「受信代理 IP」和「公网 HTTPS 地址」留空。

使用管理员 PowerShell 创建一条按源地址和目标地址限定的入站规则。如果已有允许任意来源访问这个 API 端口的规则，一并检查其放行范围。 [Windows 防火墙规则](https://learn.microsoft.com/powershell/module/netsecurity/new-netfirewallrule)

```powershell
New-NetFirewallRule -Name 'MirrorApi-WireGuard-HTTP' -DisplayName '同屏 API WireGuard HTTP' `
  -Direction Inbound -Action Allow -Protocol TCP -LocalAddress 10.77.0.2 `
  -LocalPort 8765 -RemoteAddress 10.77.0.1
```

从云服务器发起请求：

```bash
curl --noproxy '*' -i --connect-timeout 5 \
  'http://10.77.0.2:8765/api/v3/health'
```

无 API Key 时，返回 `401 UNAUTHORIZED` 即说明 VPN 路由、Windows 防火墙和桌面 API 都已连通。测试阶段用该请求即可，无需通过 HTTP 发送 API Key。 [同屏控制台 OpenAPI](/C:/Users/Administrator/Desktop/IMS/android-mirroring/openapi.json:6)

## 6. 启用 HTTPS 并核对请求日志

1. 在桌面端保持监听 `10.77.0.2`，打开 HTTPS `8766`，在「HTTPS 证书」中把「访问主机」设为 `10.77.0.2`。使用「生成证书」时将该 IP 填入证书，或导入包含该 IP 的服务端 PFX。证书的主题备用名称（SAN）必须匹配客户端实际使用的地址。如果用域名，证书 SAN 与 HTTPS URL 都改用同一个域名，并让云服务器把该域名解析到 `10.77.0.2`。 [同屏控制台证书实现](/C:/Users/Administrator/Desktop/IMS/android-mirroring/src/AndroidMirroring.Desktop/Api/ApiCertificates.cs:126)
2. 在 Windows 为 `TCP 8766` 添加与上一节同范围的规则，规则名称改为 `MirrorApi-WireGuard-HTTPS`。连通后关闭测试用 HTTP `8765`，并移除测试规则。
3. 在桌面端创建云服务器专用 API Key，勾选「仅允许 HTTPS」，授予「检查服务状态」和「查询设备」权限，再按需要配置设备范围和 APK 接口权限。
4. 使用内置生成的自签名证书时，在同一 Windows 用户下通过 `certmgr.msc` 从「个人 → 证书」导出所选**公有证书**（DER 格式 `.cer`），通过已信任的 SSH 连接将它传到云服务器。由内部 CA 签发时，云服务器使用该 CA 的 PEM 信任文件。如果云服务器已经信任签发链，可省略 `--cacert`。 [Windows 公有证书导出](https://learn.microsoft.com/powershell/module/pki/export-certificate) · [curl 证书校验](https://curl.se/docs/manpage.html#--cacert)

在云端转换从 Windows 导出的 DER 证书：

```bash
openssl x509 -inform DER -in mirror-api.cer -out mirror-api.pem
```

在云端使用 Bash 测试。命令从终端读取 API Key，并通过管道传给 curl，避免把密钥写进命令历史和进程参数。

```bash
read -rs -p '输入云端专用 API Key: ' mirror_api_key
printf '\n'
printf 'header = "Authorization: Bearer %s"\n' "$mirror_api_key" |
  curl --config - --noproxy '*' --cacert ./mirror-api.pem --connect-timeout 5 -i \
    'https://10.77.0.2:8766/api/v3/health'
unset mirror_api_key
```

HTTPS 请求返回 `200` 后，再请求 `/api/v3/devices` 验证授权。用响应头 `X-Request-Id` 到「API 管理 → 请求日志」查找对应请求。直连时来源应为 `10.77.0.1`。 [同屏控制台 OpenAPI](/C:/Users/Administrator/Desktop/IMS/android-mirroring/openapi.json:6)

## 7. 联通排查和恢复

| 现象 | 排查顺序 |
| --- | --- |
| 向导提示 Windows 端配置冲突 | 按向导列出的字段比对运行配置与草稿。若云服务器公钥不同，先用 Ubuntu 上正在运行的隧道公钥核对。若需要更换配置，关闭向导，在「服务 → WireGuard 私网连接 → 隧道管理」停止项目隧道，再打开向导应用并检测 |
| 没有握手记录 | 确认 Windows 已激活，核对两端公钥、云端 Endpoint、安全组和主机防火墙的 UDP `51820`。在仅启用项目 WireGuard 时先验收，再打开第三方 VPN 对比 |
| 有握手，API 超时 | 检查云端到 `10.77.0.2` 的路由、Windows 防火墙的远端地址和 API 的监听地址 |
| 有握手，API 连接被拒绝 | 确认同屏控制台运行、API 已启用，并检查端口是否与 HTTP 或 HTTPS 的实际配置一致 |
| HTTP 返回 `401` | TCP 和 HTTP 已经到达桌面 API，继续验证 HTTPS、密钥和权限 |
| HTTPS 证书校验失败 | 核对证书有效期、IP 或域名的 SAN，以及云端使用的证书或 CA 文件 |
| 启用第三方 VPN 后失败 | 在 Windows 用 `Find-NetRoute -RemoteIPAddress <自有云公网IPv4>` 查看云公网地址的路由，检查第三方 VPN 的分流策略和 UDP 放行，核对是否出现网段重叠或源地址变化 |
| 云服务器重启后无连接 | 检查 `systemctl status wg-quick@wg-mirror`。确认 Windows 隧道已激活，再启动同屏控制台 |
| API 已联通，回调未收到 | 入站请求和结果回调是两条链路。纯私网可由云端轮询 `GET /api/v3/apk-install-tasks/{taskId}`。当前回调接收地址要求可公开解析的 HTTPS `443` |

第三步的「复制云端检查命令」可在 Ubuntu 读取当前生效的接口、监听端口、公钥、Peer 路由和握手记录。若应用正确配置后仍未握手，可在云端运行 `sudo timeout 15s tcpdump -ni any udp port 51820`，同时在 Windows 点击「检测握手」。云端收不到 UDP 包时，检查 Windows 的公网入口、VPN 路由和云安全组。收到 UDP 包但没有握手时，核对 Ubuntu 防火墙、WireGuard 的监听端口和双方的公钥。 [Ubuntu WireGuard 故障排查](https://ubuntu.com/server/docs/how-to/wireguard-vpn/troubleshooting/)

暂停联通时，可以在 Windows 停用 `wg-mirror`，在云端执行 `sudo systemctl disable --now wg-quick@wg-mirror`。再按需删除为此次配置新增的 Windows 入站规则和云安全组规则。 [Ubuntu WireGuard 运维](https://ubuntu.com/server/docs/how-to/wireguard-vpn/common-tasks/) · [同屏控制台回调协议](/C:/Users/Administrator/Desktop/IMS/android-mirroring/openapi.json:6)

## 外部调用方接入

完成以上直连后，如果还要让外部调用方访问，可在**自有云服务器**部署 Nginx 和公网 HTTPS 证书。公网域名指向自有云，由 Nginx 经 WireGuard 转发到桌面 API。桌面端「受信代理 IP」填写 Nginx 实际使用的 VPN 源地址，通常是 `10.77.0.1`。Nginx 覆盖 `X-Forwarded-For` 和 `X-Forwarded-Proto`，只传单个真实 IP 和协议。开放 APK 上传时，按桌面端的单文件上限设置代理请求体限制，并给 multipart 表单留余量。 [Nginx 代理模块](https://nginx.org/en/docs/http/ngx_http_proxy_module.html) · [请求体上限](https://nginx.org/en/docs/http/ngx_http_core_module.html#client_max_body_size)
