using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Text;
using System.Windows.Forms;
using WFMotion.Output;

namespace WFMotion.UI
{
    /// <summary>
    /// WFMotion 控制台：一个窗口搞定「看姿态 / 调手感 / 回中 / 输出 OpenTrack」。
    ///
    /// 轴映射已按实测固化（字段偏移 0/2/4 → yaw←C、pitch←A、roll←B，Yaw 与 Roll 反向），
    /// 界面上只留体验相关的旋钮：灵敏度、视野、平滑、死区、自动缩放。
    /// </summary>
    public sealed class MainWindow : Form
    {
        // ---- 实测固定的解算常量
        private const int OffsetA = 0, OffsetB = 2, OffsetC = 4;
        private const double BaseScale = 0.01;   // 原始单位 -> 度

        private readonly AppConfig _cfg;
        private readonly object _lock = new object();
        private readonly Timer _timer = new Timer { Interval = 40 };

        private HidSensor _hid;
        private StreamWriter _csv;

        private byte[] _lastFrame;
        private long _frames;
        private double _rate, _rateStartT = -1;
        private int _rateFrames;
        private double _rawYaw, _rawPitch, _rawRoll;   // 未平滑
        private double _yaw, _pitch, _roll;            // 显示用（已减参考 + 平滑 + 死区）
        private double _absYaw, _absPitch, _absRoll;   // 本帧的绝对解算值（未减参考）
        private double _refYaw, _refPitch, _refRoll;   // 回中参考
        private double _lpYaw, _lpPitch, _lpRoll;      // 慢速低通（估计漂移）
        private double _lpT = -1;
        private bool _hasRef;
        private bool _alive;

        // 自动缩放用的实测幅度
        private double _minA = double.MaxValue, _maxA = double.MinValue;
        private double _minB = double.MaxValue, _maxB = double.MinValue;
        private double _minC = double.MaxValue, _maxC = double.MinValue;

        private Panel _canvas;
        private NumericUpDown _nudSens, _nudFov, _nudSmooth, _nudDead, _nudDrift;
        private CheckBox _chkAuto, _chkInvYaw, _chkInvRoll, _chkInvPitch;
        private CheckBox _chkBin, _chkJson;
        private NumericUpDown _nudBinPort, _nudJsonPort;
        private Button _btnRun, _btnCenter, _btnSave, _btnRec;
        private Label _lblState, _lblRaw;
        private ToolStripStatusLabel _bar;

        private OpenTrackUdp _out;

        private readonly bool _autoStart;

        public MainWindow(bool autoStart = false)
        {
            _autoStart = autoStart;
            _cfg = AppConfig.Load();

            Text = "WFMotion — Sony WF-1000XM5 头追控制台";
            ClientSize = new Size(996, 640);
            MinimumSize = new Size(1016, 680);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = Color.FromArgb(28, 28, 30);

            BuildUi();
            LoadConfig();
            RebuildOutput();

            _timer.Tick += (_, __) => Tick();
            _timer.Start();
            FormClosing += (_, __) => Shutdown();

            // 双击启动后把窗口顶到最前：有时它会被其它窗口挡住，看起来像"没打开"
            Shown += (_, __) =>
            {
                TopMost = true;
                Activate();
                BringToFront();
                TopMost = false;
                SetBar(_hid == null ? "就绪：点「开始」读取耳机传感器" : "运行中");
                if (_autoStart) _btnRun.PerformClick();
            };
        }

        // ------------------------------------------------------------------ UI
        private void BuildUi()
        {
            _canvas = new Panel
            {
                Left = 12,
                Top = 10,
                Width = 620,
                Height = 466,
                BackColor = Color.Black,
                BorderStyle = BorderStyle.FixedSingle
            };
            _canvas.Paint += CanvasPaint;
            Controls.Add(_canvas);

            _btnRun = Btn("开始", 12, 484, 112, (_, __) => ToggleRun());
            _btnCenter = Btn("回中", 132, 484, 100, (_, __) => { Recenter(); SetBar("已回中"); });
            _btnSave = Btn("保存设置", 240, 484, 112, (_, __) => SaveConfig());
            _btnRec = Btn("录制 CSV", 360, 484, 112, (_, __) => ToggleRecord());

            // ---------------- 体验设置
            var gbFeel = new GroupBox { Text = "体验设置（轴映射已固定：yaw←C / pitch←A / roll←B）", Left = 644, Top = 10, Width = 340, Height = 216, ForeColor = Color.Gainsboro };
            gbFeel.Controls.Add(Lbl("灵敏度", 12, 30));
            _nudSens = Num(78, 27, 0.1m, 10m, 1.0m, 2);
            gbFeel.Controls.Add(_nudSens);
            gbFeel.Controls.Add(Lbl("× 原始量", 168, 30, 80));

            gbFeel.Controls.Add(Lbl("视野半径 °", 12, 64));
            _nudFov = Num(96, 61, 10m, 180m, 45m, 0);
            gbFeel.Controls.Add(_nudFov);

            gbFeel.Controls.Add(Lbl("显示平滑", 12, 98));
            _nudSmooth = Num(96, 95, 0.02m, 1m, 0.15m, 2);
            gbFeel.Controls.Add(_nudSmooth);

            gbFeel.Controls.Add(Lbl("死区 °", 12, 132));
            _nudDead = Num(96, 129, 0m, 10m, 0.25m, 2);
            gbFeel.Controls.Add(_nudDead);

            gbFeel.Controls.Add(Lbl("漂移补偿 s", 12, 164));
            _nudDrift = Num(96, 161, 0m, 120m, 20m, 0);
            gbFeel.Controls.Add(_nudDrift);

            _chkAuto = new CheckBox { Text = "自动缩放", Left = 196, Top = 166, Width = 96, ForeColor = Color.Gainsboro };
            gbFeel.Controls.Add(_chkAuto);

            _chkInvYaw = new CheckBox { Text = "Yaw 反向", Left = 112, Top = 190, Width = 96, ForeColor = Color.Gainsboro };
            gbFeel.Controls.Add(_chkInvYaw);
            _chkInvRoll = new CheckBox { Text = "Roll 反向", Left = 212, Top = 190, Width = 96, ForeColor = Color.Gainsboro };
            gbFeel.Controls.Add(_chkInvRoll);
            _chkInvPitch = new CheckBox { Text = "Pitch 反向", Left = 12, Top = 190, Width = 96, ForeColor = Color.Gainsboro };
            gbFeel.Controls.Add(_chkInvPitch);

            gbFeel.Controls.Add(new Label
            {
                Left = 320,
                Top = 192,
                Width = 10,
                Height = 10,
                Text = ""
            });
            Controls.Add(gbFeel);

            // ---------------- 输出
            var gbOut = new GroupBox { Text = "OpenTrack 输出", Left = 644, Top = 234, Width = 340, Height = 116, ForeColor = Color.Gainsboro };
            _chkBin = new CheckBox { Text = "二进制 UDP", Left = 12, Top = 28, Width = 100, ForeColor = Color.Gainsboro };
            _nudBinPort = Num(118, 25, 1, 65535, 4242);
            _chkJson = new CheckBox { Text = "JSON UDP", Left = 12, Top = 60, Width = 90, ForeColor = Color.Gainsboro };
            _nudJsonPort = Num(118, 57, 1, 65535, 4243);
            gbOut.Controls.AddRange(new Control[] { _chkBin, _nudBinPort, _chkJson, _nudJsonPort });
            gbOut.Controls.Add(new Label
            {
                Left = 200,
                Top = 28,
                Width = 130,
                Height = 60,
                ForeColor = Color.DimGray,
                Text = "二进制 48 字节\r\ndouble[6]\r\n(与 PodMotion 相同)"
            });
            Controls.Add(gbOut);

            _chkBin.CheckedChanged += (_, __) => RebuildOutput();
            _chkJson.CheckedChanged += (_, __) => RebuildOutput();
            _nudBinPort.ValueChanged += (_, __) => RebuildOutput();
            _nudJsonPort.ValueChanged += (_, __) => RebuildOutput();

            // ---------------- 状态
            var gbStat = new GroupBox { Text = "状态", Left = 644, Top = 358, Width = 340, Height = 160, ForeColor = Color.Gainsboro };
            _lblState = new Label { Left = 12, Top = 24, Width = 316, Height = 92, ForeColor = Color.Gainsboro };
            _lblRaw = new Label { Left = 12, Top = 118, Width = 316, Height = 32, ForeColor = Color.DimGray, Font = new Font("Consolas", 8.5F) };
            gbStat.Controls.AddRange(new Control[] { _lblState, _lblRaw });
            Controls.Add(gbStat);

            var strip = new StatusStrip { BackColor = Color.FromArgb(45, 45, 50) };
            _bar = new ToolStripStatusLabel("就绪：点「开始」读取耳机传感器") { ForeColor = Color.Gainsboro };
            strip.Items.Add(_bar);
            Controls.Add(strip);
        }

        private static Label Lbl(string text, int left, int top, int width = 70) =>
            new Label { Text = text, Left = left, Top = top, Width = width, ForeColor = Color.Gainsboro };

        private Button Btn(string text, int left, int top, int width, EventHandler onClick)
        {
            var b = new Button { Text = text, Left = left, Top = top, Width = width, Height = 34 };
            b.Click += onClick;
            Controls.Add(b);
            return b;
        }

        private NumericUpDown Num(int left, int top, decimal min, decimal max, decimal value, int decimals = 0)
            => new NumericUpDown
            {
                Left = left,
                Top = top,
                Width = 84,
                Minimum = min,
                Maximum = max,
                DecimalPlaces = decimals,
                Increment = decimals > 0 ? 0.05m : 1m,
                Value = Math.Min(Math.Max(value, min), max)
            };

        // -------------------------------------------------------------- config
        private void LoadConfig()
        {
            _nudSens.Value = Clamp((decimal)_cfg.Sensitivity, _nudSens);
            _nudFov.Value = Clamp((decimal)_cfg.FieldOfView, _nudFov);
            _nudSmooth.Value = Clamp((decimal)_cfg.DisplaySmoothing, _nudSmooth);
            _nudDead.Value = Clamp((decimal)_cfg.Deadband, _nudDead);
            _nudDrift.Value = Clamp((decimal)_cfg.DriftTau, _nudDrift);
            _chkAuto.Checked = _cfg.AutoScale;
            _chkInvYaw.Checked = _cfg.InvertYaw;
            _chkInvPitch.Checked = _cfg.InvertPitch;
            _chkInvRoll.Checked = _cfg.InvertRoll;
            _chkBin.Checked = _cfg.OutputBinary;
            _chkJson.Checked = _cfg.OutputJson;
            _nudBinPort.Value = _cfg.BinPort;
            _nudJsonPort.Value = _cfg.JsonPort;
        }

        private static decimal Clamp(decimal v, NumericUpDown n) => Math.Min(Math.Max(v, n.Minimum), n.Maximum);

        private void Collect()
        {
            _cfg.Sensitivity = (double)_nudSens.Value;
            _cfg.FieldOfView = (double)_nudFov.Value;
            _cfg.DisplaySmoothing = (double)_nudSmooth.Value;
            _cfg.Deadband = (double)_nudDead.Value;
            _cfg.DriftTau = (double)_nudDrift.Value;
            _cfg.AutoScale = _chkAuto.Checked;
            _cfg.InvertYaw = _chkInvYaw.Checked;
            _cfg.InvertPitch = _chkInvPitch.Checked;
            _cfg.InvertRoll = _chkInvRoll.Checked;
            _cfg.OutputBinary = _chkBin.Checked;
            _cfg.OutputJson = _chkJson.Checked;
            _cfg.BinPort = (int)_nudBinPort.Value;
            _cfg.JsonPort = (int)_nudJsonPort.Value;
        }

        private void SaveConfig()
        {
            Collect();
            string err = _cfg.TrySave();
            if (err == null) SetBar("设置已保存：" + AppConfig.DefaultPath);
            else
            {
                SetBar("保存失败：" + err);
                MessageBox.Show(this, "保存设置失败：\r\n\r\n" + err + "\r\n\r\n路径：" + AppConfig.DefaultPath,
                                "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void RebuildOutput()
        {
            try { _out?.Dispose(); } catch { }
            _out = null;
            if (!_chkBin.Checked && !_chkJson.Checked) return;
            _out = new OpenTrackUdp((int)_nudBinPort.Value, (int)_nudJsonPort.Value, _chkBin.Checked, _chkJson.Checked);
        }

        // ---------------------------------------------------------------- run
        private void ToggleRun()
        {
            Log("ToggleRun entered, hid=" + (_hid != null));
            if (_hid != null) { Stop(); return; }

            Collect();
            Recenter();
            _frames = 0;
            _rateStartT = -1;
            _rateFrames = 0;

            var hid = new HidSensor(_cfg.SonyVid, (byte)_cfg.ReportId, _cfg.FeatureFill);
            hid.ReportReceived += OnReport;

            if (!hid.Start(out string err))
            {
                Log("Start failed: " + err);
                MessageBox.Show(this, err, "读不到耳机传感器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                SetBar("启动失败");
                return;
            }

            _hid = hid;
            Log($"HID started, enabled={hid.Enabled}, path={hid.DevicePath}");
            _btnRun.Text = "停止";
            SetBar(hid.Enabled ? "运行中：25 Hz 头姿 → OpenTrack" : "已连接，但 Feature 写入失败（可能不会推报文）");
        }

        private void Stop()
        {
            try { _hid?.Dispose(); } catch { }
            _hid = null;
            _btnRun.Text = "开始";
            _alive = false;
            SetBar("已停止");
        }

        private void Shutdown()
        {
            _timer.Stop();
            Stop();
            ToggleRecord(forceStop: true);
            try { _out?.Dispose(); } catch { }
        }

        private void Recenter()
        {
            _refYaw = _absYaw;
            _refPitch = _absPitch;
            _refRoll = _absRoll;
            _hasRef = true;
            _yaw = _pitch = _roll = 0;
            _rawYaw = _rawPitch = _rawRoll = 0;
            _minA = _minB = _minC = double.MaxValue;
            _maxA = _maxB = _maxC = double.MinValue;
        }

        // -------------------------------------------------------------- decode
        private void OnReport(byte[] frame, double t)
        {
            lock (_lock)
            {
                if (frame == null || frame.Length < 1 + 6) return;
                _lastFrame = frame;
                _frames++;
                if (_rateStartT < 0) _rateStartT = t;
                else if (t - _rateStartT >= 1.0)
                {
                    _rate = _rateFrames / (t - _rateStartT);
                    _rateStartT = t;
                    _rateFrames = 0;
                }
                _rateFrames++;
                _alive = true;

                int body = 1;   // report[0] = report id
                short a = BitConverter.ToInt16(frame, body + OffsetA);
                short b = BitConverter.ToInt16(frame, body + OffsetB);
                short c = BitConverter.ToInt16(frame, body + OffsetC);

                TrackStats(a, b, c);

                double scale = BaseScale * (double)_nudSens.Value;
                if (_chkAuto.Checked)
                {
                    scale = BaseScale * ComputeAutoScale(c);
                }

                // 固定映射：yaw←C、pitch←A、roll←B
                double yaw = c * scale * (_chkInvYaw.Checked ? -1 : 1);
                double pitch = a * scale * (_chkInvPitch.Checked ? -1 : 1);
                double roll = b * scale * (_chkInvRoll.Checked ? -1 : 1);

                // 慢速低通估计漂移（不动时把直流分量吃掉），时间常数 0 = 关闭
                double tau = (double)_nudDrift.Value;
                if (tau > 0.5)
                {
                    double dt = _lpT < 0 ? 0.04 : Math.Max(0.001, Math.Min(0.5, t - _lpT));
                    double k = dt / tau;
                    _lpYaw += (yaw - _lpYaw) * k;
                    _lpPitch += (pitch - _lpPitch) * k;
                    _lpRoll += (roll - _lpRoll) * k;
                }
                _lpT = t;
                yaw -= _lpYaw;
                pitch -= _lpPitch;
                roll -= _lpRoll;

                _absYaw = yaw; _absPitch = pitch; _absRoll = roll;
                if (!_hasRef) { _refYaw = yaw; _refPitch = pitch; _refRoll = roll; _hasRef = true; }

                // 相对回中参考（yaw 折到 ±180）
                yaw = Wrap180(yaw - _refYaw);
                pitch -= _refPitch;
                roll -= _refRoll;

                double db = (double)_nudDead.Value;
                if (Math.Abs(yaw) < db) yaw = 0;
                if (Math.Abs(pitch) < db) pitch = 0;
                if (Math.Abs(roll) < db) roll = 0;

                double fov = Math.Max(5.0, (double)_nudFov.Value);
                _rawYaw = Math.Max(-fov, Math.Min(fov, yaw));
                _rawPitch = Math.Max(-fov, Math.Min(fov, pitch));
                _rawRoll = Math.Max(-fov, Math.Min(fov, roll));

                double alpha = Math.Max(0.02, Math.Min(1.0, (double)_nudSmooth.Value));
                _yaw += (_rawYaw - _yaw) * alpha;
                _pitch += (_rawPitch - _pitch) * alpha;
                _roll += (_rawRoll - _roll) * alpha;

                _csv?.WriteLine($"{t:F3},{a},{b},{c},{yaw:F3},{pitch:F3},{roll:F3}");

                if (_frames == 1) Log($"first frame len={frame.Length}; out={(_out != null)}; scale={scale:F4}");
                // 输出给 OpenTrack（与 PodMotion 相同：48 字节 double[6] = [0,0,0,yaw,pitch,roll]）
                if (_out != null)
                {
                    var q = Quat.FromEulerDeg(_yaw, _pitch, _roll);
                    try { _out.Send(new Euler(_yaw, _pitch, _roll), q, q, t * 1000.0, _frames, "sony-hid", _rate); }
                    catch (Exception ex) { if (_frames < 3) Log("send failed: " + ex.Message); }
                }
            }
        }

        private static double Wrap180(double deg)
        {
            while (deg > 180) deg -= 360;
            while (deg < -180) deg += 360;
            return deg;
        }

        private void TrackStats(double a, double b, double c)
        {
            if (a < _minA) _minA = a; if (a > _maxA) _maxA = a;
            if (b < _minB) _minB = b; if (b > _maxB) _maxB = b;
            if (c < _minC) _minC = c; if (c > _maxC) _maxC = c;
        }

        private double ComputeAutoScale(double c)
        {
            double range = _maxC - _minC;
            if (c < double.MaxValue && range > 1) return (FieldHalfFov) / (range / 2.0);
            return 1.0;
        }

        private double FieldHalfFov => Math.Max(5.0, (double)_nudFov.Value);

        private void ToggleRecord(bool forceStop = false)
        {
            if (_csv != null || forceStop)
            {
                try { _csv?.Flush(); _csv?.Dispose(); } catch { }
                _csv = null;
                _btnRec.Text = "录制 CSV";
                if (!forceStop) SetBar("录制已停止");
                return;
            }
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "WFMotion");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"wfmotion-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
                _csv = new StreamWriter(path, false) { AutoFlush = true };
                _csv.WriteLine("t,a,b,c,yaw,pitch,roll");
                _btnRec.Text = "停止录制";
                SetBar("录制中：" + path);
            }
            catch (Exception ex) { SetBar("录制失败：" + ex.Message); }
        }

        // --------------------------------------------------------------- paint
        private void CanvasPaint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int w = _canvas.Width, h = _canvas.Height;
            int cx = w / 2, cy = h / 2;

            using (var grid = new Pen(Color.FromArgb(36, 36, 40)))
            {
                for (int x = 0; x <= w; x += 40) g.DrawLine(grid, x, 0, x, h);
                for (int y = 0; y <= h; y += 40) g.DrawLine(grid, 0, y, w, y);
            }
            using (var axis = new Pen(Color.FromArgb(66, 66, 74)))
            {
                g.DrawLine(axis, cx, 0, cx, h);
                g.DrawLine(axis, 0, cy, w, cy);
            }
            using (var ring = new Pen(Color.FromArgb(60, 90, 140)))
            {
                g.DrawEllipse(ring, cx - w / 4f, cy - w / 4f, w / 2f, w / 2f);
                g.DrawEllipse(ring, cx - w / 2f + 6, cy - w / 2f + 6, w - 12, w - 12);
            }

            double fov = Math.Max(5.0, (double)_nudFov.Value);
            double nx = Math.Max(-1, Math.Min(1, _yaw / fov));
            double ny = Math.Max(-1, Math.Min(1, _pitch / fov));
            int px = (int)(cx + nx * (w / 2.0 - 18));
            int py = (int)(cy - ny * (h / 2.0 - 18));

            var st = g.Save();
            g.TranslateTransform(px, py);
            g.RotateTransform((float)-_roll);
            using (var horizon = new Pen(Color.FromArgb(95, 125, 165), 1.4f))
            {
                g.DrawLine(horizon, -70, 0, 70, 0);
                g.DrawLine(horizon, 0, -16, 0, 16);
            }
            g.Restore(st);

            using (var glow = new SolidBrush(Color.FromArgb(55, 255, 80, 80)))
                g.FillEllipse(glow, px - 15, py - 15, 30, 30);
            using (var dot = new SolidBrush(Color.FromArgb(255, 92, 92)))
                g.FillEllipse(dot, px - 5, py - 5, 10, 10);

            using var f = new Font("Consolas", 11F);
            using var txt = new SolidBrush(Color.Gainsboro);
            g.DrawString($"yaw {_yaw,7:F1}°    pitch {_pitch,7:F1}°    roll {_roll,6:F1}°", f, txt, 12, 10);

            string hint = _alive ? "实时" : "点「开始」读取耳机传感器";
            using var hb = new SolidBrush(_alive ? Color.FromArgb(120, 200, 120) : Color.FromArgb(200, 140, 120));
            g.DrawString(hint, f, hb, 12, h - 30);
        }

        private void Tick()
        {
            lock (_lock)
            {
                _lblState.Text =
                    $"帧率      {_rate:F1} Hz\r\n" +
                    $"累计帧    {_frames}\r\n" +
                    $"设备      {(_hid?.DevicePath != null ? "Sony HID (054C)" : "—")}\r\n" +
                    $"自动缩放  {(_chkAuto.Checked ? "开（按实测幅度）" : "关")}";
                if (_lastFrame != null)
                    _lblRaw.Text = "raw: " + BitConverter.ToString(_lastFrame).Replace("-", " ");
            }
            _canvas.Invalidate();
        }

        private static readonly string RunLog = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WFMotion", "run.log");

        private static void Log(string s)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RunLog));
                File.AppendAllText(RunLog, $"[{DateTime.Now:HH:mm:ss.fff}] {s}{Environment.NewLine}");
            }
            catch { }
        }

        private void SetBar(string s) => _bar.Text = s;
    }
}










