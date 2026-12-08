using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace MdrProbe
{
    /// <summary>
    /// Speaks the Sony "MDR" framed protocol over the earbuds' private RFCOMM channel
    /// (WF-1000XM5: service 956C7B26-…, server channel 9) from a plain Windows user
    /// process, and logs every reply.
    ///
    /// Frame layout (verified against Sony's own app traffic):
    ///   &lt;0x3E&gt; escape( &lt;dataType&gt; &lt;seq&gt; &lt;BE32 payloadLen&gt; &lt;payload&gt; &lt;sum8&gt; ) &lt;0x3C&gt;
    ///   dataType 0x0C = DATA_MDR (v1 command), 0x01 = ACK
    ///
    /// Modes:
    ///   MdrProbe test                    - one harmless v1 command (VPT off), prints replies
    ///   MdrProbe send 3E0C0000000001 00  - send a raw payload (hex) and print replies
    ///   MdrProbe fuzz 0 64 300           - send {cmd,0,0} for cmd in [start,end), 300 ms apart
    /// </summary>
    internal static class Program
    {
        private static StreamSocket _socket;
        private static DataReader _reader;
        private static Task<uint> _pending;
        private static byte _seq;
        private static readonly StringBuilder Log = new StringBuilder();

        private static async Task<int> Main(string[] args)
        {
            string mode = args.Length > 0 ? args[0] : "test";

            var dev = await FindDevice();
            if (dev == null) { Console.WriteLine("WF-1000XM5 not found among paired devices"); return 2; }
            var services = await dev.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
            var svc = services.Services.FirstOrDefault(s => s.ServiceId.Uuid.ToString()
                                                        .StartsWith("956c7b26", StringComparison.OrdinalIgnoreCase))
                      ?? services.Services.FirstOrDefault();
            if (svc == null) { Console.WriteLine("no RFCOMM service"); return 3; }

            _socket = new StreamSocket();
            try
            {
                await _socket.ConnectAsync(svc.ConnectionHostName, svc.ConnectionServiceName,
                                           SocketProtectionLevel.BluetoothEncryptionWithAuthentication);
            }
            catch (Exception ex) { Console.WriteLine($"connect failed: {ex.Message}"); return 4; }

            Console.WriteLine($"connected to {svc.ServiceId.Uuid}");
            _reader = new DataReader(_socket.InputStream) { InputStreamOptions = InputStreamOptions.Partial };
            _pending = _reader.LoadAsync(2048).AsTask();

            switch (mode)
            {
                case "test":
                    await SendAndListen(new byte[] { 72, 0, 0 }, 1500, "VPT off");
                    break;

                case "send":
                {
                    var payload = HexToBytes(string.Join("", args.Skip(1)));
                    await SendAndListen(payload, 1500, "raw");
                    break;
                }

                case "fuzz":
                {
                    int start = args.Length > 1 ? Convert.ToInt32(args[1], args[0].StartsWith("0x") ? 16 : 10) : 0;
                    int end = args.Length > 2 ? Convert.ToInt32(args[2]) : 64;
                    int gap = args.Length > 3 ? int.Parse(args[3]) : 300;
                    Console.WriteLine($"fuzzing command bytes {start}..{end - 1} on dataType 0x0C");
                    for (int cmd = start; cmd < end; cmd++)
                    {
                        var pl = new byte[] { (byte)cmd, 0x00, 0x00 };
                        var replies = await SendAndListen(pl, gap, $"cmd {cmd}");
                        if (replies.Count > 0)
                            Console.WriteLine($"*** cmd {cmd}: {replies.Count} replie(s)");
                        await Task.Delay(Math.Max(60, gap / 4));
                    }
                    break;
                }
            }

            try { _socket.Dispose(); } catch { }
            return 0;
        }

        private static async Task<BluetoothDevice> FindDevice()
        {
            foreach (var i in await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true)))
            {
                if (i.Name != null && i.Name.Contains("WF-1000", StringComparison.OrdinalIgnoreCase))
                    return await BluetoothDevice.FromIdAsync(i.Id);
            }
            return null;
        }

        private static async Task<List<string>> SendAndListen(byte[] payload, int ms, string label)
        {
            var frame = Build(payload, 0x0C, _seq++);
            Console.WriteLine($"→ {label}: {Hex(frame)}");
            var stream = _socket.OutputStream.AsStreamForWrite();
            await stream.WriteAsync(frame, 0, frame.Length);
            await stream.FlushAsync();

            var replies = new List<string>();
            var sw = Stopwatch.StartNew();
            var buf = new List<byte>();
            while (sw.ElapsedMilliseconds < ms)
            {
                if (await Task.WhenAny(_pending, Task.Delay(100)) != _pending) continue;
                uint n = await _pending;
                if (n == 0) break;
                var chunk = new byte[n];
                _reader.ReadBytes(chunk);
                _pending = _reader.LoadAsync(2048).AsTask();
                buf.AddRange(chunk);

                while (TryExtract(buf, out byte dt, out byte seq, out byte[] body))
                {
                    string line = $"← type=0x{dt:X2} seq={seq} len={body.Length} | {Hex(body)}";
                    Console.WriteLine(line);
                    replies.Add(line);
                    Log.AppendLine(line);
                }
            }
            return replies;
        }

        private static byte[] Build(byte[] payload, byte dataType, byte seq)
        {
            var body = new List<byte> { dataType, seq };
            body.Add((byte)(payload.Length >> 24));
            body.Add((byte)(payload.Length >> 16));
            body.Add((byte)(payload.Length >> 8));
            body.Add((byte)payload.Length);
            body.AddRange(payload);
            byte sum = 0; foreach (var b in body) sum += b;
            body.Add(sum);

            var framed = new List<byte> { 0x3E };
            foreach (var b in body)
            {
                if (b == 0x3C || b == 0x3D || b == 0x3E) { framed.Add(0x3D); framed.Add((byte)(b - 0x10)); }
                else framed.Add(b);
            }
            framed.Add(0x3C);
            return framed.ToArray();
        }

        private static bool TryExtract(List<byte> buffer, out byte dataType, out byte seq, out byte[] payload)
        {
            dataType = 0; seq = 0; payload = null;
            int start = buffer.IndexOf(0x3E);
            if (start < 0) { buffer.Clear(); return false; }
            if (start > 0) buffer.RemoveRange(0, start);
            int end = buffer.IndexOf(0x3C, 1);
            if (end < 0) return false;

            var raw = buffer.GetRange(1, end - 1).ToArray();
            buffer.RemoveRange(0, end + 1);

            var body = new List<byte>();
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] == 0x3D) { if (i + 1 >= raw.Length) return false; body.Add((byte)(raw[i + 1] + 0x10)); i++; }
                else body.Add(raw[i]);
            }
            if (body.Count < 7) return false;
            byte sum = 0; for (int i = 0; i < body.Count - 1; i++) sum += body[i];
            if (sum != body[body.Count - 1]) return false;
            dataType = body[0]; seq = body[1];
            int len = (body[2] << 24) | (body[3] << 16) | (body[4] << 8) | body[5];
            if (len < 0 || len > body.Count - 7) return false;
            payload = body.GetRange(6, len).ToArray();
            return true;
        }

        private static byte[] HexToBytes(string s)
        {
            s = s.Replace(" ", "").Replace("-", "").Replace("0x", "");
            var r = new byte[s.Length / 2];
            for (int i = 0; i < r.Length; i++) r[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
            return r;
        }

        private static string Hex(byte[] b) => BitConverter.ToString(b, 0, Math.Min(b.Length, 96)).Replace("-", " ");
    }
}

