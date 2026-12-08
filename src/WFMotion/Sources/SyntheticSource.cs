using System;
using System.Diagnostics;
using System.Threading;

namespace WFMotion.Sources
{
    /// <summary>
    /// Generates a smooth synthetic head motion (yaw sweep + pitch bob) so the whole
    /// pipeline, the UDP contracts and OpenTrack integration can be validated without
    /// any hardware. This is the regression-test source.
    /// </summary>
    public sealed class SyntheticSource : IPoseSource
    {
        private readonly double _hz;
        private Thread _thread;
        private volatile bool _run;

        public SyntheticSource(double hz = 50.0) { _hz = hz; }
        public string Name => "synthetic";
        public string Detail => $"{_hz:F0} Hz sine sweep";
        public bool Healthy => _run;
        public event Action<Quat, double> PoseReceived;

        public void Start()
        {
            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "synthetic" };
            _thread.Start();
        }

        private void Loop()
        {
            var sw = Stopwatch.StartNew();
            double period = 1.0 / _hz;
            while (_run)
            {
                double t = sw.Elapsed.TotalSeconds;
                double yaw = 25.0 * Math.Sin(2 * Math.PI * 0.15 * t);
                double pitch = 12.0 * Math.Sin(2 * Math.PI * 0.23 * t + 1.0);
                double roll = 6.0 * Math.Sin(2 * Math.PI * 0.11 * t + 2.0);
                PoseReceived?.Invoke(Quat.FromEulerDeg(yaw, pitch, roll), t);

                int sleep = (int)(period * 1000) - (int)((sw.Elapsed.TotalSeconds - t) * 1000);
                Thread.Sleep(Math.Max(1, sleep));
            }
        }

        public void Stop() => _run = false;

        public void Dispose() => Stop();
    }
}
