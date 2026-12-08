# WFMotion 可行性报告（Sony WF-1000XM5 头追）

> 结论先行：**PodMotion 的做法无法直接移植到 WF-1000XM5**。AirPods 之所以能被 Windows 读取姿态，是因为 Apple 把 `SensorDataWX` 姿态四元数通过 **蓝牙经典 L2CAP PSM 0x1001（Apple Accessory Protocol）** 发给主机；索尼没有任何公开的等价接口，XM5 的 IMU 数据位于一条**未公开的私有 RFCOMM 协议**后面。要复刻 PodMotion，必须先把这条私有协议逆向出来。本报告给出实测证据、判断依据和两条可落地的路线。

---

## 1. 为什么 PodMotion 能工作

| 环节 | AirPods（PodMotion） | WF-1000XM5（本项目） |
| --- | --- | --- |
| 姿态数据出口 | AAP `SensorDataWX`（service 16），L2CAP **PSM 0x1001**，系统级私有通道 | 无公开接口；只有厂商私有 RFCOMM 服务 |
| 主机能否用户态访问 | 不能。Windows 蓝牙栈独占 HCI，不允许用户态建自定义 PSM 的 L2CAP | 能。RFCOMM/SPP 是 Windows 原生支持的，用户态 Winsock `AF_BTH` 即可连接 |
| PodMotion 的代价 | 需要把 USB 蓝牙适配器改绑 `WinUSB` + `usbip-win2` 回环，才能自己发 HCI 命令建 L2CAP 连接 | **不需要任何驱动改造**（这是 Sony 路线的唯一利好） |
| 采样率 | ~50 Hz（100 Hz 模式不稳） | 未知，取决于索尼固件 |
| 音频 | 保持 A2DP 立体声（靠 usbip 把音频仍交给 Windows 栈） | 天然不受影响（RFCOMM 与 A2DP 并行） |

因此 PodMotion 的“重”不是软件风格问题，而是 Apple 私有 PSM 在 Windows 上的访问限制逼出来的。**Sony 路线在系统层反而更简单，难点全部集中在“协议未知”上。**

---

## 2. 本机实测证据（2026-12-08，这台 PC，Realtek 蓝牙适配器）

### 2.1 经典蓝牙 SDP 记录（`tools/BtProbe`）

XM5 只广播 12 条 SDP 记录：A2DP Sink/Source、AVRCP、Handsfree、Headset，以及 **10 条厂商私有 RFCOMM 服务**：

| 服务 UUID | RFCOMM 通道 | 备注 |
| --- | --- | --- |
| `00000000-deca-fade-deca-deafdecacaff` | 30 | 索尼 MDR 家族 UUID 段（`deca-fade-deca` 是索尼耳机服务惯用前缀） |
| `956c7b26-d49a-4ba8-b03f-b17d393cb6e2` | 9 | 私有 |
| `443cce33-e85d-4b85-8d53-6e319ede53ae` | 14 | 私有 |
| `8901dfa8-5c7e-4d8f-9f0c-c2b70683f5f0` | 21 | 私有 |
| `f76acb00-7cab-495f-bb1a-e664598fd77f` | 12 | 私有 |
| `f7a96061-a1b3-40de-aff0-e78ec45a151e` | 26 | 私有 |
| `2573f2dd-a2f8-486c-8476-a63734909acb` | 27 | 私有 |
| `45c93e07-d90d-4b93-a9db-91e5dd734e35` | 13 | 私有 |
| `9b26d8c0-a8ed-440b-95b0-c4714a518bcc` | 25 | 私有 |
| `85dbf2f9-73e3-43f5-a129-971b91c72f1e` | 24 | 私有 |

结论：**没有 Apple 式传感器通道，也没有任何标准 HID/传感器 profile**。XM5 的头追/空间音频只能走这些私有通道之一（大概率是 30 号通道，即 MDR 家族），需要逆向。

同时确认：`SonyHeadphonesClient`（开源 MDR 客户端）所用的老 UUID `96CC203E-5068-46AD-B32D-E316F5E069BA` **在 XM5 上已不存在** —— 索尼在 XM5/Sound Connect 时代换成了上表这套“多服务”架构，开源社区目前（截至本项目启动）没有 XM5 的公开协议文档。

### 2.2 BLE

- XM5 在经典连接建立期间**不对外广播 BLE**，Windows 侧也未做 LE 配对，`BluetoothLEDevice` 无法建立连接（实测 `null`）。
- 即使强行做 LE 配对，索尼 BLE 侧（Fast Pair / LE Audio）也从未公开过任何 IMU 特征。

### 2.3 RFCOMM 连接测试（E1，已通过）

实现方式：用 **WinRT RFCOMM 客户端**（`StreamSocket.ConnectAsync` over `RfcommDeviceService`）而不是裸 Winsock —— 裸 `AF_BTH` 在本机对音频设备的私有服务一律返回 `WSAEADDRNOTAVAIL`，改用 Windows 的 RFCOMM 服务绑定后才正常。

2026-12-08 14:38，耳机已佩戴并处于连接状态，`tools/SonyLinkProbe scan` 结果：

| 服务 | 通道 | 结果 |
| --- | --- | --- |
| `956c7b26-…` | 9 | **连接即收到 273 字节 MDR `type=14` 报文**，约 1–2 Hz。内容是"已连接设备列表"（`E0:0A:F6:7F:59:C4`、`LUYH-TB1624`、`Xiaomi B Ultra`、`FC:43:45:B7:BE:37`），不是姿态。 |
| `00000000-deca-fade-deca-deafdecacaff` | 30 | **每约 0.7 s 一个 6 字节 `FF 55 02 00 EE 10`**，疑似心跳；不使用 `0x3E…0x3C` 帧格式，属于另一层封装。 |
| `8901dfa8-…` / `f7a96061-…` / `2573f2dd-…` / `9b26d8c0-…` / `85dbf2f9-…` | 21/26/27/25/24 | 连接成功但**完全静默**（等订阅才发数据）。 |
| `f76acb00-…` / `45c93e07-…` / `443cce33-…` | 12/13/14 | 快速连续连接时返回 `0x80072740`（地址占用），需要间隔重试。 |

**结论**
1. **索尼的私有通道对第三方主机是开放的**：本 PC 没有安装索尼 App，也能连上并收到明文报文，说明至少控制/信息层没有主机鉴权。这是本项目最重要的好消息。
2. 但**未订阅时没有任何高频姿态流**，因此姿态极可能是"订阅式"数据（Sound Connect 发出使能命令后才推送）—— 这正是 E2 抓包要解决的事。

### 2.4 手机侧抓包（E2，已拿到线索）

2026-12-08 15:26，Xiaomi 13（HyperOS OS3.0.305.0.WMACNXM，Android 15）在「视频工具箱」头追开启、按 A–G 剧本动作后打了一份 bugreport，取出 `btsnooz_hci.log`（bugreport 里的 HCI 日志副本）并解析：

| L2CAP CID | 方向 | 包数 | 速率 | 载荷长 | 载荷开头（截断后可见的前 6 字节） |
| --- | --- | --- | --- | --- | --- |
| **0x007b** | 耳机→手机 | 1630 | **25.1 Hz** | 15 B | `A1 01 <int16?> <int16?> F8 …` |
| 0x0043 | 手机→耳机 | 18 | 0.6 Hz | 15 B | `4B EF 17 3E 0C …`（RFCOMM ch9 + MDR 帧） |
| 0x0060 | 耳机→手机 | 16 | 0.5 Hz | 14 B | `49 EF 12 00 3E 01 …`（RFCOMM ch9 + MDR 帧） |

**这就是头追数据**：`0x007b` 上是一条 25 Hz、每包 15 字节、长度恒定且内容逐帧变化的上行流，完全符合姿态馈送的特征；而 0x0043/0x0060 是普通的 MDR 控制/应答（含 `0x3E … 0x3C` 帧）。

两个硬限制：

1. **bugreport 里的 `btsnooz_hci.log` 被截断**：400 条记录里 380 条 `incl_len < orig_len`，每包只保留约 10 字节（4 字节 L2CAP 头 + 6 字节载荷）。因此只能看到头 6 字节，拿不到完整 15 字节载荷。
2. 蓝牙 HCI 抓包开关未真正生效（`persist.bluetooth.btsnooplogmode` 为空、`sSnoopLogSettingAtEnable = EMPTY`），所以没有完整 `btsnoop_hci.log`。

**下一步（二选一，能同时做最好）**

- **A. PC 直连该通道**：`0x007b` 的载荷首字节 `0xA1` 若按 RFCOMM 地址字段解释 = `DLCI 40 = 服务器通道 20`，而通道 20 **不在 XM5 的 SDP 广播列表里**，所以查询式客户端永远连不上它；需要按通道号盲连（`tools/RfcommChanProbe`）。
- **B. 拿完整抓包**：让「打开蓝牙数据包日志」真正生效并重启蓝牙栈，使 bugreport 里出现完整 `btsnoop_hci.log`。

### 2.5 突破：那条 25 Hz 流是标准 HID 输入报文

手机侧的 `logcat`（蓝牙栈 verbose）直接给出了答案：

```
V/l2c_csm : l2c_csm_open: LCID: 0x005a st: OPEN evt: L2CEVT_L2CAP_DATA(0x14) psm: BT_PSM_HIDI(0x0013)
V/bluetooth: hidh_conn.cc: hidh_l2cif_data_ind [l2cap_cid=0x005a]
```

- `0x0013` = **HID Interrupt 通道**，`hidh_` = Android 的 **HID Host** 角色。
- 载荷首字节 `0xA1` = HID 事务头（DATA | Input Report），`0x01` = **Report ID 1**，后面 13 字节 = 报告体。
- 也就是说：**耳机把自己当成一个标准蓝牙 HID 设备在发头姿**，25 Hz、`A1 <reportId> <13B>`。

这条结论把项目的难度从"逆向私有 PSM"降到"读一个 HID 输入报文"——Windows 原生支持（`hidbth.sys` + HID API），**不需要 PodMotion 那套 WinUSB/usbip/驱动改造**。

本机 Windows 侧的现状（已核实）：

| 检查项 | 结果 |
| --- | --- |
| 是否绑定 HID 配置 | 是：`BTHENUM\{00001124-…}_VID&0002054C_PID&0E63\…AC800A1000DB_C00000000`（VID `0x054C` = Sony），Status OK，ProblemCode 0，服务 `HidBth` |
| 是否生成 HID 集合（可从用户态 `ReadFile` 读） | **否**：该 devnode 没有任何子节点，36 个 HID 接口里也没有它的 |
| 推测原因 | HID 通道同时只能由一个主机占用，而**现在占用者是手机**（25 Hz 报文正发往手机） |

所以下一步实验很明确：**让耳机的 HID 空闲出来给 PC**（关掉手机蓝牙或退出视频工具箱头追），再看 Windows 是否生成 HID 集合、`tools/HidProbe` 能否读到 25 Hz 的 13 字节报文。

2026-12-08 15:50 实测（手机蓝牙已关闭、耳机仅连 PC、A2DP 正常）：
- HID devnode 仍然 `ProblemCode 0 / ConfigFlags 0 / InstallState 0`，`LastArrivalDate = 15:34:56`（说明 Windows 确实重新枚举过），但 **`DEVPKEY_Device_Children` 依旧为空**，`HIDClass` 里没有 `VID_054C` 的集合 → `hidbth.sys` 启动了却没有建立 HID 通道。
- 用 `BluetoothSetServiceState(HID UUID, ENABLE)` 想强制拉起该服务，返回 **87 (ERROR_INVALID_PARAMETER)** —— 这个 API 只对 RFCOMM 类服务有效。
- 系统事件日志里没有 hidbth 的报错，说明它大概从未成功连上 HID 控制通道（0x11）。

结论：需要在设备层面触发一次 HID 重新枚举（耳机放回仓取出，或 Windows 端删除设备重新配对，或设备管理器禁用/启用该"蓝牙 HID 设备"）。

---

## 3. 关键判断：索尼到底把不把姿态数据发出来？

这是整个项目唯一的“生死问题”，现有公开资料无法给出确定答案：

- **支持“会发”的证据**：360 Reality Audio 的双耳渲染由**手机/播放端**完成（对象音频在 App 内解码成双耳信号，再经 A2DP 送到耳机）。若头追在该场景生效，播放端必须实时拿到头部朝向 —— 也就是说姿态数据必须从耳机上行到主机。同理，BRAVIA / Xperia 的“ cinema 头追”也需要姿态。
- **支持“不发”的证据**：XM5 的普通“空间音频上混/影院模式”可以由耳机 DSP 自行旋转声场，完全不需要外传数据；索尼从未在 Sound Connect 之外提供任何头追 API，也没有 PC 端支持。

**因此必须用抓包做判决性实验（见 §5）**，在此之前不做任何“一定能做出”的承诺。

---

## 4. 三条可行路线

### 路线 A —— 逆向索尼私有协议（真正复刻 PodMotion，风险最高、上限最高）
1. 耳机开机连接后，用 `tools/SonyLinkProbe` 逐通道连接，观察是否有主动上报的数据流。
2. 用 Android 手机的 **HCI snoop log**（开发者选项 → 启用蓝牙 HCI 监听日志）抓 `Sony | Sound Connect` 与耳机之间的完整交互，尤其是**开启“头追”并转动头部**时的报文。
3. 用 Wireshark 打开 `btsnoop_hci.log`，按 RFCOMM 通道过滤，定位周期性（~10–100 Hz）小报文；四元数通常表现为 4×int16/float。
4. 在本项目 `SonySource` 中实现：连接 → 会话握手 → 订阅 → 解码 → 姿态管线。**握手细节（有没有鉴权/签名）是最大不确定性**：若索尼对私有通道做配对级鉴权，第三方主机可能根本订阅不到。

### 路线 B —— 换 IMU 源，保留 WFMotion 全部管线（今天就能用）
姿态数据源换成：手机（`SensorLogger`/自研 App 走 UDP）、ESP32+BNO085、或任何 6/9 轴模块；WFMotion 的输出、回中、校准、OpenTrack 集成完全复用。
优点：一天内可用、精度高于耳机 IMU；缺点：需要第二台设备，不是“耳机即传感器”。

### 路线 C —— 摄像头（零新增硬件）
OpenTrack 自带 `neuralnet` 追踪器。优点：不依赖耳机；缺点：CPU 占用、暗光失效、6DOF 漂移，且完全没有利用 XM5。

---

## 5. 判决性实验清单（按顺序做，任一步失败就换路线）

| # | 实验 | 判定 | 状态 |
| --- | --- | --- | --- |
| E1 | 耳机开机佩戴 → `tools/SonyLinkProbe watch <秒> <通道>` | 有周期数据流 = 私有协议确实外发 | ✅ **通过**：通道开放、有明文报文；但空闲态无高频流，需订阅 |
| E2 | Android 抓 HCI snoop，开关"头追"+转动头部，对比报文 | 找到"头追开启"对应的命令/订阅报文 | ⏳ 待做（`tools/analyze_btsnoop.py` 已就绪） |
| E3 | 用第三方主机重放 E2 的订阅命令 | 耳机回数据 = 可复刻；无回数据（鉴权）= 路线 A 结束 | ⏳ 待做 |
| E4 | 解码四元数并与实际头部动作对齐 | 姿态正确 = 进入应用层开发 | ⏳ 待做 |

---

## 6. 风险与注意事项

- **固件风险**：索尼固件升级可能改动私有协议；需按固件版本记录兼容性。
- **保修/条款**：只做被动读取、不修改耳机状态，风险低；但逆向私有协议可能触及厂商条款，公开发布前请自行评估（PodMotion 也把 Apple 商标与免责声明写进了 README）。
- **不要把“私有协议可用”当成既定事实**：本项目的默认交付物是“可用的头追管线 + 可插拔数据源”，而不是“已经破解的索尼协议”。

