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

### 2.3 RFCOMM 连接测试

`tools/SonyLinkProbe` 会对上表每个通道尝试 `AF_BTH` 连接、被动监听 2.5 s、再发一帧 MDR v1 格式探针并记录回包。
**当前测试未能完成**：抓取时耳机处于未连接/待机状态（`耳机 (WF-1000XM5)` 音频端点为 `Unknown`），所有 `connect` 返回 `WSAEADDRNOTAVAIL / WSAETIMEDOUT`。需要耳机开机佩戴后重跑。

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

| # | 实验 | 判定 |
| --- | --- | --- |
| E1 | 耳机开机佩戴 → 运行 `tools/SonyLinkProbe`（10 s 被动监听） | 有周期数据流 = 私有协议确实外发，继续 |
| E2 | Android 抓 HCI snoop，开关“头追”+转动头部，对比报文 | 找到“头追开启”对应的命令/订阅报文 |
| E3 | 用第三方主机重放 E2 的订阅命令 | 耳机回数据 = 可复刻；无回数据（鉴权）= 路线 A 结束 |
| E4 | 解码四元数并与实际头部动作对齐 | 姿态正确 = 进入应用层开发 |

---

## 6. 风险与注意事项

- **固件风险**：索尼固件升级可能改动私有协议；需按固件版本记录兼容性。
- **保修/条款**：只做被动读取、不修改耳机状态，风险低；但逆向私有协议可能触及厂商条款，公开发布前请自行评估（PodMotion 也把 Apple 商标与免责声明写进了 README）。
- **不要把“私有协议可用”当成既定事实**：本项目的默认交付物是“可用的头追管线 + 可插拔数据源”，而不是“已经破解的索尼协议”。
