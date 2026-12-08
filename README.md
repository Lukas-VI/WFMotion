# WFMotion

**把 Sony WF-1000XM5（以及任何能提供姿态数据的设备）变成 Windows 11 上的 3-DOF 头追传感器**

灵感与输出协议来自 [PodMotion](https://github.com/BourbonJin/PodMotion)（AirPods 版）。WFMotion 复用它的思路与 UDP 契约，但把“传感器是谁”做成了可插拔的数据源。

> ⚠️ **状态：M0 侦察完成，M1 判决性实验待做。**
> 现在的代码是**可运行的管线 + 可插拔数据源**：`synthetic` 与 `udp` 数据源已验证可用并驱动 OpenTrack 协议；`sony` 数据源完成了 RFCOMM 连接与帧落盘，但**姿态解码尚未完成**——因为索尼没有公开 WF-1000XM5 的私有协议，而且我们还需要一个实测抓包来判断耳机到底会不会把头姿数据发出来。
> 详细的技术判断见 **[docs/FEASIBILITY.md](docs/FEASIBILITY.md)**，架构见 **[docs/DESIGN.md](docs/DESIGN.md)**。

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
tools/SonyLinkProbe     逐通道 RFCOMM 连接 + MDR 探针 + 回包记录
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
