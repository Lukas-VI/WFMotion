using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace WFMotion.Output
{
    /// <summary>
    /// PodMotion-compatible telemetry output:
    ///   * binary: 48 bytes, little-endian double[6] = [0,0,0,yaw,pitch,roll]  (default :4242)
    ///   * json  : single line UTF-8                                                (default :4243)
    /// Keeping the wire format identical lets an existing OpenTrack profile be reused
    /// or A/B compared between PodMotion (AirPods) and WFMotion (anything else).
    /// </summary>
    public sealed class OpenTrackUdp : IDisposable
    {
        private readonly UdpClient _bin;
        private readonly UdpClient _json;
        private readonly IPEndPoint _binEp;
        private readonly IPEndPoint _jsonEp;
        private readonly bool _enableBin, _enableJson;
        private readonly byte[] _frame = new byte[48];

        public OpenTrackUdp(int binPort = 4242, int jsonPort = 4243, bool enableBin = true, bool enableJson = true)
        {
            _enableBin = enableBin;
            _enableJson = enableJson;
            _binEp = new IPEndPoint(IPAddress.Loopback, binPort);
            _jsonEp = new IPEndPoint(IPAddress.Loopback, jsonPort);
            if (_enableBin) _bin = new UdpClient();
            if (_enableJson) _json = new UdpClient();
            BinPort = binPort;
            JsonPort = jsonPort;
        }

        public int BinPort { get; }
        public int JsonPort { get; }

        public void Send(in Euler e, in Quat rel, in Quat raw, double tMs, long seq, string source, double rateHz)
        {
            if (_enableBin)
            {
                double[] v = { 0.0, 0.0, 0.0, e.Yaw, e.Pitch, e.Roll };
                Buffer.BlockCopy(v, 0, _frame, 0, 48);
                try { _bin.Send(_frame, _frame.Length, _binEp); } catch (SocketException) { }
            }

            if (_enableJson)
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    app = "WFMotion",
                    seq,
                    t_ms = (int)tMs,
                    source,
                    euler_deg = new { yaw = Math.Round(e.Yaw, 3), pitch = Math.Round(e.Pitch, 3), roll = Math.Round(e.Roll, 3) },
                    quat_rel = new[] { Math.Round(rel.X, 5), Math.Round(rel.Y, 5), Math.Round(rel.Z, 5), Math.Round(rel.W, 5) },
                    quat_raw = new[] { Math.Round(raw.X, 5), Math.Round(raw.Y, 5), Math.Round(raw.Z, 5), Math.Round(raw.W, 5) },
                    rate_hz = Math.Round(rateHz, 1)
                });
                try { _json.Send(payload, payload.Length, _jsonEp); } catch (SocketException) { }
            }
        }

        public void Dispose()
        {
            _bin?.Dispose();
            _json?.Dispose();
        }
    }
}
