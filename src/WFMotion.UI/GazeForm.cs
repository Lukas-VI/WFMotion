using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using WFMotion.Sources;

namespace WFMotion.UI
{
    /// <summary>
    /// 注视点可视化调轴窗口：把解算出来的 Yaw/Pitch 画成一个会走的注视点，
    /// 同时给出「每个候选字段」的实时统计，用来判断哪一路才是真正的角度量。
    /// </summary>
    public sealed class GazeForm : Form
    {
        private sealed class FieldStat
        {
            public int Offset;
            public string Kind;
            public double Value;
            public double Min = double.MaxValue, Max = double.MinValue;
            public double AbsDiffEma;
            public double Scale = 1.0;
            public bool Invert;
        }

        private readonly AppConfig _cfg;
        private readonly object _lock = new object();
        private readonly Timer _timer = new Timer { Interval = 40 };

        private HidSensor _hid;
        private IPoseSource _source;

        private byte[] _lastFrame;
        private double _t;
        private long _frames;
        private double _rate, _rateStartT = -1;
        private int _rateFrames;

        // decoded + displayed
        private double _yaw, _pitch, _roll;
        private double _dotX, _dotY, _dotRoll;
        private bool _decoding;

        // inspector
        private readonly List<FieldStat> _fields = new List<FieldStat>();
        private readonly StringBuilder _status = new StringBuilder();

        // controls
        private Panel _canvas;
        private ComboBox _cbSource;
        private ComboBox _cbKind;
        private NumericUpDown _nudYawOff, _nudPitchOff, _nudRollOff;
        private NumericUpDown _nudYawScale, _nudPitchScale, _nudRollScale;
        private NumericUpDown _nudMaxDeg, _nudSmooth;
        private CheckBox _chkYawInv, _chkPitchInv, _chkRollInv, _chkAutoFit;
        private ComboBox _cbOrder;
        private Button _btnStart, _btnCenter;
        private DataGridView _grid;
        private Label _lblStatus, _lblHex;
        private ToolStripStatusLabel _barLabel;

        public GazeForm()
        {
            _cfg = AppConfig.Load();

            Text = "WFMotion 注视点调轴台";
            ClientSize = new Size(1000, 660);
            MinimumSize = new Size(1020, 700);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = Color.FromArgb(28, 28, 30);

            BuildUi();
            LoadFromConfig();

            _timer.Tick += (_, __) => Tick();
            _timer.Start();
            FormClosing += (_, __) => Stop();
        }

        // ------------------------------------------------------------------ UI
        private void BuildUi()
        {
            _canvas = new Panel { Left = 12, Top = 10, Width = 620, Height = 420, BackColor = Color.Black, BorderStyle = BorderStyle.FixedSingle };
            _canvas.Paint += CanvasPaint;
            Controls.Add(_canvas);

            var gbFields = new GroupBox { Text = "字段检查（找出哪一路随动作平滑变化）", Left = 12, Top = 438, Width = 620, Height = 190, ForeColor = Color.Gainsboro };
            _grid = new DataGridView
            {
                Left = 10,
                Top = 22,
                Width = 596,
                Height = 158,
                ReadOnly = true,
                AllowUserToAddRows = false,
                RowHeadersVisible = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BackgroundColor = Color.FromArgb(40, 40, 44),
                EnableHeadersVisualStyles = false
            };
            _grid.Columns.Add("f", "字段");
            _grid.Columns.Add("v", "当前值");
            _grid.Columns.Add("min", "最小");
            _grid.Columns.Add("max", "最大");
            _grid.Columns.Add("range", "幅度");
            _grid.Columns.Add("jit", "抖动(帧间变化)");
            _grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(60, 60, 66);
            _grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.White;
            _grid.DefaultCellStyle.BackColor = Color.FromArgb(45, 45, 50);
            _grid.DefaultCellStyle.ForeColor = Color.WhiteSmoke;
            _grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(70, 90, 120);
            gbFields.Controls.Add(_grid);
            Controls.Add(gbFields);

            // ---- axis mapping
            var gbMap = new GroupBox { Text = "轴映射", Left = 644, Top = 10, Width = 344, Height = 300, ForeColor = Color.Gainsboro };
            gbMap.Controls.Add(new Label { Text = "数据源", Left = 12, Top = 26, Width = 52, ForeColor = Color.Gainsboro });
            _cbSource = new ComboBox { Left = 70, Top = 23, Width = 160, DropDownStyle = ComboBoxStyle.DropDownList };
            _cbSource.Items.AddRange(new object[] { "Sony HID", "合成测试" });
            gbMap.Controls.Add(_cbSource);

            _btnStart = new Button { Text = "开始", Left = 240, Top = 21, Width = 92, Height = 28 };
            _btnStart.Click += (_, __) => ToggleRun();
            gbMap.Controls.Add(_btnStart);

            gbMap.Controls.Add(new Label { Text = "数值类型", Left = 12, Top = 60, Width = 60, ForeColor = Color.Gainsboro });
            _cbKind = new ComboBox { Left = 78, Top = 57, Width = 130, DropDownStyle = ComboBoxStyle.DropDownList };
            _cbKind.Items.AddRange(new object[] { "int16 小端", "int16 大端", "float32 小端" });
            gbMap.Controls.Add(_cbKind);

            gbMap.Controls.Add(new Label { Text = "偏移", Left = 220, Top = 60, Width = 36, ForeColor = Color.Gainsboro });
            _nudYawOff = Num(258, 57, 0, 12, 0);
            _nudPitchOff = Num(300, 57, 0, 12, 2);
            _nudRollOff = Num(342, 57, 0, 12, 4);
            gbMap.Controls.AddRange(new Control[] { _nudYawOff, _nudPitchOff, _nudRollOff });

            gbMap.Controls.Add(new Label { Text = "比例", Left = 12, Top = 94, Width = 36, ForeColor = Color.Gainsboro });
            _nudYawScale = Num(52, 91, -10000m, 10000m, 0.01m, 4);
            _nudPitchScale = Num(140, 91, -10000m, 10000m, 0.01m, 4);
            _nudRollScale = Num(228, 91, -10000m, 10000m, 0.01m, 4);
            gbMap.Controls.AddRange(new Control[] { _nudYawScale, _nudPitchScale, _nudRollScale });

            _chkYawInv = new CheckBox { Text = "Y反向", Left = 12, Top = 126, Width = 76, ForeColor = Color.Gainsboro };
            _chkPitchInv = new CheckBox { Text = "P反向", Left = 96, Top = 126, Width = 76, ForeColor = Color.Gainsboro };
            _chkRollInv = new CheckBox { Text = "R反向", Left = 180, Top = 126, Width = 76, ForeColor = Color.Gainsboro };
            gbMap.Controls.AddRange(new Control[] { _chkYawInv, _chkPitchInv, _chkRollInv });

            gbMap.Controls.Add(new Label { Text = "视野半径 °", Left = 12, Top = 162, Width = 70, ForeColor = Color.Gainsboro });
            _nudMaxDeg = Num(88, 159, 5m, 180m, 45m, 0);
            gbMap.Controls.Add(_nudMaxDeg);

            gbMap.Controls.Add(new Label { Text = "显示平滑", Left = 160, Top = 162, Width = 60, ForeColor = Color.Gainsboro });
            _nudSmooth = Num(226, 159, 0.02m, 1m, 0.18m, 2);
            gbMap.Controls.Add(_nudSmooth);

            gbMap.Controls.Add(new Label { Text = "轴向排列", Left = 12, Top = 195, Width = 60, ForeColor = Color.Gainsboro });
            _cbOrder = new ComboBox { Left = 76, Top = 192, Width = 96, DropDownStyle = ComboBoxStyle.DropDownList };
            _cbOrder.Items.AddRange(new object[] { "ABC", "ACB", "BAC", "BCA", "CAB", "CBA" });
            _cbOrder.SelectedIndex = 4;   // CAB: yaw←C, pitch←A, roll←B（XM5 实测）
            gbMap.Controls.Add(_cbOrder);

            _chkAutoFit = new CheckBox { Text = "自动缩放", Left = 186, Top = 192, Width = 100, ForeColor = Color.Gainsboro };
            gbMap.Controls.Add(_chkAutoFit);

            _btnCenter = new Button { Text = "回中", Left = 12, Top = 222, Width = 120, Height = 30 };
            _btnCenter.Click += (_, __) => { _yaw = _pitch = _roll = 0; _dotX = _dotY = _dotRoll = 0; SetStatus("已回中"); };
            gbMap.Controls.Add(_btnCenter);

            var btnSave = new Button { Text = "保存配置", Left = 144, Top = 222, Width = 92, Height = 30 };
            btnSave.Click += (_, __) => { ApplyToConfig(); _cfg.Save(); SetStatus("配置已保存"); };
            gbMap.Controls.Add(btnSave);
            var btnReset = new Button { Text = "清统计", Left = 244, Top = 222, Width = 88, Height = 30 };
            btnReset.Click += (_, __) => { lock (_lock) foreach (var f in _fields) { f.Min = double.MaxValue; f.Max = double.MinValue; f.AbsDiffEma = 0; } SetStatus("统计已清零"); };
            gbMap.Controls.Add(btnReset);

            gbMap.Controls.Add(new Label
            {
                Left = 12,
                Top = 258,
                Width = 320,
                Height = 34,
                ForeColor = Color.DimGray,
                Text = "用法：只转头 → 看“字段检查”里哪一行幅度大且抖动小 → 把它的偏移填进 Yaw，依次定出 P/R；比例调到 45° 视野内刚好铺满。"
            });
            Controls.Add(gbMap);

            // ---- status
            var gbStat = new GroupBox { Text = "状态", Left = 644, Top = 320, Width = 344, Height = 150, ForeColor = Color.Gainsboro };
            _lblStatus = new Label { Left = 12, Top = 24, Width = 320, Height = 60, ForeColor = Color.Gainsboro };
            _lblHex = new Label { Left = 12, Top = 90, Width = 320, Height = 48, ForeColor = Color.DimGray, Font = new Font("Consolas", 8.5F) };
            gbStat.Controls.AddRange(new Control[] { _lblStatus, _lblHex });
            Controls.Add(gbStat);

            var strip = new StatusStrip { BackColor = Color.FromArgb(45, 45, 50) };
            _barLabel = new ToolStripStatusLabel("未启动") { ForeColor = Color.Gainsboro };
            strip.Items.Add(_barLabel);
            Controls.Add(strip);

            BuildFields();
        }

        private void BuildFields()
        {
            _fields.Clear();
            for (int off = 0; off <= 10; off += 2) _fields.Add(new FieldStat { Offset = off, Kind = "int16" });
            _fields.Add(new FieldStat { Offset = 0, Kind = "float" });
            _fields.Add(new FieldStat { Offset = 4, Kind = "float" });
            _fields.Add(new FieldStat { Offset = 8, Kind = "float" });

            _grid.Rows.Clear();
            foreach (var f in _fields) _grid.Rows.Add($"{f.Kind}@{f.Offset}", "", "", "", "", "");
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
                Increment = decimals > 0 ? 0.01m : 1m,
                Value = Math.Min(Math.Max(value, min), max)
            };

        // -------------------------------------------------------------- config
        private void LoadFromConfig()
        {
            _cbSource.SelectedIndex = _cfg.Source == "synthetic" ? 1 : 0;
            _cbKind.SelectedIndex = (int)_cfg.Map.Kind;
            _nudYawOff.Value = Clamp(_cfg.Map.YawOffset, _nudYawOff);
            _nudPitchOff.Value = Clamp(_cfg.Map.PitchOffset, _nudPitchOff);
            _nudRollOff.Value = Clamp(_cfg.Map.RollOffset, _nudRollOff);
            _nudYawScale.Value = Clamp((decimal)_cfg.Map.YawScale, _nudYawScale);
            _nudPitchScale.Value = Clamp((decimal)_cfg.Map.PitchScale, _nudPitchScale);
            _nudRollScale.Value = Clamp((decimal)_cfg.Map.RollScale, _nudRollScale);
            _chkYawInv.Checked = _cfg.Map.YawInvert;
            _chkPitchInv.Checked = _cfg.Map.PitchInvert;
            _chkRollInv.Checked = _cfg.Map.RollInvert;
            _cbOrder.SelectedItem = string.IsNullOrEmpty(_cfg.Map.ChannelOrder) ? "CAB" : _cfg.Map.ChannelOrder;
            if (_cbOrder.SelectedIndex < 0) _cbOrder.SelectedIndex = 4;
        }

        private static decimal Clamp(decimal v, NumericUpDown n) => Math.Min(Math.Max(v, n.Minimum), n.Maximum);

        private void ApplyToConfig()
        {
            _cfg.Source = _cbSource.SelectedIndex == 1 ? "synthetic" : "hid";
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

        // ---------------------------------------------------------------- run
        private void ToggleRun()
        {
            if (_hid != null || _source != null) { Stop(); return; }

            ApplyToConfig();
            _frames = 0;
            _rateStartT = -1;
            _rateFrames = 0;

            try
            {
                if (_cbSource.SelectedIndex == 1)
                {
                    var syn = new SyntheticSource(50);
                    syn.PoseReceived += (q, t) =>
                    {
                        var e = Euler.FromQuat(q);
                        lock (_lock) { _yaw = e.Yaw; _pitch = e.Pitch; _roll = e.Roll; _t = t; _frames++; }
                    };
                    syn.Start();
                    _source = syn;
                }
                else
                {
                    var hid = new HidSensor(_cfg.SonyVid, (byte)_cfg.ReportId, _cfg.FeatureFill);
                    hid.ReportReceived += OnReport;
                    if (!hid.Start(out string err))
                    {
                        MessageBox.Show(this, err, "无法启动 HID 传感器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        SetStatus(err);
                        return;
                    }
                    _hid = hid;
                    SetStatus(hid.Enabled ? "已连接，Feature 已写入" : "已连接，但 Feature 写入失败");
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

        private void OnReport(byte[] frame, double t)
        {
            lock (_lock)
            {
                _lastFrame = frame;
                _t = t;
                _frames++;
                if (_rateStartT < 0) _rateStartT = t;
                else if (t - _rateStartT >= 1.0)
                {
                    _rate = _rateFrames / (t - _rateStartT);
                    _rateStartT = t;
                    _rateFrames = 0;
                }
                _rateFrames++;

                UpdateFieldStats(frame);

                var map = _cfg.Map;
                map.Kind = (ValueKind)_cbKind.SelectedIndex;
                map.YawOffset = (int)_nudYawOff.Value;
                map.PitchOffset = (int)_nudPitchOff.Value;
                map.RollOffset = (int)_nudRollOff.Value;
                double limit = (double)_nudMaxDeg.Value;
                if (_chkAutoFit.Checked)
                {
                    // normalise each channel by its own observed swing so the dot fills the view
                    map.YawScale = AutoScale(map.YawOffset, map.Kind, limit);
                    map.PitchScale = AutoScale(map.PitchOffset, map.Kind, limit);
                    map.RollScale = AutoScale(map.RollOffset, map.Kind, limit);
                }
                else
                {
                    map.YawScale = (double)_nudYawScale.Value;
                    map.PitchScale = (double)_nudPitchScale.Value;
                    map.RollScale = (double)_nudRollScale.Value;
                }
                map.YawInvert = _chkYawInv.Checked;
                map.PitchInvert = _chkPitchInv.Checked;
                map.RollInvert = _chkRollInv.Checked;
                map.ChannelOrder = (_cbOrder.SelectedItem as string) ?? "CAB";

                // frame[0] is the report id; the mapping offsets are relative to the data body
                var body = frame.Length > 1 ? frame.Skip(1).ToArray() : frame;
                if (map.TryDecode(body, out double y, out double p, out double r))
                {
                    _decoding = true;
                    _yaw = ClampD(y, limit);
                    _pitch = ClampD(p, limit);
                    _roll = ClampD(r, limit);
                }
                else _decoding = false;
            }
        }

        private static double ClampD(double v, double limit) => Math.Max(-limit, Math.Min(limit, double.IsFinite(v) ? v : 0));

        private double AutoScale(int offset, ValueKind kind, double limit)
        {
            string want = kind == ValueKind.FloatLE ? "float" : "int16";
            var f = _fields.FirstOrDefault(t => t.Kind == want && t.Offset == offset);
            if (f == null || f.Min == double.MaxValue) return 1.0;
            double range = f.Max - f.Min;
            return range > 1 ? limit / (range / 2.0) : 1.0;
        }

        private void UpdateFieldStats(byte[] frame)
        {
            var body = frame.Length > 1 ? frame.Skip(1).ToArray() : frame;
            foreach (var f in _fields)
            {
                double v;
                if (f.Kind == "float")
                {
                    if (f.Offset + 4 > body.Length) continue;
                    v = BitConverter.ToSingle(body, f.Offset);
                    if (!float.IsFinite((float)v)) continue;
                }
                else
                {
                    if (f.Offset + 2 > body.Length) continue;
                    v = BitConverter.ToInt16(body, f.Offset);
                }
                if (f.Min == double.MaxValue) { f.Min = f.Max = v; f.Value = v; continue; }
                f.AbsDiffEma = f.AbsDiffEma * 0.9 + Math.Abs(v - f.Value) * 0.1;
                f.Value = v;
                if (v < f.Min) f.Min = v;
                if (v > f.Max) f.Max = v;
            }
        }

        // --------------------------------------------------------------- paint
        private void CanvasPaint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int w = _canvas.Width, h = _canvas.Height;
            int cx = w / 2, cy = h / 2;

            using var gridPen = new Pen(Color.FromArgb(38, 38, 42));
            for (int x = 0; x <= w; x += 40) g.DrawLine(gridPen, x, 0, x, h);
            for (int y = 0; y <= h; y += 40) g.DrawLine(gridPen, 0, y, w, y);

            using var axisPen = new Pen(Color.FromArgb(70, 70, 78));
            g.DrawLine(axisPen, cx, 0, cx, h);
            g.DrawLine(axisPen, 0, cy, w, cy);

            // 视野圈
            using var ringPen = new Pen(Color.FromArgb(60, 90, 140));
            g.DrawEllipse(ringPen, cx - w / 4f, cy - w / 4f, w / 2f, w / 2f);
            g.DrawEllipse(ringPen, cx - w / 2f + 4, cy - w / 2f + 4, w - 8, w - 8);

            double limit = Math.Max(5.0, (double)_nudMaxDeg.Value);
            double nx = Math.Max(-1, Math.Min(1, _dotX / limit));
            double ny = Math.Max(-1, Math.Min(1, _dotY / limit));
            int px = (int)(cx + nx * (w / 2.0 - 16));
            int py = (int)(cy - ny * (h / 2.0 - 16));

            // 滚转地平线
            var state = g.Save();
            g.TranslateTransform(px, py);
            g.RotateTransform((float)-_dotRoll);
            using var horizonPen = new Pen(Color.FromArgb(90, 120, 160), 1.4f);
            g.DrawLine(horizonPen, -60, 0, 60, 0);
            g.DrawLine(horizonPen, 0, -14, 0, 14);
            g.Restore(state);

            // 注视点
            using var glow = new SolidBrush(Color.FromArgb(60, 255, 80, 80));
            using var dot = new SolidBrush(Color.FromArgb(255, 90, 90));
            g.FillEllipse(glow, px - 14, py - 14, 28, 28);
            g.FillEllipse(dot, px - 5, py - 5, 10, 10);

            using var f = new Font("Consolas", 10F);
            using var txt = new SolidBrush(Color.Gainsboro);
            g.DrawString($"yaw {_yaw,7:F1}°   pitch {_pitch,7:F1}°   roll {_roll,6:F1}°", f, txt, 10, 8);
            g.DrawString(_decoding ? "解码中" : "无数据 / 映射无效", f,
                         new SolidBrush(_decoding ? Color.FromArgb(120, 200, 120) : Color.FromArgb(200, 120, 120)), 10, h - 26);
        }

        // ---------------------------------------------------------------- tick
        private void Tick()
        {
            lock (_lock)
            {
                double a = Math.Max(0.02, Math.Min(1.0, (double)_nudSmooth.Value));
                _dotX += (_yaw - _dotX) * a;
                _dotY += (_pitch - _dotY) * a;
                _dotRoll += (_roll - _dotRoll) * a;

                for (int i = 0; i < _fields.Count && i < _grid.Rows.Count; i++)
                {
                    var fs = _fields[i];
                    var row = _grid.Rows[i];
                    bool unset = fs.Min == double.MaxValue;
                    row.Cells[1].Value = unset ? "" : fs.Value.ToString("F1");
                    row.Cells[2].Value = unset ? "" : fs.Min.ToString("F0");
                    row.Cells[3].Value = unset ? "" : fs.Max.ToString("F0");
                    row.Cells[4].Value = unset ? "" : (fs.Max - fs.Min).ToString("F0");
                    row.Cells[5].Value = unset ? "" : fs.AbsDiffEma.ToString("F1");
                }

                _lblStatus.Text = $"帧率 {_rate:F1} Hz   帧数 {_frames}   模式 {(_hid != null ? "Sony HID" : _source != null ? "合成" : "停止")}";
                if (_lastFrame != null)
                    _lblHex.Text = "raw: " + BitConverter.ToString(_lastFrame).Replace("-", " ");
            }
            _canvas.Invalidate();
        }

        private void SetStatus(string s) => _barLabel.Text = s;
    }
}


