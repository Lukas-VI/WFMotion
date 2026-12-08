# WFMotion

**把 Sony WF-1000XM5 变成 Windows 11 上的 3-DOF 头追传感器** —— 不用摄像头、不用额外设备、不用 iPhone/Mac 中转，耳机照常放立体声音乐，姿态以 25 Hz 通过 **OpenTrack UDP 协议**输出给 DCS World、微软模拟飞行、战争雷霆、欧卡 2 等 700+ 款支持 TrackIR/FreeTrack 的游戏。

灵感来自 [PodMotion](https://github.com/BourbonJin/PodMotion)（AirPods 版）。两者输出协议逐字节兼容，OpenTrack 侧可以沿用同一份 profile。

---

## 开箱即用（三步）

1. **一次性准备**（只需做一次，见下方「首次准备」）
2. 双击 `WFMotion.exe` → 点 **开始** → 看到 25 Hz 和红色注视点
3. 打开 OpenTrack：`Input = UDP over network (4242)`，`Output = freetrack 2.0 / TrackIR` → Start → 进游戏

不想每次找 exe：运行 `安装到开始菜单.cmd`，会装到 `%LOCALAPPDATA%\Programs\WFMotion` 并创建开始菜单/桌面快捷方式。

### 首次准备（让 Windows 认得出耳机传感器）

WF-1000XM5 通过**标准蓝牙 HID 传感器**（Usage Page `0x20` / Usage `0xE1`，Report ID 1）外发头姿，但 Windows 默认会把它当成"HID 自定义传感器"，而自带的传感器类驱动解析不了索尼这份描述符（`STATUS_INVALID_PARAMETER`）。绕过办法：

1. Windows 设置 → 蓝牙和设备 → WF-1000XM5 → **删除设备**，然后**重新配对**（让系统重建 HID 集合），把耳机戴上连好。
2. 设备管理器 → 找到 **「HID 自定义传感器」**（在「传感器」分类下，看不到就"查看 → 显示隐藏的设备"）→ 右键 **更新驱动程序** → 浏览我的电脑 → **让我从可用驱动程序列表中选取** → 取消勾选"显示兼容硬件" → 厂商 **Microsoft** → 选择 **「符合 HID 标准的设备」** → 下一步（忽略警告）。
3. 回到 WFMotion 点 **开始**。程序会自动写 40 字节 Feature Report 让传感器开始推送。

> 改错了想恢复：设备管理器里对该设备「回滚驱动程序」，或卸载后"扫描硬件改动"。

---

## 界面

- **注视点画布**：Yaw/Pitch 画成红点，Roll 画成随点旋转的地平线；一眼看出方向对不对。
- **体验设置**：灵敏度（倍率）、视野半径、显示平滑、死区、自动缩放、Yaw/Roll 反向（默认已按实测勾好）。
- **OpenTrack 输出**：二进制（48 字节 `double[6]`，与 PodMotion 相同）/ JSON（`euler_deg`、`quat_rel`、`rate_hz`）。
- **录制 CSV**：把原始三通道与解算角度一起存到 `文档\WFMotion\`，方便回头分析。
- 设置保存在 `%APPDATA%\WFMotion\config.json`。

**轴映射已固化**，不需要再调：数据体三个 `int16` 小端字段（偏移 0/2/4）→ `yaw←C、pitch←A、roll←B`，比例 `0.01 °/单位`，Yaw 与 Roll 反向。

---

## 实测数据（2026-12-08，Xiaomi 13 抓包 + Windows 侧验证）

| 项 | 值 |
| --- | --- |
| 传输 | 蓝牙经典 HID 中断通道（PSM `0x0013`），Windows 侧走原生 HID API，无需驱动改造 |
| 设备 ID | `VID_054C&PID_0E63`（Sony） |
| 速率 / 帧长 | **25 Hz**，14 字节 = ReportID + 13 字节数据体 |
| 数据体 | 3 × `int16` LE（偏移 0/2/4）+ 6 个 0 + 1 字节计数器 |
| 单位 | ≈ `0.01°` |
| 使能 | 主机写 40 字节 Feature Report（Report ID 1，填充 `0xFF`）后设备开始推送 |

> 为什么不是像 PodMotion 那样读私有 L2CAP：AirPods 走 Apple 私有 PSM，Windows 用户态打不开，所以 PodMotion 要改绑 WinUSB；而 XM5 用的是**标准 HID**，我们能直接用系统 HID 栈，代价只是上面那两步一次性准备。

---

## 从源码构建

```powershell
# 图形界面
dotnet run --project src/WFMotion.UI

# 命令行（不开窗，直接输出 OpenTrack）
dotnet run --project src/WFMotion -- --source hid

# 打包（生成 dist\WFMotion-win64.zip）
pwsh -File .\Package.ps1
```

命令行参数（`src/WFMotion`）：

```
--source hid|synthetic|udp     数据源
--hid-order CAB                轴排列（默认 CAB，已实测）
--hid-offsets 0,2,4            三个 int16 字段偏移
--hid-scales 0.01,0.01,0.01    单位换算
--hid-invert yr                反向轴（默认 Y、R）
--bin-port 4242 / --json-port 4243
```

## 目录

```
src/WFMotion.UI/      图形界面（自包含单文件发布）
src/WFMotion/         命令行管线：姿态滤波 / 回中 / OpenTrack 输出 / 各数据源
tools/                逆向期工具：SDP/BLE 侦察、RFCOMM 探针、HID 读取、btsnoop 分析
docs/FEASIBILITY.md   技术判断与实测证据（SDP 全表、HID 发现过程、抓包方法）
docs/DESIGN.md        架构、姿态管线、输出协议、里程碑
docs/QUICKSTART.md    开箱即用细则 + OpenTrack 配置
packaging/            发布包附带的说明/示例配置/安装脚本
```

## 已知限制

- **只有 3 自由度**：耳机没有可用的位移量测，不要指望 6DOF。
- **25 Hz**：低于摄像头方案，但胜在零配置、零额外硬件；游戏内靠 OpenTrack 的平滑补偿。
- **Yaw 会漂**：6 轴 IMU 无磁力计；静止时程序会自动往 0 拉（界面「死区」和灵敏度可缓解）。
- 目前只验证了 **WF-1000XM5**；其他索尼型号（WH-1000XM5 等）可能同样适用，欢迎反馈。

## 许可与声明

MIT（见 [LICENSE](LICENSE)）。Sony、WF-1000XM5 是 Sony Group Corporation 的商标；本项目为独立开源工具，与 Sony 无关联、未获其背书，仅对本机已配对设备做被动读取。
