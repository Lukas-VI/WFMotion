# Changelog

## v0.1.0 — 2026-12-08

首个可用版本：Sony WF-1000XM5 → Windows 11 → OpenTrack 头追。

### 新增
- **HID 传感器数据源**：直接读取耳机通过标准蓝牙 HID（Usage Page `0x20` / Usage `0xE1`，Report ID 1）推送的 25 Hz、14 字节姿态报文。
- **图形界面（单窗口）**：注视点可视化、灵敏度/视野/平滑/死区/反向、OpenTrack 二进制与 JSON 双输出、CSV 录制、设置持久化。
- **命令行管线**：`--source hid|synthetic|udp`，姿态滤波、回中热键（Ctrl+Shift+F11）、静止漂移抑制。
- **打包脚本**：`Package.ps1` 生成自包含单文件 `WFMotion.exe` 与 `WFMotion-win64.zip`；`安装到开始菜单.cmd` 一键安装。
- **逆向工具**（`tools/`）：SDP/BLE 侦察、RFCOMM 逐通道探针、MDR 帧探针、HID 读写与 Feature 扫描、手机 btsnoop 分析器。

### 实测结论（已固化为默认值）
- 数据体 = 3 × `int16` LE（偏移 0/2/4），单位 ≈ 0.01°。
- 轴映射：`yaw←C(偏移4)`、`pitch←A(偏移0)`、`roll←B(偏移2)`；Yaw 与 Roll 需反向。
- 使能：主机写 40 字节 Feature Report（Report ID 1，填充 `0xFF`）后设备开始推流。
- Windows 侧一次性准备：重新配对以重建 HID 集合 + 把「HID 自定义传感器」改成「符合 HID 标准的设备」驱动。
