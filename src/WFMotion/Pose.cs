using System;

namespace WFMotion
{
    /// <summary>Device-frame orientation quaternion (x, y, z, w).</summary>
    public readonly struct Quat
    {
        public readonly float X, Y, Z, W;

        public Quat(float x, float y, float z, float w) { X = x; Y = y; Z = z; W = w; }

        public static readonly Quat Identity = new Quat(0, 0, 0, 1);

        public float Length => MathF.Sqrt(X * X + Y * Y + Z * Z + W * W);

        public bool IsFinite =>
            float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z) && float.IsFinite(W);

        public Quat Normalized()
        {
            float n = Length;
            if (n < 1e-6f || !float.IsFinite(n)) return Identity;
            return new Quat(X / n, Y / n, Z / n, W / n);
        }

        public Quat Conjugate() => new Quat(-X, -Y, -Z, W);

        /// <summary>Hamilton product: this * b (this applied first, then b).</summary>
        public Quat Mul(in Quat b)
        {
            return new Quat(
                W * b.X + X * b.W + Y * b.Z - Z * b.Y,
                W * b.Y - X * b.Z + Y * b.W + Z * b.X,
                W * b.Z + X * b.Y - Y * b.X + Z * b.W,
                W * b.W - X * b.X - Y * b.Y - Z * b.Z);
        }

        /// <summary>Angle between two orientations in radians.</summary>
        public float AngleTo(in Quat other)
        {
            float dot = MathF.Abs(X * other.X + Y * other.Y + Z * other.Z + W * other.W);
            dot = Math.Clamp(dot, -1f, 1f);
            return 2f * MathF.Acos(dot);
        }

        public static Quat Slerp(in Quat a, in Quat b, float t)
        {
            float dot = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
            float sign = 1f;
            if (dot < 0f) { dot = -dot; sign = -1f; }
            if (dot > 0.9995f)
            {
                var r = new Quat(a.X + (sign * b.X - a.X) * t,
                                 a.Y + (sign * b.Y - a.Y) * t,
                                 a.Z + (sign * b.Z - a.Z) * t,
                                 a.W + (sign * b.W - a.W) * t);
                return r.Normalized();
            }
            float theta = MathF.Acos(dot);
            float sinTheta = MathF.Sin(theta);
            float wa = MathF.Sin((1f - t) * theta) / sinTheta;
            float wb = MathF.Sin(t * theta) / sinTheta * sign;
            return new Quat(a.X * wa + b.X * wb, a.Y * wa + b.Y * wb, a.Z * wa + b.Z * wb, a.W * wa + b.W * wb).Normalized();
        }

        public static Quat FromAxisAngle(float ax, float ay, float az, float radians)
        {
            float half = radians * 0.5f;
            float s = MathF.Sin(half);
            return new Quat(ax * s, ay * s, az * s, MathF.Cos(half));
        }

        /// <summary>Quaternion from yaw/pitch/roll in degrees, intrinsic Rz(-yaw)·Ry(-pitch)·Rx(roll).</summary>
        public static Quat FromEulerDeg(double yawDeg, double pitchDeg, double rollDeg)
        {
            var qz = FromAxisAngle(0, 0, 1, (float)(-yawDeg * Math.PI / 180.0));
            var qy = FromAxisAngle(0, 1, 0, (float)(-pitchDeg * Math.PI / 180.0));
            var qx = FromAxisAngle(1, 0, 0, (float)(rollDeg * Math.PI / 180.0));
            return qz.Mul(qy).Mul(qx).Normalized();
        }

        public override string ToString() => $"[{X:F5},{Y:F5},{Z:F5},{W:F5}]";
    }

    /// <summary>Yaw / pitch / roll in degrees.</summary>
    public readonly struct Euler
    {
        public readonly double Yaw, Pitch, Roll;
        public Euler(double yaw, double pitch, double roll) { Yaw = yaw; Pitch = pitch; Roll = roll; }
        public static Euler FromQuat(in Quat q)
        {
            var n = q.Normalized();
            double x = n.X, y = n.Y, z = n.Z, w = n.W;
            double roll = Math.Atan2(2 * (w * x + y * z), 1 - 2 * (x * x + y * y));
            double sinPitch = Math.Clamp(2 * (w * y - z * x), -1.0, 1.0);
            double pitch = Math.Asin(sinPitch);
            double yaw = Math.Atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z));
            // The public convention is Rz(-yaw)·Ry(-pitch)·Rx(roll) (PodMotion-compatible),
            // so the standard ZYX extraction is sign-flipped on yaw and pitch.
            return new Euler(-yaw * 180.0 / Math.PI, -pitch * 180.0 / Math.PI, roll * 180.0 / Math.PI);
        }
        public override string ToString() => $"yaw={Yaw,7:F2} pitch={Pitch,7:F2} roll={Roll,7:F2}";
    }

    public sealed class PipelineConfig
    {
        /// <summary>EMA factor per frame for the low-pass stage (0 = frozen, 1 = raw).</summary>
        public float Smoothing = 0.35f;
        /// <summary>Angular speed (deg/s) below which the head is treated as stationary.</summary>
        public float StationaryDegPerSec = 3.0f;
        /// <summary>Seconds of continuous stillness before yaw drift suppression engages.</summary>
        public double StationaryDwellSeconds = 0.5;
        /// <summary>Time constant (s) of the yaw pull-back towards zero while stationary.</summary>
        public double YawDriftTauSeconds = 45.0;
        /// <summary>Reject frames whose quaternion norm deviates more than this fraction.</summary>
        public float MaxNormDeviation = 0.05f;
    }

    /// <summary>
    /// Raw device quaternion -> calibrated, recentered head pose.
    /// Stateless w.r.t. threads: call Process() from the source thread only.
    /// </summary>
    public sealed class PosePipeline
    {
        private readonly PipelineConfig _cfg;
        private readonly object _lock = new object();

        private Quat _qRef = Quat.Identity;
        private Quat _filtered = Quat.Identity;
        private bool _primed;

        private Quat _lastRaw = Quat.Identity;
        private double _lastT = double.NaN;
        private double _stationaryFor;
        private double _yawOffsetDeg;   // accumulated drift correction

        public long Accepted { get; private set; }
        public long Rejected { get; private set; }
        public Quat LastRelative { get; private set; } = Quat.Identity;

        public PosePipeline(PipelineConfig cfg = null) { _cfg = cfg ?? new PipelineConfig(); }

        /// <summary>Reset the reference orientation to the current head pose.</summary>
        public void Recenter()
        {
            lock (_lock)
            {
                _qRef = _filtered;
                _yawOffsetDeg = 0;
                _stationaryFor = 0;
            }
        }

        public bool TryProcess(in Quat raw, double tSeconds, out Euler euler, out Quat relative)
        {
            euler = default;
            relative = Quat.Identity;

            if (!raw.IsFinite) { Rejected++; return false; }
            float norm = raw.Length;
            if (norm < 1e-6f || MathF.Abs(norm - 1f) > _cfg.MaxNormDeviation) { Rejected++; return false; }

            var q = raw.Normalized();

            lock (_lock)
            {
                if (!_primed)
                {
                    _filtered = q;
                    _qRef = q;
                    _lastRaw = q;
                    _lastT = tSeconds;
                    _primed = true;
                    return false;
                }

                double dt = tSeconds - _lastT;
                if (dt <= 0 || dt > 1.0) dt = 0.02;

                // 1) low-pass
                float a = Math.Clamp(_cfg.Smoothing, 0.01f, 1f);
                _filtered = Quat.Slerp(_filtered, q, a);

                // 2) stillness tracking
                float angSpeedDeg = _lastRaw.AngleTo(q) * 180f / MathF.PI / (float)Math.Max(dt, 1e-3);
                _lastRaw = q;
                _lastT = tSeconds;

                if (angSpeedDeg < _cfg.StationaryDegPerSec) _stationaryFor += dt; else _stationaryFor = 0;

                // 3) relative orientation w.r.t. recenter reference
                relative = _qRef.Conjugate().Mul(_filtered);
                var e = Euler.FromQuat(relative);

                // 4) yaw drift suppression while stationary
                if (_stationaryFor > _cfg.StationaryDwellSeconds)
                {
                    double k = 1.0 - Math.Exp(-dt / Math.Max(_cfg.YawDriftTauSeconds, 0.1));
                    _yawOffsetDeg += e.Yaw * k;
                }
                e = new Euler(e.Yaw - _yawOffsetDeg, e.Pitch, e.Roll);

                LastRelative = relative;
                euler = e;
                Accepted++;
                return true;
            }
        }
    }
}

