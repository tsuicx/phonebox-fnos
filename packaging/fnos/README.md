# PhoneBox for 飞牛 fnOS (.fpk)

把 [PhoneBox](https://github.com/ersinkoc/phonebox) 的 Linux 代理封装成飞牛应用中心的 `.fpk`：一台闲置安卓手机变成 NAS 的状态面板。

- **不是官方包**。上游只发 Windows / Linux / macOS 桌面版和 Android APK，这里把**本仓库源码**发布成 `linux-x64` / `linux-arm64` 代理打进包里，外加一个几十行的密码反代。本地改动（未提交的也算）直接进包，不用先发 release。
- **包内不含手机 App**。手机端仍从[上游 release](https://github.com/ersinkoc/phonebox/releases/latest) 装 `PhoneBox-<版本>.apk`。
- MIT 协议，保留上游版权与 `THIRD-PARTY-NOTICES.txt`。

## 为什么需要一个反代

上游的设置页只监听 `127.0.0.1:8765`，并且拒绝 `Host` 不是 `127.0.0.1`/`localhost` 的请求（`agent/PhoneBox.Agent/RequestGate.cs`）。在 PC 上这是对的，在 NAS 上就成了死路：打开的浏览器在另一台机器上，永远到不了 NAS 的回环地址。

所以包里多了 `phonebox-proxy`：监听 `:8790`，校验密码后转发到 `127.0.0.1:8765`，顺便把 `Host`/`Origin` 改写成 agent 期望的值、剥掉 `X-Frame-Options`（否则飞牛桌面没法用 iframe 承载它）。

```
浏览器/NAS 桌面 ──http:8790(密码)──▶ phonebox-proxy ──http:127.0.0.1:8765──▶ PhoneBoxAgent
手机 PhoneBox App ──https:8766(配对密钥)──────────────────────────────────▶ PhoneBoxAgent
```

## 安装

1. 应用中心 → **手动安装** → 选 fpk。**x86 选 `-x86`，ARM 设备选 `-arm`**（包内是架构相关的 .NET 二进制，不能混用）。
2. 安装后在飞牛桌面会出现 **PhoneBox** 图标，点开就是设置页。
3. 默认密码 **`phonebox`**，用户名随便填。

第一次点开如果显示「PhoneBox 没有在运行」，等两秒刷新——agent 起来要 1~2 秒，反代先响应了。

### 改密码

```sh
# /vol1/@appdata/phonebox/proxy-password（改成不含空格的一行）
# 然后应用中心停止 → 启动
```
密码是**唯一**的屏障，原因见下面的安全一节。

### 配对手机

1. 手机上装 `PhoneBox-<版本>.apk`（上游 release），和 NAS 在同一局域网，或者都在 Tailscale 里。
2. 设置页 → **General › Wi-Fi & Tailscale** → 打开 *Let the phone connect without the USB cable* → **Save**。
3. 顶部 **Restart to apply**（或在应用中心停止/启动），页面重新加载后那一行会写 *Listening on port 8766*。
4. **Pair a phone over Wi-Fi** → 扫码 → 手机上确认校验码。

USB 直连不使用：那需要 `adb` 和设备节点，NAS 上没有意义。

## 端口

| 端口 | 用途 | 对外 |
|---|---|---|
| 8790 | 设置页（带密码，反代） | 局域网 |
| 8766 | 手机 App（HTTPS，配对密钥 + 证书固定） | 局域网 |
| 8765 | 设置服务本体 | **仅 127.0.0.1** |

⚠️ 不要把 8766 映射到公网，也不要在 8790 前面再套一层无认证的反代。外网用 Tailscale。

## 在 NAS 上能用什么

能用：CPU / 内存 / 磁盘 / 网络 / 进程、ping、天气、日历、电台、MQTT、Home Assistant、Webhook、规则、自定义 HTML、面板编辑器、**Docker 容器**（列表 / 状态 / CPU 内存，可选启停；需要飞牛装了 Docker 应用）。

用不了（依赖桌面会话或 PC 上的工具）：现在播放 / 音量 / 按键 / 触控板 / OBS、GitHub 控件（缺 `gh`）、Claude Code / Codex 会话与配额、Steam、Discord。有些控件会显示为空，属于预期。

自更新已关闭（`updates.auto=false`）：升级走应用中心重装新版本 fpk，设置和配对都在数据目录里，不会丢。

### Docker 控件报 `permission denied ... docker.sock`

`/var/run/docker.sock` 是 `root:docker` 0660，而应用以专用用户 `phonebox` 运行，默认不在 `docker` 组里，`docker ps` 就连不上守护进程。包里的 `config/privilege` 已经声明了 `"join-groups": ["docker"]`，飞牛在安装时会把 `phonebox` 加进该组，新装的包应该开箱可用。

已经装过旧包的 NAS 需要装带这一项的版本（同版本号会被拒：先卸载，或 `PHONEBOX_VERSION=0.11.2` 抬版本）。不想重装也可以手动补一次，然后应用中心 **停止 → 启动**：

```sh
sudo usermod -aG docker phonebox
```

`phonebox` 是飞牛为这个应用建的包用户，不需要也不该给它登录 shell。装完还报错的话看 `@appdata/phonebox/phonebox.log` 里的 `warning: ... not in the docker group` 那行，确认 `id -nG phonebox` 里有 `docker`。

## 数据与卸载

| 内容 | 路径 |
|---|---|
| 设置、配对密钥、证书 | `/vol<n>/@appconf/phonebox/PhoneBox/` |
| 日志、反代密码 | `/vol<n>/@appdata/phonebox/` |
| 程序本体 | `/vol<n>/@appcenter/phonebox/` |

卸载默认保留数据；要清干净就卸载时勾选删除数据，或手动删上面两个目录。

## 重新打包

```sh
packaging/fnos/build.sh              # 两个架构，未签名
packaging/fnos/build.sh x86          # 只出 x86（arm 同理）
packaging/fnos/build.sh --sign       # 需要先 fnpack cert import
PHONEBOX_VERSION=0.11.1 ./build.sh   # 指定包版本（默认取 PhoneBox.Agent.csproj 的 <Version>）
```

脚本从 `agent/PhoneBox.Agent` 源码 `dotnet publish`（self-contained、单文件）出 `linux-x64` 与 `linux-arm64`，用 Go 静态编译反代（`CGO_ENABLED=0`），最后 `fnpack build --nosign`，产物在 `packaging/fnos/dist/`。首次运行会下载 fnpack，需要 `.NET 10 SDK` 与 `go`。

⚠️ 已装过同版本 fpk 的 NAS 上重装会被拒（版本相同）：先卸载或把包版本往上抬一点（`PHONEBOX_VERSION=0.11.1`）。

上架飞牛应用中心需要开发者签名（`fnpack cert import` + `--sign`）和人工审核，目前是邀请制；社区分发直接发未签名包即可。

## 安全

设置页里能配**命令控件**和快捷键，等于 NAS 上的任意命令执行。这带来两个硬约束：

1. 8790 的密码必须改掉默认值，且只在内网可达；
2. 不要为了「方便」把 8765 暴露出去，也不要把反代密码写进书签共享给别人。

应用以 `run-as: package` 的专用用户 `phonebox` 运行（不是 root），命令控件也以这个用户执行。

唯一的例外是 `join-groups: ["docker"]`：`docker` 组等于 root 等价权限（能在宿主上起 `--privileged` 容器、挂 `/`），这是 Docker 控件必须付的代价，也让「不以 root 运行」的隔离在这里打了折扣。设置页本来就能配命令控件，所以整体威胁模型没有变差；如果不想要这个权限，把 `config/privilege` 里的 `join-groups` 删掉重新打包即可，Docker 控件会显示 `permission denied`，其他功能不受影响。
