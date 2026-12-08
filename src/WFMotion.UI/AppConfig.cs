using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WFMotion.UI
{
    public enum ValueKind { Int16LE, Int16BE, FloatLE }

    public sealed class MapConfig
    {
        public ValueKind Kind { get; set; } = ValueKind.Int16LE;
        public int YawOffset { get; set; } = 0;
        public int PitchOffset { get; set; } = 2;
        public int RollOffset { get; set; } = 4;
        /// <summary>实测原始值为 0.01° 量级，默认缩放 0.01 即为角度。</summary>
        public double YawScale { get; set; } = 0.01;
        public double PitchScale { get; set; } = 0.01;
        public double RollScale { get; set; } = 0.01;
        public bool YawInvert { get; set; }
        public bool PitchInvert { get; set; }
        public bool RollInvert { get; set; }

        /// <summary>
        /// 三个字段到输出轴的排列，例如 "CAB" = yaw 取字段 C、pitch 取 A、roll 取 B。
        /// 实测 XM5：yaw←C(偏移4)、pitch←A(偏移0)、roll←B(偏移2)，即 "CAB"。
        /// </summary>
        public string ChannelOrder { get; set; } = "CAB";

        /// <summary>Decodes one 13-byte body into yaw/pitch/roll degrees.</summary>
        public bool TryDecode(byte[] frame, out double yaw, out double pitch, out double roll)
        {
            yaw = pitch = roll = 0;
            if (frame == null || frame.Length < 7) return false;
            if (!TryValue(frame, YawOffset, out double a)) return false;
            if (!TryValue(frame, PitchOffset, out double b)) return false;
            if (!TryValue(frame, RollOffset, out double c)) return false;

            double[] channels = { a, b, c };
            string order = string.IsNullOrEmpty(ChannelOrder) || ChannelOrder.Length < 3 ? "ABC" : ChannelOrder.ToUpperInvariant();
            int Index(char ch) => ch switch { 'B' => 1, 'C' => 2, _ => 0 };

            yaw = YawScale * channels[Index(order[0])] * (YawInvert ? -1 : 1);
            pitch = PitchScale * channels[Index(order[1])] * (PitchInvert ? -1 : 1);
            roll = RollScale * channels[Index(order[2])] * (RollInvert ? -1 : 1);
            return true;
        }

        private bool TryValue(byte[] f, int off, out double v)
        {
            v = 0;
            switch (Kind)
            {
                case ValueKind.Int16LE:
                    if (off < 0 || off + 2 > f.Length) return false;
                    v = BitConverter.ToInt16(f, off);
                    return true;
                case ValueKind.Int16BE:
                    if (off < 0 || off + 2 > f.Length) return false;
                    v = (short)((f[off] << 8) | f[off + 1]);
                    return true;
                case ValueKind.FloatLE:
                    if (off < 0 || off + 4 > f.Length) return false;
                    v = BitConverter.ToSingle(f, off);
                    return float.IsFinite((float)v);
                default:
                    return false;
            }
        }
    }

    public sealed class AppConfig
    {
        public string Source { get; set; } = "hid";          // hid | udp | synthetic
        public int UdpListenPort { get; set; } = 4244;
        public int ReportId { get; set; } = 1;
        public byte FeatureFill { get; set; } = 0xFF;
        public ushort SonyVid { get; set; } = 0x054C;

        public double Smoothing { get; set; } = 0.35;
        public double StationaryDegPerSec { get; set; } = 3.0;
        public double StationaryDwell { get; set; } = 0.5;
        public double DriftTau { get; set; } = 45.0;
        public bool DriftSuppression { get; set; } = true;

        public bool OutputBinary { get; set; } = true;
        public bool OutputJson { get; set; }
        public int BinPort { get; set; } = 4242;
        public int JsonPort { get; set; } = 4243;

        public MapConfig Map { get; set; } = new MapConfig();

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        public static string DefaultPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WFMotion", "ui-config.json");

        public void Save(string path = null)
        {
            path ??= DefaultPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
        }

        public static AppConfig Load(string path = null)
        {
            path ??= DefaultPath;
            try
            {
                if (!File.Exists(path)) return new AppConfig();
                return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), Json) ?? new AppConfig();
            }
            catch { return new AppConfig(); }
        }
    }
}


