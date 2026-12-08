using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WFMotion.UI
{
    /// <summary>
    /// 用户可调项。<b>轴映射已固化</b>（实测：CAB 排列 + Yaw/Roll 反向），
    /// 这里只保留体验相关的参数：灵敏度、视野、平滑、死区、反向开关。
    /// </summary>
    public sealed class AppConfig
    {
        // ---- 传感器（一般不用动）
        public int ReportId { get; set; } = 1;
        public byte FeatureFill { get; set; } = 0xFF;
        public ushort SonyVid { get; set; } = 0x054C;

        // ---- 体验
        /// <summary>灵敏度倍率：1.0 表示原始 0.01°/单位。</summary>
        public double Sensitivity { get; set; } = 1.0;
        /// <summary>视野半径（°），注视点画布用它换算位移。</summary>
        public double FieldOfView { get; set; } = 45.0;
        /// <summary>显示平滑（0.02 很稳，1.0 跟手但不平滑）。</summary>
        public double DisplaySmoothing { get; set; } = 0.15;
        /// <summary>死区（°）：小于该角度一律归零，用来压掉静止抖动。</summary>
        public double Deadband { get; set; } = 0.25;
        /// <summary>漂移补偿时间常数（秒）：估计并扣除缓慢漂移，0 表示关闭。</summary>
        public double DriftTau { get; set; } = 20.0;
        /// <summary>按实测幅度归一化，先看形状后调标定。</summary>
        public bool AutoScale { get; set; }

        // ---- 反向（实测需要：Yaw 与 Roll 反向，Pitch 正向）
        public bool InvertYaw { get; set; } = true;
        public bool InvertPitch { get; set; }
        public bool InvertRoll { get; set; } = true;

        // ---- 输出
        public bool OutputBinary { get; set; } = true;
        public bool OutputJson { get; set; }
        public int BinPort { get; set; } = 4242;
        public int JsonPort { get; set; } = 4243;

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        public static string DefaultPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WFMotion", "config.json");

        /// <summary>保存；失败时返回错误信息（不再抛异常打断界面）。</summary>
        public string TrySave(string path = null)
        {
            try
            {
                path ??= DefaultPath;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                return null;
            }
            catch (Exception ex)
            {
                return ex.GetType().Name + ": " + ex.Message;
            }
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

