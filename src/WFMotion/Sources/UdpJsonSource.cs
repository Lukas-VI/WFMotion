using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WFMotion.Sources
{
    /// <summary>
    /// Receives orientation over UDP as single-line JSON. Accepted shapes:
    ///   {"quat":[x,y,z,w]}                          (preferred)
    ///   {"euler_deg":{"yaw":..,"pitch":..,"roll":..}} (PodMotion-compatible)
    ///   {"yaw":..,"pitch":..,"roll":..}
    /// This is the route-B bridge: a phone, an ESP32 or any IMU gateway can feed WFMotion.
    /// </summary>
    public sealed class UdpJsonSource : IPoseSource
    {
        private readonly int _port;
        private UdpClient _client;
        private Thread _thread;
        private volatile bool _run;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _frames;

        public UdpJsonSource(int port = 4244) { _port = port; }
        public string Name => "udp";
        public string Detail => $"listening udp/{_port} json";
        public bool Healthy => _run && _frames > 0;
        public event Action<Quat, double> PoseReceived;

        public void Start()
        {
            _client = new UdpClient(new IPEndPoint(IPAddress.Loopback, _port)) { Client = { ReceiveTimeout = 0 } };
            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "udp-json" };
            _thread.Start();
        }

        private void Loop()
        {
            var remote = new IPEndPoint(IPAddress.Any, 0);
            while (_run)
            {
                byte[] data;
                try { data = _client.Receive(ref remote); }
                catch (SocketException) { if (!_run) break; continue; }
                catch (ObjectDisposedException) { break; }

                if (!TryParse(data, out var q)) continue;
                _frames++;
                PoseReceived?.Invoke(q, _clock.Elapsed.TotalSeconds);
            }
        }

        private static bool TryParse(byte[] data, out Quat q)
        {
            q = Quat.Identity;
            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;

                if (root.TryGetProperty("quat", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() == 4)
                {
                    q = new Quat(arr[0].GetSingle(), arr[1].GetSingle(), arr[2].GetSingle(), arr[3].GetSingle());
                    return true;
                }
                if (root.TryGetProperty("quat_rel", out arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() == 4)
                {
                    q = new Quat(arr[0].GetSingle(), arr[1].GetSingle(), arr[2].GetSingle(), arr[3].GetSingle());
                    return true;
                }
                if (root.TryGetProperty("euler_deg", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    q = Quat.FromEulerDeg(e.GetProperty("yaw").GetDouble(), e.GetProperty("pitch").GetDouble(), e.GetProperty("roll").GetDouble());
                    return true;
                }
                if (root.TryGetProperty("yaw", out var y) && root.TryGetProperty("pitch", out var p) && root.TryGetProperty("roll", out var r))
                {
                    q = Quat.FromEulerDeg(y.GetDouble(), p.GetDouble(), r.GetDouble());
                    return true;
                }
            }
            catch (JsonException) { }
            return false;
        }

        public void Stop() => _run = false;

        public void Dispose()
        {
            Stop();
            try { _client?.Close(); } catch { }
            _client?.Dispose();
        }
    }
}
