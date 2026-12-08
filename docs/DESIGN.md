# WFMotion 架构设计

目标：把 Sony WF-1000XM5（或任何可提供姿态的设备）变成 Windows 11 上的 **3-DOF 头部姿态传感器**，输出与 PodMotion 完全兼容的 UDP 遥测，供 OpenTrack → DCS World / MSFS / 战争雷霆 / ETS2 使用；音频仍由 Windows 原生 A2DP 播放，互不干扰。

---

## 1. 目标 / 非目标

**目标**
- 3-DOF（Yaw / Pitch / Roll），采样 50 Hz 起，目标 100 Hz。
- 一键回中（全局热键 / 手柄按键 / UI 按钮），带渐入平滑。
- 俯仰校准（消除耳道佩戴角度带来的轴间耦合）。
- 静止偏航漂移抑制。
- 输出两种协议：OpenTrack 二进制 UDP + 结构化 JSON UDP（DAW / VTuber / Python）。
- 数据源可插拔：Sony 私有协议、手机 IMU、ESP32、合成测试源。

**非目标**
- 6DOF 位置追踪（耳机没有可用的位移量测）。
- 修改耳机固件或改变其设置。
- 需要内核驱动 / 驱动签名改造（Sony 路线不需要，见 §7）。

---

## 2. 数据流

```
┌──────────── 数据源层 (IPoseSource) ────────────┐
│  SonyRfcommSource   : RFCOMM/AF_BTH → 私有帧   │
│  UdpJsonSource      : 监听 UDP，收 quat/euler  │
│  SyntheticSource    : 正弦姿态，用于自测/演示  │
└───────────────────────┬────────────────────────┘
                        │ Quat (设备系) + 时间戳
                        ▼
┌──────────── 姿态管线 (PosePipeline) ───────────┐
│ 1. 归一化 / 异常帧丢弃                          │
│ 2. 低通滤波 (EMA, 可配 α)                       │
│ 3. 相对回中: q_rel = conj(q_ref) · q            │
│ 4. 俯仰校准矩阵 (可选, 4 步法)                  │
│ 5. 静止检测 → 偏航漂移抑制                      │
│ 6. 欧拉角输出 (yaw/pitch/roll, 度)              │
└───────────────────────┬────────────────────────┘
                        │ PoseFrame
                        ▼
┌──────────── 输出层 (IOutput) ──────────────────┐
│  OpenTrackUdp : 127.0.0.1:4242  48B double[6]  │
│  JsonUdp      : 127.0.0.1:4243  单行 UTF-8 JSON│
└───────────────────────┬────────────────────────┘
                        ▼
              OpenTrack (UDP over network) → 游戏
```

---

## 3. 输出协议（与 PodMotion 逐字节兼容）

复用 PodMotion 的协议意味着 **OpenTrack 端可以继续用现成 profile**，也方便社区直接把两个项目对比/共存。

### 3.1 二进制（默认 `127.0.0.1:4242`）
每帧 48 字节，little-endian IEEE-754 `double[6]`：

```
[ 0.0, 0.0, 0.0, yaw_deg, pitch_deg, roll_deg ]
```

### 3.2 JSON（默认 `127.0.0.1:4243`）
单行 UTF-8，字段与 PodMotion 同名（`app` 改成 `WFMotion`）：

```json
{"app":"WFMotion","seq":1042,"t_ms":20840,"source":"sony","euler_deg":{"yaw":12.45,"pitch":0.00,"roll":0.00},"quat_rel":[0.0,0.0,-0.10843,0.99410],"quat_raw":[0.1421,0.0512,-0.691,0.7068],"rate_hz":49.8}
```

- 四元数顺序 `[x,y,z,w]`；`quat_rel` 使用回中后的 **Forward(+X) / Left(+Y) / Up(+Z)** 右手系。
- 欧拉顺序内在旋转 `Rz(-yaw) · Ry(-pitch) · Rx(roll)`，与 PodMotion `head_pose.hpp` 一致。

---

## 4. 姿态管线要点

| 环节 | 做法 | 理由 |
| --- | --- | --- |
| 归一化 | 每帧 `q/|q|`，模长偏离 >5% 的帧丢弃 | 私有协议解码易有坏帧 |
| 低通 | `q ← slerp(q, q_new, α)`，默认 α≈0.35（≈20 Hz 带宽） | 抵消 50 Hz 采样下的抖动，且不引入明显延迟 |
| 回中 | `q_ref ← q_now`，`q_rel = conj(q_ref) · q` | 玩家总想“现在这姿势 = 正前方” |
| 俯仰校准 | 记录 `Level → Up → Down → Center` 四点，拟合佩戴倾角，乘到设备系 | 耳机戴在耳道里天然前倾，会造成 yaw 与 roll 串扰 |
| 偏航漂移 | 静止（角速度方差 < 阈值 0.5 s）时把 yaw 缓慢拉回 0，时间常数 30–60 s | 6 轴 IMU 无磁力计，yaw 必漂 |
| 渐入回中 | 回中后 150 ms 内用 slerp 从旧基准过渡到新基准 | 避免画面瞬移 |

---

## 5. 线程与实时性

- **源线程**：RFCOMM `recv` 阻塞读（或 UDP `Receive`），解码后投递到无锁单槽（最新帧覆盖），避免积压。
- **输出**：跟随源帧率发送；若源帧率 < 30 Hz，用保持帧按 60 Hz 重复发送（OpenTrack 端更平滑）。
- **热键线程**：`RegisterHotKey` + 独立消息循环，避免阻塞采样。
- **预算**：单帧 CPU < 50 µs（纯 float 运算 + 一次 `sendto`），整机占用可忽略。

---

## 6. 模块与文件映射

| 文件 | 职责 |
| --- | --- |
| `src/WFMotion/Program.cs` | 命令行、配置装载、装配管线 |
| `src/WFMotion/Pose.cs` | `Quat` 数学、欧拉转换、`PosePipeline`（滤波/回中/校准/漂移） |
| `src/WFMotion/Sources/IPoseSource.cs` | 数据源契约 |
| `src/WFMotion/Sources/SyntheticSource.cs` | 自测与演示（无需硬件） |
| `src/WFMotion/Sources/UdpJsonSource.cs` | 任意设备/手机通过 UDP 送姿态 |
| `src/WFMotion/Sources/SonyRfcommSource.cs` | RFCOMM 连接 + 帧收发 + **未知帧落盘**（协议逆向用） |
| `src/WFMotion/Sony/MdrFrame.cs` | MDR 风格帧拆装（`0x3E … 0x3C`，转义与校验和），逆向脚手架 |
| `src/WFMotion/Output/OpenTrackUdp.cs` | 二进制/ JSON 双协议输出 |
| `src/WFMotion/Hotkey.cs` | 全局回中热键 |
| `tools/BtProbe` | SDP / BLE 侦察（已用于 §2 证据采集） |
| `tools/SonyLinkProbe` | 逐通道 RFCOMM 连接 + MDR 探针 |

---

## 7. 与 PodMotion 的关键差异

| 维度 | PodMotion（AirPods） | WFMotion（Sony） |
| --- | --- | --- |
| 传输层 | 私有 L2CAP PSM 0x1001 | **标准蓝牙 HID**（PSM 0x0013 中断通道，`A1 <reportId> <13B>` @25 Hz）→ Windows 原生 HID API 可读 |
| 是否需要驱动改造 | 需要（WinUSB + usbip-win2 + 提权服务） | **不需要**：hidbth.sys 已绑定耳机 HID（VID 0x054C），用户态 ReadFile 即可 |
| 提权需求 | 安装驱动、服务以 SYSTEM 运行 | 无 |
| 协议状态 | 已逆向（AAP service 16） | **待逆向**（本项目最大风险） |
| 音频共存 | 靠 usbip 回环保住 A2DP | 天然共存（不同 RFCOMM 通道） |

---

## 8. 里程碑

| 里程碑 | 内容 | 通过标准（Gate） |
| --- | --- | --- |
| **M0 侦察**（已完成） | SDP/BLE 侦察、PodMotion 方案拆解 | 通道清单与结论落盘（`docs/FEASIBILITY.md`） |
| **M1 判决性抓包** | E1–E3：通道被动监听 + Android HCI snoop 对比 | 拿到“头追开启”的订阅报文；第三方重放能收到数据 |
| **M2 解码** | 四元数/欧拉解码 + 采样率测定 | 与实际头部动作方向/量级一致，单轴误差 < 3° |
| **M3 管线** | 回中、俯仰校准、漂移抑制、双协议输出 | 合成源与真源都能驱动 OpenTrack，DCS 内可飞 |
| **M4 产品化** | 托盘 UI、热键/手柄回中、开机自连、安装包 | 长时 2 h 无掉线，重连 < 5 s |

若 **M1 gate 不通过**（耳机对第三方主机不返回数据），项目按 `FEASIBILITY.md` 路线 B 交付：管线保持不变，仅把数据源换成手机/ESP32 IMU。

---

## 9. 测试策略

- `SyntheticSource` + 假时钟：验证管线数学（欧拉往返、回中、漂移）与输出包字段（单元可测）。
- 回环测试：`JsonUdpSource` 喂入合成姿态 → 断言输出帧序列。已实测：喂 `{"yaw":10,"pitch":5,"roll":3}` → 输出 `yaw=9.78 / pitch=5.00 / roll=3.00`（yaw 略小是静止漂移抑制的正常表现）。
- 抖动测试：注入 5% 坏帧/乱序帧，确认无崩溃、无 NaN 泄漏到输出。
- 硬件在环：真机采样 10 分钟，记录帧率、丢帧、CPU。

---

## 10. 已知问题 / 待查

| # | 现象 | 影响 | 下一步 |
| --- | --- | --- | --- |
| K1 | 同一通道连续两次连接时，第二次常出现 `raw=0B` 并在 ~6 s 后被对端关闭；间隔一段时间重连则正常（`sony-frames.log` 里有成功解码的 type=14 记录） | 只影响连续重连场景 | 判定为耳机侧**单客户端 / 释放延迟**；加连接退避与自动重试 |
| K2 | 通道 12/13/14 在快速连续连接时返回 `0x80072740` | 逐通道扫描需间隔 ≥1 s | 扫描器加退避 |
| K3 | 通道 30 的心跳为 `FF 55 02 00 EE 10`，不是 `0x3E…0x3C` 帧 | 需要第二套解析器 | E2 抓包后一并确认 |


