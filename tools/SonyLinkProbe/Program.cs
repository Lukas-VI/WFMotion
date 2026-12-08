using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace SonyLinkProbe
{
    /// <summary>
    /// Explores the private RFCOMM services that Sony sound products publish.
    ///
    ///   scan  : connect to every service, note which ones answer, send one MDR probe frame
    ///   watch : sit on one service for N seconds and tally the frames by MDR data type,
    ///           so a periodic (10-100 Hz) stream - the signature of a pose feed - stands out
    ///
    /// Usage:
    ///   SonyLinkProbe scan [passiveMs] [sendProbe|nosend]
    ///   SonyLinkProbe watch [seconds] [uuidSubstring|channel]
    /// </summary>
    internal static class Program
    {
        private static readonly StringBuilder Log = new StringBuilder();
        private static void W(string s) { Console.WriteLine(s); Log.AppendLine(s); }

        private static async Task<int> Main(string[] args)
        {
            string mode = args.Length > 0 ? args[0] : "scan";
            string outPath = Path.Combine(AppContext.BaseDirectory, $"sonyprobe-{DateTime.Now:yyyyMMdd-HHmmss}.log");

            try
            {
                if (mode == "watch")
                {
                    int seconds = args.Length > 1 && int.TryParse(args[1], out int s) ? s : 10;
                    string which = args.Length > 2 ? args[2] : "30";
                    await Watch(seconds, which);
                }
                else
                {
                    int passiveMs = args.Length > 1 && int.TryParse(args[1], out int a) ? a : 4000;
                    bool doSend = !(args.Length > 2 && args[2] == "nosend");
                    await Scan(passiveMs, doSend);
                }
            }
            finally
            {
                try { File.WriteAllText(outPath, Log.ToString()); Console.WriteLine("\nlog: " + outPath); } catch { }
            }
            return 0;
        }

        private static async Task<BluetoothDevice> FindDevice()
        {
            foreach (var info in await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true)))
            {
                BluetoothDevice d = null;
                try { d = await BluetoothDevice.FromIdAsync(info.Id); } catch { }
                if (d?.Name != null && d.Name.Contains("WF-1000", StringComparison.OrdinalIgnoreCase)) return d;
            }
            return null;
        }

        private static async Task<uint> ChannelOf(RfcommDeviceService svc)
        {
            try
            {
                var attrs = await svc.GetSdpRawAttributesAsync(BluetoothCacheMode.Uncached);
                if (attrs.TryGetValue(0x0004, out var buf))
                {
                    var bytes = new byte[buf.Length];
                    DataReader.FromBuffer(buf).ReadBytes(bytes);
                    for (int i = 0; i < bytes.Length - 1; i++)
                        if (bytes[i] == 0x08) return bytes[i + 1];
                }
            }
            catch { }
            return 0;
        }

        private static async Task<StreamSocket> Open(RfcommDeviceService svc, int timeoutMs = 6000)
        {
            var socket = new StreamSocket();
            var task = socket.ConnectAsync(svc.ConnectionHostName, svc.ConnectionServiceName,
                                           SocketProtectionLevel.BluetoothEncryptionWithAuthentication).AsTask();
            if (await Task.WhenAny(task, Task.Delay(timeoutMs)) != task)
            {
                socket.Dispose();
                throw new TimeoutException("connect timeout");
            }
            await task;
            return socket;
        }

        // ---------------------------------------------------------------- scan
        private static async Task Scan(int passiveMs, bool doSend)
        {
            W($"=== SonyLinkProbe scan {DateTime.Now:u} passive={passiveMs}ms send={doSend} ===");
            var dev = await FindDevice();
            if (dev == null) { W("WF-1000XM5 not found among paired devices."); return; }

            W($"target {dev.Name} {dev.BluetoothAddress:X12} connStatus={dev.ConnectionStatus}");
            var services = await dev.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
            W($"SDP services: {services.Services.Count}");

            foreach (var svc in services.Services)
            {
                var uuid = svc.ServiceId.Uuid;
                uint ch = await ChannelOf(svc);
                W($"\n--- {uuid} ch={(ch == 0 ? "?" : ch.ToString())} ---");

                StreamSocket socket;
                try { socket = await Open(svc); }
                catch (Exception ex) { W($"  connect failed: 0x{ex.HResult:X8} {Short(ex)}"); continue; }
                W("  CONNECTED");

                var tally = new Tally();
                try { await ReadFor(socket, passiveMs, tally); }
                catch (Exception ex) { W("  io: " + Short(ex)); }
                socket.Dispose();
                tally.Report();

                if (!doSend) continue;

                // fresh connection for the transmit test (a cancelled read aborts the socket)
                try { socket = await Open(svc); }
                catch (Exception ex) { W($"  re-connect failed: 0x{ex.HResult:X8} {Short(ex)}"); continue; }
                try { await SendProbe(socket); } catch (Exception ex) { W("  tx/io: " + Short(ex)); }
                socket.Dispose();
            }
        }

        // --------------------------------------------------------------- watch
        private static async Task Watch(int seconds, string which)
        {
            W($"=== SonyLinkProbe watch {DateTime.Now:u} {seconds}s target={which} ===");
            var dev = await FindDevice();
            if (dev == null) { W("WF-1000XM5 not found."); return; }

            var services = await dev.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
            var svc = services.Services.FirstOrDefault(s =>
                s.ServiceId.Uuid.ToString().Contains(which, StringComparison.OrdinalIgnoreCase));
            if (svc == null)
            {
                foreach (var s in services.Services)
                    if (await ChannelOf(s) == (uint.TryParse(which, out uint c) ? c : 0)) { svc = s; break; }
            }
            if (svc == null) { W($"no service matching '{which}'"); return; }

            uint ch = await ChannelOf(svc);
            W($"service {svc.ServiceId.Uuid} ch={ch}");
            StreamSocket socket;
            try { socket = await Open(svc); } catch (Exception ex) { W($"  connect failed: 0x{ex.HResult:X8} {Short(ex)}"); return; }

            var tally = new Tally();
            W("  connected, recording…");
            try { await ReadFor(socket, seconds * 1000, tally); }
            catch (Exception ex) { W("  io: " + Short(ex)); }
            socket.Dispose();
            tally.Report();
        }

        // ---------------------------------------------------------------- read
        private static async Task ReadFor(StreamSocket socket, int ms, Tally tally)
        {
            var reader = new DataReader(socket.InputStream) { InputStreamOptions = InputStreamOptions.Partial };
            var buffer = new List<byte>(8192);
            var sw = Stopwatch.StartNew();
            var lastData = 0L;

            // Exactly one LoadAsync may be in flight: a second one invalidates the first.
            var pending = reader.LoadAsync(2048).AsTask();
            while (sw.ElapsedMilliseconds < ms)
            {
                if (await Task.WhenAny(pending, Task.Delay(300)) != pending)
                {
                    if (sw.ElapsedMilliseconds > 1000 && sw.ElapsedMilliseconds - lastData > 3000) return;
                    continue;
                }

                uint n;
                try { n = await pending; }
                catch (Exception ex) { W("  load error: " + Short(ex)); return; }
                if (n == 0) return;

                var chunk = new byte[n];
                reader.ReadBytes(chunk);
                lastData = sw.ElapsedMilliseconds;
                tally.Feed(chunk, sw.ElapsedMilliseconds, buffer);
                pending = reader.LoadAsync(2048).AsTask();
            }
        }

        private static async Task SendProbe(StreamSocket socket)
        {
            // MDR-v1-shaped probe: <0x3E> 0C 00 00 00 00 01 00 0D <0x3C>
            var bytes = new byte[] { 0x3E, 0x0C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x0D, 0x3C };
            W($"  [tx] {Hex(bytes, bytes.Length)}");
            var stream = socket.OutputStream.AsStreamForWrite();
            await stream.WriteAsync(bytes, 0, bytes.Length);
            await stream.FlushAsync();

            var reader = new DataReader(socket.InputStream) { InputStreamOptions = InputStreamOptions.Partial };
            var sw = Stopwatch.StartNew();
            int replies = 0;
            while (sw.ElapsedMilliseconds < 2500)
            {
                var load = reader.LoadAsync(2048).AsTask();
                if (await Task.WhenAny(load, Task.Delay(400)) != load) break;
                uint n;
                try { n = await load; } catch { break; }
                if (n == 0) break;
                var buf = new byte[n];
                reader.ReadBytes(buf);
                replies++;
                W($"  [rx-after-tx{replies}] {n}B {Hex(buf, (int)n)}");
            }
            if (replies == 0) W("  (no reply to probe)");
        }

        // --------------------------------------------------------------- utils
        private sealed class Tally
        {
            private readonly List<byte> _buffer = new List<byte>(8192);
            private readonly Dictionary<byte, TypeStat> _stats = new Dictionary<byte, TypeStat>();
            private long _rawBytes;
            private readonly List<byte> _rawHex = new List<byte>(512);

            public void Feed(byte[] chunk, long tMs, List<byte> _)
            {
                _rawBytes += chunk.Length;
                if (_rawHex.Count < 256) _rawHex.AddRange(chunk.Take(256 - _rawHex.Count));
                _buffer.AddRange(chunk);
                while (TryExtract(_buffer, out byte type, out byte seq, out byte[] payload))
                {
                    if (!_stats.TryGetValue(type, out var st)) { st = new TypeStat(type); _stats[type] = st; }
                    st.Add(seq, payload, tMs);
                }
            }

            public void Report()
            {
                W($"  raw bytes: {_rawBytes}");
                if (_rawBytes > 0)
                    W($"  raw hex  : {BitConverter.ToString(_rawHex.ToArray()).Replace("-", " ")}");
                if (_stats.Count == 0) { W("  (no MDR-framed messages decoded)"); return; }
                foreach (var kv in _stats.Values.OrderBy(s => s.Type))
                {
                    double rate = kv.SpanSeconds > 0 ? kv.Count / kv.SpanSeconds : 0;
                    W($"  type={kv.Type,3} frames={kv.Count,5} rate={rate,6:F1}Hz distinct={kv.Distinct,4} " +
                      $"len={kv.MinLen}..{kv.MaxLen} first={kv.FirstHex}");
                }
            }

            private static bool TryExtract(List<byte> buffer, out byte type, out byte seq, out byte[] payload)
            {
                type = 0; seq = 0; payload = null;
                int start = buffer.IndexOf(0x3E);
                if (start < 0) { buffer.Clear(); return false; }
                if (start > 0) buffer.RemoveRange(0, start);
                int end = buffer.IndexOf(0x3C, 1);
                if (end < 0) { if (buffer.Count > 8192) buffer.Clear(); return false; }

                var raw = buffer.GetRange(1, end - 1).ToArray();
                buffer.RemoveRange(0, end + 1);

                var body = new List<byte>(raw.Length);
                for (int i = 0; i < raw.Length; i++)
                {
                    if (raw[i] == 0x3D)
                    {
                        if (i + 1 >= raw.Length) return false;
                        body.Add((byte)(raw[i + 1] + 0x10)); i++;
                    }
                    else body.Add(raw[i]);
                }
                if (body.Count < 7) return false;
                byte sum = 0; for (int i = 0; i < body.Count - 1; i++) sum += body[i];
                if (sum != body[body.Count - 1]) return false;
                type = body[0]; seq = body[1];
                int len = (body[2] << 24) | (body[3] << 16) | (body[4] << 8) | body[5];
                if (len < 0 || len > body.Count - 7) return false;
                payload = body.GetRange(6, len).ToArray();
                return true;
            }

            private sealed class TypeStat
            {
                public readonly byte Type;
                public int Count;
                public int Distinct;
                public int MinLen = int.MaxValue, MaxLen;
                public string FirstHex = "";
                public double SpanSeconds;
                private long _firstT = -1, _lastT;
                private readonly HashSet<string> _seen = new HashSet<string>();

                public TypeStat(byte type) { Type = type; }

                public void Add(byte seq, byte[] payload, long tMs)
                {
                    Count++;
                    if (_firstT < 0) { _firstT = tMs; FirstHex = Hex(payload, Math.Min(payload.Length, 48)); }
                    _lastT = tMs;
                    SpanSeconds = Math.Max(0.001, (_lastT - _firstT) / 1000.0);
                    MinLen = Math.Min(MinLen, payload.Length);
                    MaxLen = Math.Max(MaxLen, payload.Length);
                    if (_seen.Count < 256) if (_seen.Add(Convert.ToBase64String(payload))) Distinct++;
                }
            }
        }

        private static string Hex(byte[] b, int n) => BitConverter.ToString(b, 0, Math.Min(n, b.Length)).Replace("-", " ");

        private static string Short(Exception ex)
        {
            var m = ex.Message.Replace("\r", " ").Replace("\n", " ").Trim();
            return m.Length > 120 ? m.Substring(0, 120) : m;
        }
    }
}


