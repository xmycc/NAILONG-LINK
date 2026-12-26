# NAILONG LINK

专为 **Windows 11（RTX 5060 Laptop + Intel 核显）** 与 **HUAWEI MatePad Pro MRR-W29（2560×1600@60Hz / 骁龙 870 / HarmonyOS 4.2）** 定制的纯无线、超低延迟、高画质扩展副屏软件。

---

## 📦 成品文件位置

| 端 | 路径 | 说明 |
| :--- | :--- | :--- |
| **Windows 主机端** | `dist/pc/NailongLink.Host.exe` | 桌面控制面板 + 系统托盘常驻（含 `NailongCore.dll` 与辅助脚本） |
| **HarmonyOS 平板端** | `dist/android/NAILONG-LINK.apk` | 已签名原生 APK，无 GMS/Google 服务依赖，完整兼容 HarmonyOS 4.2 |

---

## 🚀 快速开始（3 步）

### 第 1 步：安装平板端 APK
- **方式 A（直接传文件安装）**：将 `dist/android/NAILONG-LINK.apk` 发送到 MatePad Pro，在文件管理中点击安装（HarmonyOS 4.2 提示纯净模式时允许“外部来源应用”即可）。
- **方式 B（ADB 安装）**：
  ```powershell
  .\.toolchain\android-sdk\platform-tools\adb.exe install -r dist\android\NAILONG-LINK.apk
  ```

### 第 2 步：首次配置 Windows 主机端
运行 `dist/pc/NailongLink.Host.exe`：
1. **虚拟显示器（强烈推荐）**：进入左侧「虚拟显示器管理」→ 点击 **“一键安装驱动并注册 16:10 分辨率”**（安装官方已签名的 Parsec VDD 驱动并自动写入 `2560×1600@60`、`1920×1200@60`、`1600×1000@60`、`1280×800@60` 档位）。
   - 平板连入时自动挂载独立扩展副屏；断开或程序异常退出时自动销毁（75ms IOCTL 心跳保护），**杜绝幽灵屏**。
   - 若暂不安装驱动，也可直接选择抓取已有显示器。
2. **防火墙放行**：进入左侧「网络与 VPN 兼容」→ 点击 **“一键放行防火墙”**（自动放行 TCP `24800` 与 UDP `24801`，覆盖专用/公用/域网络）。

### 第 3 步：扫码配对连接
1. 在平板打开 **NAILONG LINK** → 点击 **“扫码配对电脑”**。
2. 对准电脑端主界面二维码即可自动识别局域网 / 远程多线路，并完成 **TOFU 设备公钥指纹绑定**（全程 **TLS 1.3** 控制通道 + **AES-256-GCM** UDP 媒体加密）。
3. 后续无需再输 IP 或配对码，打开平板直接点击电脑卡片即可秒连。

---

## 🌐 Clash / Mihomo TUN 模式兼容（必看）

电脑常开代理 VPN（Clash / Mihomo TUN）时：
- **NAILONG LINK** 已自动采用双栈 `[::]` 监听，并自动过滤 `Meta` / `Mihomo` / `Wintun` / `198.18.x.x` Fake-IP，确保二维码里只包含真实物理局域网 IP 与 P2P 组网 IP。
- 如果仍然无法在局域网连上，请进入 PC 端「网络与 VPN 兼容」页，点击 **“复制规则”** 并添加到 Clash / Mihomo 配置文件的 `tun.route-exclude-address` 与 `rules` 顶部。

---

## 🌍 零成本远程连接（无公网 IP / 无 VPS）

支持三种免服务器方案，扫码一次自动写入所有可用线路并并行探测优选：
1. **EasyTier（推荐，免注册）**：在 PC 端「远程零成本穿透」页指定 `easytier-core.exe` 路径，填入自定义的 `network-name` 和 `network-secret` 启动（电脑虚拟 IP 为 `10.144.144.1`）；平板安装 EasyTier 官方 APK 并填入相同名称和密钥即可直连。
2. **Tailscale**：若电脑与平板已登录同一 Tailscale 账号，本软件会自动识别 `100.64.x.x` 地址。
3. **公网 IPv6 直连**：双方均有公网 IPv6 时会自动识别并纳入候选线路。

---

## 🎨 四大画质场景预设 & 针对骁龙 870 的优化

| 预设 | 策略 |
| :--- | :--- |
| **代码文字（默认）** | HEVC 高码率（局域网 45Mbps）+ **静止 150ms 自动补发 1:1 无损 RGB 4:4:4 PNG 叠层**（攻克骁龙 870 硬件不支持 HEVC 4:4:4 解码的限制，实现像素级锐利文字） |
| **影音同步** | HEVC 35Mbps 平衡流畅度 + Opus 48kHz 低延迟音画同步 |
| **游戏极速** | NVENC P1 Ultra-Low-Latency 50Mbps + 零缓冲即时渲染 + 关闭静态叠层 |
| **远程省流** | 4~25Mbps 延迟梯度动态码率（ABR）+ **XOR FEC 零 RTT 抗单包丢包** |

此外所有模式（除游戏极速外）默认启用 **DXGI 脏矩形静止节能**：画面完全静止 300ms 后暂停视频帧发送，有任何像素或鼠标移动瞬间恢复 60fps。

---

## 🖐 平板端手势与操控

- **单击 / 拖动 / 长按**：鼠标左键单击 / 拖动 / 右键单击
- **双指轻点 / 双指滑动**：鼠标右键 / 滚轮上下左右滚动
- **悬浮球**：可拖动半透明奶龙图标，点击展开侧边控制抽屉（切换预设、分辨率、本机熄屏/屏保、仅平板键鼠锁、防误触锁、静音、HUD、虚拟快捷键条、发送剪贴板到电脑、强制刷新）
- **一键呼出虚拟键盘**：右下角 `⌨` 悬浮按钮或抽屉顶部「呼出虚拟键盘」，支持：
  - 华为小艺/搜狗等**中文拼音输入法**（基于自定义 `InputConnectionWrapper`，不破坏候选词组合；支持空行退格 `Bksp`、回车 `Enter`）
  - 底部**粘滞修饰键辅助栏**（`Ctrl`、`Alt`、`Shift`、`Win`、`Esc`、`Tab`、`Bksp`、`Del`、`Enter`、方向键、`Home`/`End`）
  - **内置紧凑 PC 全键盘面板**（含 `F1`~`F12`、符号、方向键与修饰键，零延迟直发 Windows VK 码）
- **三指长按**：即使开启了「防误触纯观看锁」，三指长按 0.65 秒即可解锁并呼出菜单

---

## 🔒 本机熄屏 / 屏保与仅平板键鼠控制

可在 PC 端「信任设备与设置」→ **连接行为与控制权限** 中配置默认行为，也可在连接后通过 PC 端首页、系统托盘或平板抽屉随时切换：
1. **连接时本机屏幕状态**：
   - **熄灭本机屏幕**：在使用 Parsec 虚拟副屏时，优先通过 Windows CCD API（`SetDisplayConfig`）真正关闭本机物理显示器输出（仅保留虚拟副屏，平板操作绝不会误唤醒本机屏幕）；镜像模式下自动回退为 `WDA_EXCLUDEFROMCAPTURE` 纯黑遮罩（DXGI 抓屏不可见）+ `SC_MONITORPOWER` 断电提示。
   - **进入本机屏保**：在物理屏幕上显示带漂移奶龙图标与时钟的 OLED 防烧屏纯黑屏保（同样对 DXGI 抓屏完全不可见）。
2. **仅通过平板控制键盘鼠标**：通过低级键鼠钩子（`WH_KEYBOARD_LL` / `WH_MOUSE_LL`）拦截本机物理键鼠输入，同时放行带 `TabletInputMagic` 标记的平板远程输入。
3. **安全与紧急恢复**：平板断开、程序退出或随时按下 **`Ctrl + Alt + Shift + U`**，会立即解除本机键鼠锁定并恢复本机物理屏幕。

---

## 🔧 源码结构与一键重编

- `pc/NailongCore/`：C++20 原生引擎（DXGI 抓屏 + 光标合成 + D3D11 VideoProcessor BT.709 NV12 + RTX 5060 NVENC / MFT 兜底 + 跨显卡桥接 + WIC 无损 PNG 静止补帧）
- `pc/NailongLink.Host/`：.NET 9 WPF 控制面板 + 托盘 + Parsec VDD IOCTL + TLS 1.3 + AES-256-GCM UDP + WASAPI Opus + SendInput + 剪贴板同步
- `pc/NailongLink.Tests/`：PC 端 xUnit 单元与本地 TLS+UDP 回环测试
- `android/`：Kotlin 原生客户端（CameraX + ZXing 离线扫码 + Concentus Opus + MediaCodec `KEY_LOW_LATENCY=1`）
- `protocol/PROTOCOL.md`：完整双端二进制通信协议规范
- `scripts/build-all.ps1`：一键编译、测试并打包全部产物（便携工具链完全隔离在 `.toolchain/` 目录，不污染系统环境）
