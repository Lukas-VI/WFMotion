# WFMotion

**把 Sony WF-1000XM5（以及任何能提供姿态数据的设备）变成 Windows 11 上的 3-DOF 头追传感器**

灵感与输出协议来自 [PodMotion](https://github.com/BourbonJin/PodMotion)（AirPods 版）。WFMotion 复用它的思路与 UDP 契约，但把“传感器是谁”做成了可插拔的数据源。

> ⚠️ **状态：M0 侦察完成，E1 已通过，等 E2 手机抓包。**
>
> - ✅ 已实测：**PC 端无需索尼 App 就能连上 XM5 的私有 RFCOMM 通道并收到明文报文**（通道 9 有 273 字节设备列表报文 @1.8 Hz，通道 30 有心跳 `FF 55 02 00 EE 10`）。这说明索尼私有协议至少是**开放、非鉴权**的 —— 这是复刻 PodMotion 的关键前提。
> - ❌ 还没拿到：闲置状态下**没有高频姿态流**，头追极可能是"订阅式"，需要 Sound Connect 发出的使能命令 → E2 手机抓包。
> - ✅ 管线本体可用：`synthetic` 与 `udp` 数据源已验证能驱动 OpenTrack 协议；`sony` 数据源已完成连接与帧落盘，`TryDecodePose()` 等待抓包结果填入。
>
> 技术判断见 **[docs/FEASIBILITY.md](docs/FEASIBILITY.md)**，架构见 **[docs/DESIGN.md](docs/DESIGN.md)**，手机抓包步骤见 **[docs/CAPTURE-GUIDE.md](docs/CAPTURE-GUIDE.md)**。

---

## 为什么不能直接照抄 PodMotion

| | AirPods（PodMotion） | WF-1000XM5（本项目） |
| --- | --- | --- |
| 姿态出口 | Apple 私有 `SensorDataWX`，L2CAP **PSM 0x1001** | 无公开接口，只有 10 条厂商私有 RFCOMM 服务 |
| Windows 能直接访问吗 | 不能（需 WinUSB + usbip-win2 改绑适配器、以 SYSTEM 服务发 HCI） | **能**（RFCOMM 是 Windows 原生能力，纯用户态 Winsock） |
| 协议状态 | 已逆向 | **待逆向（唯一真正的不确定性）** |
| 音频 | 靠 usbip 回环保住 A2DP | 天然共存，互不影响 |

一句话：**系统层 Sony 路线更简单，协议层 Sony 路线更黑。** 这不是“写个软件就行”的问题，缺的是那份没人公开的协议文档。

---

## 现在已经能用的部分

```powershell
# 1) 自测：合成姿态 → OpenTrack 双协议输出（不需要任何硬件）
dotnet run --project src/WFMotion -- --source synthetic --seconds 10

# 2) 用手机 / ESP32 / 任何 IMU 通过 UDP JSON 喂姿态（路线 B，今天就能飞 DCS）
dotnet run --project src/WFMotion -- --source udp --udp-port 4244
#   发送示例：{"yaw":10,"pitch":5,"roll":3}  或  {"quat":[x,y,z,w]}
#   发往 127.0.0.1:4244

# 3) 侦察索尼私有通道（耳机需开机且已连接）
dotnet run --project tools/SonyLinkProbe -- 2500
dotnet run --project tools/BtProbe -- 20
```

输出（与 PodMotion 完全一致，OpenTrack 端可用同一份 profile）：

- 二进制：`127.0.0.1:4242`，48 字节 little-endian `double[6]` = `[0,0,0,yaw,pitch,roll]`
- JSON：`127.0.0.1:4243`，单行 UTF-8，字段 `app/seq/t_ms/source/euler_deg/quat_rel/quat_raw/rate_hz`
- 回中：任意时刻 **Ctrl+Shift+F11**

---

## 目录

```
docs/FEASIBILITY.md     技术判断 + 本机实测证据（SDP 全表、BLE 结论、四条实验）
docs/DESIGN.md          架构、数据流、姿态管线、输出协议、里程碑与 Gate
src/WFMotion/           主程序（姿态管线、回中热键、双协议输出、数据源）
  Pose.cs               Quat / Euler / PosePipeline（滤波、回中、漂移抑制）
  Sources/              IPoseSource: synthetic | udp | sony
  Sony/MdrFrame.cs      MDR 风格帧拆装（0x3E…0x3C、转义、校验和）+ 未知帧落盘
  Output/OpenTrackUdp.cs
  Hotkey.cs
tools/BtProbe           SDP / BLE 侦察（证据采集）
tools/SonyLinkProbe     scan/watch 两种模式：逐通道连接、按通道长时间观察帧率
tools/extract_btsnoop.ps1 从手机「错误报告」zip 里取出 btsnoop_hci.log
tools/analyze_btsnoop.py 解析手机 HCI snoop 日志，按 DLCI 排帧率，找出姿态流
tools/make_test_btsnoop.py 生成合成日志，自测上面的解析器
```

---

## 下一步（需要你配合的两件事）

1. **耳机开机佩戴并连上这台 PC**，然后跑 `tools/SonyLinkProbe 10000`，把输出贴回来 → 判定 E1：耳机是否在私有通道上主动发数据。
2. **是否有一台 Android 手机**？用它开「开发者选项 → 启用蓝牙 HCI 监听日志」，同时用 `Sony | Sound Connect` 开关“头追”并转动头部，然后把 `btsnoop_hci.log` 分析结果给我 → 判定 E2/E3：能否定位“头追开启”的订阅报文、第三方主机能否重放。
   - E3 通过 → 项目走**路线 A**，把解码塞进 `SonyRfcommSource.TryDecodePose()`，其余全部复用现有代码。
   - E3 不通过（索尼做了主机鉴权）→ 项目按**路线 B** 交付：管线不变，数据源换成手机/ESP32 IMU。

---

## 免责声明

Sony、WF-1000XM5 是 Sony Group Corporation 的商标。本项目为独立的开源传感器工具，与 Sony 无任何关联、未获其背书。仅做本机已配对设备的被动读取，不修改耳机固件或设置。

---

## 调参 / 校准台（WFMotion.UI）

针对 WF-1000XM5 传感器通道做的图形化调试台，用来在「字节还没完全标定」的阶段快速试参数：

```powershell
dotnet run --project src/WFMotion.UI
# 或直接运行编译好的程序
src\WFMotion.UI\bin\Release\net8.0-windows10.0.19041.0\win-x64\wfmotion-ui.exe
```

左侧：数据源（Sony HID / UDP JSON / 合成测试）、原始报文十六进制、管线参数（平滑、静止阈值、漂移时间常数）、回中按钮、配置保存/重新载入。
右侧：回中后的实时 Yaw/Pitch/Roll、**字节映射**（数值类型 int16 小端/大端、float32，三个字段偏移、比例、反向）、OpenTrack 输出开关与端口。

**实测得到的默认值**（来自 25 Hz 抓取）：13 字节数据体里前 6 字节是 3 个 int16 小端量（偏移 0 / 2 / 4），量级约 0.01°/单位，所以默认缩放填 0.01；第 13 字节是 1/2 递增的计数器。哪个字段对应 Yaw/Pitch/Roll 仍需用单轴动作在界面里比对（只转头 / 只抬头），确认后勾反向、微调比例即可。

配置文件：`%APPDATA%\WFMotion\ui-config.json`

### 注视点调轴台（`--gaze`）

双击 `启动-注视点调轴.cmd`，或 `wfmotion-ui.exe --gaze`。

- **左上是注视点视野**：Yaw/Pitch 画成一个红点，滚转画成随点旋转的地平线，一眼就能看出轴对不对、正负反不反、幅度是否铺满视野。
- **左下「字段检查」**：把 13 字节数据体里所有候选字段（int16 @0/2/4/6/8/10 与 float32 @0/4/8）实时列出**当前值 / 最小 / 最大 / 幅度 / 帧间抖动**。
  只转头，看哪一行「幅度大且抖动小」，那就是 Yaw；同理定出 Pitch / Roll。
- **右侧**：数值类型、三个字段偏移、比例、反向、视野半径、显示平滑，以及「自动缩放」——勾上后每个轴按实测幅度自动归一化到视野，先把形状看清再谈标定。
- 「回中」把注视点归零，「清统计」重置幅度/抖动统计，「保存配置」写入 `%APPDATA%\WFMotion\ui-config.json`。

如果三个候选字段**全都**剧烈乱跳，说明当前 Feature 配置让传感器进了非姿态模式：回到调参台，把「Feature 填充」从 `FF` 改成 `00`（或其它值）重新开始，再观察字段检查表。

---

## 实测结论（WF-1000XM5，2026-12-08）

| 项 | 实测值 |
| --- | --- |
| 通道 | 标准蓝牙 HID 传感器（Usage Page 0x20 / Usage 0xE1，Report ID 1） |
| 速率 / 长度 | **25 Hz**，14 字节 = ReportID + 13 字节数据体 |
| 数据体布局 | 3 个 **int16 小端**（偏移 0 / 2 / 4）+ 6 个 0 + 1 个计数器字节 |
| 单位 | 约 **0.01°/单位** |
| 轴排列 | **yaw←C(偏移4)、pitch←A(偏移0)、roll←B(偏移2)** → 即 `CAB` |
| 使能 | 主机必须写 40 字节 Feature Report（Report ID 1，填充 `FF`）后设备才开始推报文 |

命令行直接跑真机头追（输出与 PodMotion 相同的 OpenTrack 协议，`Ctrl+Shift+F11` 回中）：

```powershell
dotnet run --project src/WFMotion -- --source hid            # 默认 CAB / 0.01 / 偏移 0,2,4
# 方向反了就加：  --hid-invert p
# 幅度不对就改：  --hid-scales 0.01,0.01,0.01
```

