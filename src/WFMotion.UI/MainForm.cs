using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using WFMotion.Output;
using WFMotion.Sources;

namespace WFMotion.UI
{
    public sealed class MainForm : Form
    {
        private readonly AppConfig _cfg;
        private readonly PipelineConfig _pcfg;
        private readonly PosePipeline _pipe;
        private readonly Timer _uiTimer = new Timer { Interval = 60 };

        private OpenTrackUdp _output;
        private HidSensor _hid;
        private IPoseSource _source;

        private readonly object _lock = new object();
        private readonly Queue<string> _rawLines = new Queue<string>();
        private long _frames;
        private double _rate;
        private double _lastT = -1, _rateStartT = -1;
        private int _rateFrames;
        private Euler _euler;
        private Quat _rel = Quat.Identity;
        private string _status = "未启动";

        // controls
        private ComboBox _cbSource;
        private NumericUpDown _nudListenPort, _nudReportId;
        private TextBox _txtFill;
        private Label _lblDevice, _lblRate, _lblYaw, _lblPitch, _lblRoll, _lblQuat;
        private TextBox _txtRaw;
        private ComboBox _cbKind;
        private NumericUpDown _nudYawOff, _nudPitchOff, _nudRollOff;
        private NumericUpDown _nudYawScale, _nudPitchScale, _nudRollScale;
        private CheckBox _chkYawInv, _chkPitchInv, _chkRollInv;
        private ComboBox _cbOrder;
        private NumericUpDown _nudSmoothing, _nudStationary, _nudDriftTau;
        private CheckBox _chkDrift;
        private CheckBox _chkBin, _chkJson;
        private NumericUpDown _nudBinPort, _nudJsonPort;
        private Button _btnStart, _btnRecenter;
        private ToolStripStatusLabel _statusLabel;

        public MainForm()
        {
            _cfg = AppConfig.Load();
            _pcfg = new PipelineConfig
            {
                Smoothing = (float)_cfg.Smoothing,
                StationaryDegPerSec = (float)_cfg.StationaryDegPerSec,
                StationaryDwellSeconds = _cfg.StationaryDwell,
                YawDriftTauSeconds = _cfg.DriftSuppression ? _cfg.DriftTau : 1e9
            };
            _pipe = new PosePipeline(_pcfg);

            Text = "WFMotion 调参 / 校准台";
            ClientSize = new Size(940, 700);
            MinimumSize = new Size(960, 740);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9F);

            BuildUi();
            LoadFromConfig();
            RebuildOutput();

            _uiTimer.Tick += (_, __) => RefreshUi();
            _uiTimer.Start();
            FormClosing += (_, __) => Shutdown();
        }

        // ------------------------------------------------------------------ UI
        private void BuildUi()
        {
            int lx = 12, rx = 476, w = 450;

            // ---- data source
            var gbSource = new GroupBox { Text = "数据源", Left = lx, Top = 10, Width = w, Height = 150 };
            gbSource.Controls.Add(new Label { Text = "来源", Left = 12, Top = 26, Width = 40 });
            _cbSource = new ComboBox { Left = 56, Top = 23, Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
            _cbSource.Items.AddRange(new object[] { "Sony HID (耳机传感器)", "UDP JSON", "合成测试" });
            gbSource.Controls.Add(_cbSource);

            gbSource.Controls.Add(new Label { Text = "UDP 端口", Left = 270, Top = 26, Width = 60 });
            _nudListenPort = Num(336, 23, 1, 65535, 4244);
            gbSource.Controls.Add(_nudListenPort);

            gbSource.Controls.Add(new Label { Text = "Report ID", Left = 12, Top = 58, Width = 62 });
            _nudReportId = Num(80, 55, 0, 255, 1);
            gbSource.Controls.Add(_nudReportId);
            gbSource.Controls.Add(new Label { Text = "Feature 填充", Left = 140, Top = 58, Width = 76 });
            _txtFill = new TextBox { Left = 222, Top = 55, Width = 56, Text = "FF" };
            gbSource.Controls.Add(_txtFill);

            _btnStart = new Button { Text = "开始", Left = 300, Top = 52, Width = 96, Height = 28 };
            _btnStart.Click += (_, __) => ToggleRun();
            gbSource.Controls.Add(_btnStart);

            _lblDevice = new Label { Left = 12, Top = 92, Width = 430, Height = 18, ForeColor = Color.DimGray, Text = "设备：—" };
            gbSource.Controls.Add(_lblDevice);
            _lblRate = new Label { Left = 12, Top = 114, Width = 430, Height = 18, ForeColor = Color.DimGray, Text = "帧率：—" };
            gbSource.Controls.Add(_lblRate);
            Controls.Add(gbSource);

            // ---- raw reports
            var gbRaw = new GroupBox { Text = "原始报文（每帧 14 字节：ReportID + 13 数据）", Left = lx, Top = 168, Width = w, Height = 210 };
            _txtRaw = new TextBox
            {
                Left = 10,
                Top = 22,
                Width = 430,
                Height = 178,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 9F),
                BackColor = Color.FromArgb(250, 250, 250)
            };
            gbRaw.Controls.Add(_txtRaw);
            Controls.Add(gbRaw);

            // ---- pipeline params
            var gbPipe = new GroupBox { Text = "管线参数", Left = lx, Top = 386, Width = w, Height = 170 };
            gbPipe.Controls.Add(new Label { Text = "平滑 (0.05-1)", Left = 12, Top = 28, Width = 90 });
            _nudSmoothing = Num(108, 25, 0.05m, 1m, 0.35m, 2);
            gbPipe.Controls.Add(_nudSmoothing);
            gbPipe.Controls.Add(new Label { Text = "静止阈值 °/s", Left = 210, Top = 28, Width = 86 });
            _nudStationary = Num(300, 25, 0.5m, 60m, 3m, 1);
            gbPipe.Controls.Add(_nudStationary);

            gbPipe.Controls.Add(new Label { Text = "漂移时间常数 s", Left = 12, Top = 60, Width = 100 });
            _nudDriftTau = Num(116, 57, 5m, 600m, 45m, 0);
            gbPipe.Controls.Add(_nudDriftTau);
            _chkDrift = new CheckBox { Text = "启用静止漂移抑制", Left = 210, Top = 58, Width = 150, Checked = true };
            gbPipe.Controls.Add(_chkDrift);

            _btnRecenter = new Button { Text = "回中 (Ctrl+Shift+F11)", Left = 12, Top = 96, Width = 190, Height = 30 };
            _btnRecenter.Click += (_, __) => { _pipe.Recenter(); SetStatus("已回中"); };
            gbPipe.Controls.Add(_btnRecenter);

            var btnSave = new Button { Text = "保存配置", Left = 210, Top = 96, Width = 92, Height = 30 };
            btnSave.Click += (_, __) => { ApplyToConfig(); _cfg.Save(); SetStatus("配置已保存到 " + AppConfig.DefaultPath); };
            gbPipe.Controls.Add(btnSave);
            var btnLoad = new Button { Text = "重新载入", Left = 308, Top = 96, Width = 92, Height = 30 };
            btnLoad.Click += (_, __) => { var c = AppConfig.Load(); CopyFrom(c); LoadFromConfig(); SetStatus("配置已重新载入"); };
            gbPipe.Controls.Add(btnLoad);

            gbPipe.Controls.Add(new Label
            {
                Left = 12,
                Top = 132,
                Width = 430,
                Height = 32,
                ForeColor = Color.DimGray,
                Text = "提示：先用单轴动作（只转头 / 只抬头）确认下面「字节映射」里哪个字段随之变化，再调正负号与比例。"
            });
            Controls.Add(gbPipe);

            // ---- pose
            var gbPose = new GroupBox { Text = "实时姿态（回中后）", Left = rx, Top = 10, Width = w, Height = 180 };
            _lblYaw = PoseLabel("Yaw", 12, 26);
            _lblPitch = PoseLabel("Pitch", 12, 62);
            _lblRoll = PoseLabel("Roll", 12, 98);
            gbPose.Controls.AddRange(new Control[] { _lblYaw, _lblPitch, _lblRoll });
            _lblQuat = new Label { Left = 12, Top = 140, Width = 430, Height = 20, ForeColor = Color.DimGray, Font = new Font("Consolas", 8.5F) };
            gbPose.Controls.Add(_lblQuat);
            Controls.Add(gbPose);

            // ---- mapping
            var gbMap = new GroupBox { Text = "字节映射（13 字节数据体的解算规则）", Left = rx, Top = 198, Width = w, Height = 250 };
            gbMap.Controls.Add(new Label { Text = "数值类型", Left = 12, Top = 26, Width = 60 });
            _cbKind = new ComboBox { Left = 74, Top = 23, Width = 150, DropDownStyle = ComboBoxStyle.DropDownList };
            _cbKind.Items.AddRange(new object[] { "int16 小端", "int16 大端", "float32 小端" });
            gbMap.Controls.Add(_cbKind);

            gbMap.Controls.Add(new Label { Text = "偏移", Left = 250, Top = 26, Width = 40 });
            _nudYawOff = Num(292, 23, 0, 12, 0); _nudPitchOff = Num(340, 23, 0, 12, 2); _nudRollOff = Num(388, 23, 0, 12, 4);
            gbMap.Controls.AddRange(new Control[] { _nudYawOff, _nudPitchOff, _nudRollOff });

            gbMap.Controls.Add(new Label { Text = "比例", Left = 12, Top = 62, Width = 40 });
            _nudYawScale = Num(56, 59, -1000m, 1000m, 0.01m, 3);
            _nudPitchScale = Num(140, 59, -1000m, 1000m, 0.01m, 3);
            _nudRollScale = Num(224, 59, -1000m, 1000m, 0.01m, 3);
            gbMap.Controls.AddRange(new Control[] { _nudYawScale, _nudPitchScale, _nudRollScale });

            _chkYawInv = new CheckBox { Text = "Yaw 反向", Left = 12, Top = 96, Width = 90 };
            _chkPitchInv = new CheckBox { Text = "Pitch 反向", Left = 110, Top = 96, Width = 96 };
            _chkRollInv = new CheckBox { Text = "Roll 反向", Left = 214, Top = 96, Width = 90 };
            gbMap.Controls.AddRange(new Control[] { _chkYawInv, _chkPitchInv, _chkRollInv });

            gbMap.Controls.Add(new Label { Text = "轴向排列", Left = 12, Top = 162, Width = 60 });
            _cbOrder = new ComboBox { Left = 76, Top = 159, Width = 96, DropDownStyle = ComboBoxStyle.DropDownList };
            _cbOrder.Items.AddRange(new object[] { "ABC", "ACB", "BAC", "BCA", "CAB", "CBA" });
            _cbOrder.SelectedIndex = 4;   // CAB = yaw←C, pitch←A, roll←B（XM5 实测）
            gbMap.Controls.Add(_cbOrder);
            gbMap.Controls.Add(new Label { Left = 186, Top = 162, Width = 250, ForeColor = Color.DimGray, Text = "A/B/C = 上面三个偏移对应的字段" });

            gbMap.Controls.Add(new Label
            {
                Left = 12,
                Top = 190,
                Width = 430,
                Height = 54,
                ForeColor = Color.DimGray,
                Text = "偏移 = 在 13 字节数据体里的起始位置（0 起算）。int16 时每个字段占 2 字节，float32 占 4 字节。\r\n" +
                       "把三个偏移分别指到「只随左右转变化」「只随抬头低头变化」「只随侧倾变化」的字段上，再按需改比例/反向。"
            });
            Controls.Add(gbMap);

            // ---- output
            var gbOut = new GroupBox { Text = "OpenTrack 输出", Left = rx, Top = 456, Width = w, Height = 140 };
            _chkBin = new CheckBox { Text = "二进制 UDP", Left = 12, Top = 26, Width = 100, Checked = true };
            _nudBinPort = Num(120, 23, 1, 65535, 4242);
            _chkJson = new CheckBox { Text = "JSON UDP", Left = 210, Top = 26, Width = 90 };
            _nudJsonPort = Num(306, 23, 1, 65535, 4243);
            gbOut.Controls.AddRange(new Control[] { _chkBin, _nudBinPort, _chkJson, _nudJsonPort });
            gbOut.Controls.Add(new Label
            {
                Left = 12,
                Top = 60,
                Width = 430,
                Height = 76,
                ForeColor = Color.DimGray,
                Text = "二进制：48 字节 double[6] = [0,0,0,yaw,pitch,roll]（与 PodMotion 相同，OpenTrack 可直接用现成 profile）。\r\n" +
                       "JSON：字段 euler_deg / quat_rel / quat_raw / rate_hz，便于脚本和 DAW 接入。"
            });
            Controls.Add(gbOut);

            _chkBin.CheckedChanged += (_, __) => RebuildOutput();
            _chkJson.CheckedChanged += (_, __) => RebuildOutput();
            _nudBinPort.ValueChanged += (_, __) => RebuildOutput();
            _nudJsonPort.ValueChanged += (_, __) => RebuildOutput();

            var strip = new StatusStrip();
            _statusLabel = new ToolStripStatusLabel("未启动");
            strip.Items.Add(_statusLabel);
            Controls.Add(strip);
        }

        private NumericUpDown Num(int left, int top, decimal min, decimal max, decimal value, int decimals = 0)
            => new NumericUpDown
            {
                Left = left,
                Top = top,
                Width = 84,
                Minimum = min,
                Maximum = max,
                Value = Math.Min(Math.Max(value, min), max),
                DecimalPlaces = decimals,
                Increment = decimals > 0 ? 0.05m : 1m
            };

        private static Label PoseLabel(string name, int left, int top) => new Label
        {
            Left = left,
            Top = top,
            Width = 430,
            Height = 34,
            Text = $"{name}: —",
            Font = new Font("Consolas", 16F, FontStyle.Bold)
        };

        // -------------------------------------------------------------- config
        private void LoadFromConfig()
        {
            _cbSource.SelectedIndex = _cfg.Source switch { "udp" => 1, "synthetic" => 2, _ => 0 };
            _nudListenPort.Value = _cfg.UdpListenPort;
            _nudReportId.Value = _cfg.ReportId;
            _txtFill.Text = _cfg.FeatureFill.ToString("X2");
            _cbKind.SelectedIndex = (int)_cfg.Map.Kind;
            _nudYawOff.Value = _cfg.Map.YawOffset;
            _nudPitchOff.Value = _cfg.Map.PitchOffset;
            _nudRollOff.Value = _cfg.Map.RollOffset;
            _nudYawScale.Value = Clamp((decimal)_cfg.Map.YawScale, _nudYawScale);
            _nudPitchScale.Value = Clamp((decimal)_cfg.Map.PitchScale, _nudPitchScale);
            _nudRollScale.Value = Clamp((decimal)_cfg.Map.RollScale, _nudRollScale);
            _chkYawInv.Checked = _cfg.Map.YawInvert;
            _chkPitchInv.Checked = _cfg.Map.PitchInvert;
            _chkRollInv.Checked = _cfg.Map.RollInvert;
            _cbOrder.SelectedItem = string.IsNullOrEmpty(_cfg.Map.ChannelOrder) ? "CAB" : _cfg.Map.ChannelOrder;
            if (_cbOrder.SelectedIndex < 0) _cbOrder.SelectedIndex = 4;
            _nudSmoothing.Value = Clamp((decimal)_cfg.Smoothing, _nudSmoothing);
            _nudStationary.Value = Clamp((decimal)_cfg.StationaryDegPerSec, _nudStationary);
            _nudDriftTau.Value = Clamp((decimal)_cfg.DriftTau, _nudDriftTau);
            _chkDrift.Checked = _cfg.DriftSuppression;
            _chkBin.Checked = _cfg.OutputBinary;
            _chkJson.Checked = _cfg.OutputJson;
            _nudBinPort.Value = _cfg.BinPort;
            _nudJsonPort.Value = _cfg.JsonPort;
        }

        private static decimal Clamp(decimal v, NumericUpDown n) => Math.Min(Math.Max(v, n.Minimum), n.Maximum);

        private void ApplyToConfig()
        {
            _cfg.Source = _cbSource.SelectedIndex switch { 1 => "udp", 2 => "synthetic", _ => "hid" };
            _cfg.UdpListenPort = (int)_nudListenPort.Value;
            _cfg.ReportId = (int)_nudReportId.Value;
            byte.TryParse(_txtFill.Text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte fill);
            _cfg.FeatureFill = fill;
            _cfg.Map.Kind = (ValueKind)_cbKind.SelectedIndex;
            _cfg.Map.YawOffset = (int)_nudYawOff.Value;
            _cfg.Map.PitchOffset = (int)_nudPitchOff.Value;
            _cfg.Map.RollOffset = (int)_nudRollOff.Value;
            _cfg.Map.YawScale = (double)_nudYawScale.Value;
            _cfg.Map.PitchScale = (double)_nudPitchScale.Value;
            _cfg.Map.RollScale = (double)_nudRollScale.Value;
            _cfg.Map.YawInvert = _chkYawInv.Checked;
            _cfg.Map.PitchInvert = _chkPitchInv.Checked;
            _cfg.Map.RollInvert = _chkRollInv.Checked;
            _cfg.Map.ChannelOrder = (_cbOrder.SelectedItem as string) ?? "CAB";
            _cfg.Smoothing = (double)_nudSmoothing.Value;
            _cfg.StationaryDegPerSec = (double)_nudStationary.Value;
            _cfg.DriftTau = (double)_nudDriftTau.Value;
            _cfg.DriftSuppression = _chkDrift.Checked;
            _cfg.OutputBinary = _chkBin.Checked;
            _cfg.OutputJson = _chkJson.Checked;
            _cfg.BinPort = (int)_nudBinPort.Value;
            _cfg.JsonPort = (int)_nudJsonPort.Value;

            _pcfg.Smoothing = (float)_cfg.Smoothing;
            _pcfg.StationaryDegPerSec = (float)_cfg.StationaryDegPerSec;
            _pcfg.YawDriftTauSeconds = _cfg.DriftSuppression ? _cfg.DriftTau : 1e9;
        }

        private void CopyFrom(AppConfig other)
        {
            _cfg.Source = other.Source;
            _cfg.UdpListenPort = other.UdpListenPort;
            _cfg.Map = other.Map;
            _cfg.Smoothing = other.Smoothing;
            _cfg.OutputBinary = other.OutputBinary;
            _cfg.OutputJson = other.OutputJson;
            _cfg.BinPort = other.BinPort;
            _cfg.JsonPort = other.JsonPort;
            _cfg.DriftSuppression = other.DriftSuppression;
            _cfg.DriftTau = other.DriftTau;
        }

        private void RebuildOutput()
        {
            try { _output?.Dispose(); } catch { }
            bool bin = _chkBin.Checked, json = _chkJson.Checked;
            if (!bin && !json) { _output = null; return; }
            _output = new OpenTrackUdp((int)_nudBinPort.Value, (int)_nudJsonPort.Value, bin, json);
        }

        // ---------------------------------------------------------------- run
        private void ToggleRun()
        {
            if (_source != null || _hid != null) { Stop(); return; }

            ApplyToConfig();
            _pipe.Recenter();
            InterlockedSetFrames(0);

            try
            {
                switch (_cbSource.SelectedIndex)
                {
                    case 1:
                        var udp = new UdpJsonSource((int)_nudListenPort.Value);
                        udp.PoseReceived += OnPose;
                        udp.Start();
                        _source = udp;
                        _lblDevice.Text = $"设备：UDP :{_nudListenPort.Value}";
                        break;

                    case 2:
                        var syn = new SyntheticSource(50);
                        syn.PoseReceived += OnPose;
                        syn.Start();
                        _source = syn;
                        _lblDevice.Text = "设备：合成测试（正弦扫掠）";
                        break;

                    default:
                        byte.TryParse(_txtFill.Text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte fill);
                        var hid = new HidSensor(_cfg.SonyVid, (byte)_nudReportId.Value, fill);
                        hid.ReportReceived += OnHidReport;
                        if (!hid.Start(out string err))
                        {
                            MessageBox.Show(this, err, "无法启动 HID 传感器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            SetStatus(err);
                            return;
                        }
                        _hid = hid;
                        _lblDevice.Text = "设备：" + hid.DevicePath;
                        if (!hid.Enabled) SetStatus("已连接，但 Feature Report 写入失败（设备可能不会推报文）");
                        break;
                }

                _btnStart.Text = "停止";
                SetStatus("运行中");
            }
            catch (Exception ex)
            {
                SetStatus("启动失败：" + ex.Message);
                Stop();
            }
        }

        private void Stop()
        {
            try { _source?.Stop(); _source?.Dispose(); } catch { }
            _source = null;
            try { _hid?.Dispose(); } catch { }
            _hid = null;
            _btnStart.Text = "开始";
            SetStatus("已停止");
        }

        private void Shutdown()
        {
            _uiTimer.Stop();
            Stop();
            try { _output?.Dispose(); } catch { }
        }

        // ------------------------------------------------------------- events
        private void OnHidReport(byte[] frame, double t)
        {
            ApplyLiveParams();
            lock (_lock)
            {
                _frames++;
                _rateFrames++;
                if (_rateStartT < 0) { _rateStartT = t; _rateFrames = 0; }
                else if (t - _rateStartT >= 1.0)
                {
                    _rate = _rateFrames / (t - _rateStartT);
                    _rateStartT = t;
                    _rateFrames = 0;
                }
                _rawLines.Enqueue($"{t,7:F2}s  {Hex(frame)}");
                while (_rawLines.Count > 12) _rawLines.Dequeue();

                if (_cfg.Map.TryDecode(frame, out double yaw, out double pitch, out double roll))
                {
                    var q = Quat.FromEulerDeg(yaw, pitch, roll);
                    if (_pipe.TryProcess(q, t, out var e, out var rel))
                    {
                        _euler = e;
                        _rel = rel;
                        _output?.Send(e, rel, q, t * 1000.0, _frames, "sony-hid", _rate);
                    }
                }
            }
        }

        private void OnPose(Quat q, double t)
        {
            ApplyLiveParams();
            lock (_lock)
            {
                _frames++;
                if (_pipe.TryProcess(q, t, out var e, out var rel))
                {
                    _euler = e;
                    _rel = rel;
                    _output?.Send(e, rel, q, t * 1000.0, _frames, _cfg.Source, _rate);
                }
                if (_rawLines.Count > 12) _rawLines.Dequeue();
                _rawLines.Enqueue($"{t,7:F2}s  quat {q}");
            }
        }

        private void ApplyLiveParams()
        {
            _pcfg.Smoothing = (float)_nudSmoothing.Value;
            _pcfg.StationaryDegPerSec = (float)_nudStationary.Value;
            _pcfg.YawDriftTauSeconds = _chkDrift.Checked ? (double)_nudDriftTau.Value : 1e9;
            _cfg.Map.Kind = (ValueKind)_cbKind.SelectedIndex;
            _cfg.Map.YawOffset = (int)_nudYawOff.Value;
            _cfg.Map.PitchOffset = (int)_nudPitchOff.Value;
            _cfg.Map.RollOffset = (int)_nudRollOff.Value;
            _cfg.Map.YawScale = (double)_nudYawScale.Value;
            _cfg.Map.PitchScale = (double)_nudPitchScale.Value;
            _cfg.Map.RollScale = (double)_nudRollScale.Value;
            _cfg.Map.YawInvert = _chkYawInv.Checked;
            _cfg.Map.PitchInvert = _chkPitchInv.Checked;
            _cfg.Map.RollInvert = _chkRollInv.Checked;
            _cfg.Map.ChannelOrder = (_cbOrder.SelectedItem as string) ?? "CAB";
        }

        private void RefreshUi()
        {
            lock (_lock)
            {
                _lblYaw.Text = $"Yaw:   {_euler.Yaw,8:F2} °";
                _lblPitch.Text = $"Pitch: {_euler.Pitch,8:F2} °";
                _lblRoll.Text = $"Roll:  {_euler.Roll,8:F2} °";
                _lblQuat.Text = $"quat_rel {_rel}   frames={_frames}";
                _txtRaw.Text = string.Join(Environment.NewLine, _rawLines);
                _lblRate.Text = $"帧率：{_rate:F1} Hz    累计帧：{_frames}"
                              + (_hid != null ? $"    Feature 启用：{(_hid.Enabled ? "是" : "否")}" : "");
            }
        }

        private void SetStatus(string s)
        {
            _status = s;
            _statusLabel.Text = s;
        }

        private void InterlockedSetFrames(long v) => System.Threading.Interlocked.Exchange(ref _frames, v);

        private static string Hex(byte[] b)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < b.Length; i++) { sb.Append(b[i].ToString("X2")); if (i < b.Length - 1) sb.Append(' '); }
            return sb.ToString();
        }
    }
}



