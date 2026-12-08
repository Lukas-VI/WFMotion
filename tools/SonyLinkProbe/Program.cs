using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace SonyLinkProbe
{
    /// <summary>
    /// Probes every vendor RFCOMM service the paired Sony earbuds advertise.
    /// Opens a Winsock AF_BTH stream socket per service UUID (two resolution
    /// strategies: by SDP service class GUID, then by raw RFCOMM channel),
    /// listens passively, then sends one MDR-v1-shaped frame and logs replies.
    /// </summary>
    internal static class Program
    {
        private const int AF_BTH = 32;
        private const int SOCK_STREAM = 1;
        private const int BTHPROTO_RFCOMM = 3;

        [StructLayout(LayoutKind.Explicit, Size = 40)]
        private struct SOCKADDR_BTH
        {
            [FieldOffset(0)] public ushort addressFamily;
            [FieldOffset(8)] public ulong btAddr;
            [FieldOffset(16)] public Guid serviceClassId;
            [FieldOffset(32)] public uint port;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WSADATA
        {
            public ushort wVersion, wHighVersion;
            public IntPtr szDescription, szSystemStatus;
            public ushort iMaxSockets, iMaxUdpDg;
            public IntPtr lpVendorInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TIMEVAL { public int tv_sec; public int tv_usec; }

        [DllImport("ws2_32.dll", CharSet = CharSet.Ansi)]
        private static extern int WSAStartup(ushort wVersionRequested, out WSADATA lpWSAData);
        [DllImport("ws2_32.dll")]
        private static extern int WSACleanup();
        [DllImport("ws2_32.dll")]
        private static extern IntPtr socket(int af, int type, int protocol);
        [DllImport("ws2_32.dll")]
        private static extern int connect(IntPtr s, IntPtr name, int namelen);
        [DllImport("ws2_32.dll")]
        private static extern int send(IntPtr s, byte[] buf, int len, int flags);
        [DllImport("ws2_32.dll")]
        private static extern int recv(IntPtr s, byte[] buf, int len, int flags);
        [DllImport("ws2_32.dll")]
        private static extern int closesocket(IntPtr s);
        [DllImport("ws2_32.dll")]
        private static extern int WSAGetLastError();
        [DllImport("ws2_32.dll")]
        private static extern int select(int nfds, IntPtr readfds, IntPtr writefds, IntPtr exceptfds, ref TIMEVAL timeout);

        private static readonly StringBuilder Log = new StringBuilder();
        private static void W(string s) { Console.WriteLine(s); Log.AppendLine(s); }

        private static async Task<int> Main(string[] args)
        {
            int passiveMs = args.Length > 0 && int.TryParse(args[0], out int a) ? a : 2500;
            bool doSend = !(args.Length > 1 && args[1] == "nosend");
            string only = args.Length > 2 ? args[2] : null; // optional UUID substring filter

            W($"=== SonyLinkProbe {DateTime.Now:u} (passive={passiveMs}ms send={doSend} filter={only ?? "*"}) ===");
            WSAStartup(0x202, out _);

            BluetoothDevice dev = null;
            var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            foreach (var info in await DeviceInformation.FindAllAsync(selector))
            {
                BluetoothDevice d = null;
                try { d = await BluetoothDevice.FromIdAsync(info.Id); } catch { }
                if (d?.Name != null && d.Name.Contains("WF-1000", StringComparison.OrdinalIgnoreCase)) { dev = d; break; }
            }
            if (dev == null) { W("WF-1000XM5 not found among paired devices."); return 2; }

            ulong addr = dev.BluetoothAddress;
            var svcRes = await dev.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
            W($"target {dev.Name} {addr:X12} connStatus={dev.ConnectionStatus} services={svcRes.Services.Count}");

            foreach (var svc in svcRes.Services)
            {
                var uuid = svc.ServiceId.Uuid;
                if (only != null && !uuid.ToString().Contains(only, StringComparison.OrdinalIgnoreCase)) continue;

                uint channel = 0;
                try
                {
                    var attrs = await svc.GetSdpRawAttributesAsync(BluetoothCacheMode.Uncached);
                    if (attrs.TryGetValue(0x0004, out var buf))
                    {
                        var bytes = new byte[buf.Length];
                        Windows.Storage.Streams.DataReader.FromBuffer(buf).ReadBytes(bytes);
                        for (int i = 0; i < bytes.Length - 1; i++)
                            if (bytes[i] == 0x08) { channel = bytes[i + 1]; break; }
                    }
                }
                catch { }

                W($"\n--- {uuid}  ch={(channel == 0 ? "?" : channel.ToString())} ---");
                IntPtr s = ConnectByGuid(addr, uuid);
                if (s == (IntPtr)(-1))
                {
                    W("  guid-connect failed, trying raw channel...");
                    s = ConnectByChannel(addr, channel);
                }
                if (s == (IntPtr)(-1)) continue;

                W("  CONNECTED");
                Listen(s, passiveMs);
                if (doSend) SendProbe(s);
                closesocket(s);
            }

            try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, $"sonyprobe-{DateTime.Now:yyyyMMdd-HHmmss}.log"), Log.ToString()); } catch { }
            WSACleanup();
            return 0;
        }

        private static IntPtr ConnectByGuid(ulong addr, Guid uuid)
            => ConnectCore(addr, uuid, 0, "guid");

        private static IntPtr ConnectByChannel(ulong addr, uint channel)
            => channel == 0 ? (IntPtr)(-1) : ConnectCore(addr, Guid.Empty, channel, $"ch{channel}");

        private static IntPtr ConnectCore(ulong addr, Guid uuid, uint port, string label)
        {
            IntPtr s = socket(AF_BTH, SOCK_STREAM, BTHPROTO_RFCOMM);
            if (s == (IntPtr)(-1)) { W($"  socket() failed wsa={WSAGetLastError()}"); return s; }

            var sa = new SOCKADDR_BTH { addressFamily = AF_BTH, btAddr = addr, serviceClassId = uuid, port = port };
            int len = Marshal.SizeOf<SOCKADDR_BTH>();
            IntPtr p = Marshal.AllocHGlobal(len);
            Marshal.StructureToPtr(sa, p, false);
            int rc = connect(s, p, len);
            int err = WSAGetLastError();
            Marshal.FreeHGlobal(p);
            if (rc != 0)
            {
                W($"  [{label}] connect failed wsa={err} ({DescribeWsa(err)})");
                closesocket(s);
                return (IntPtr)(-1);
            }
            return s;
        }

        private static int WaitReadable(IntPtr s, int micros)
        {
            var tmo = new TIMEVAL { tv_sec = 0, tv_usec = micros };
            IntPtr set = Marshal.AllocHGlobal(8 + 8 * 64);
            try
            {
                Marshal.WriteInt32(set, 1);
                Marshal.WriteIntPtr(set, 4, s);
                return select(0, set, IntPtr.Zero, IntPtr.Zero, ref tmo);
            }
            finally { Marshal.FreeHGlobal(set); }
        }

        private static void Listen(IntPtr s, int ms)
        {
            var buf = new byte[2048];
            var sw = Stopwatch.StartNew();
            int frames = 0;
            while (sw.ElapsedMilliseconds < ms)
            {
                if (WaitReadable(s, 300_000) <= 0) break;
                int n = recv(s, buf, buf.Length, 0);
                if (n <= 0) { W($"  recv closed n={n} wsa={WSAGetLastError()}"); return; }
                frames++;
                W($"  [rx{frames}] {n}B {Hex(buf, n)}");
                if (frames > 40) break;
            }
            if (frames == 0) W("  (silent)");
        }

        private static void SendProbe(IntPtr s)
        {
            // <0x3E> escaped(<type=12 DATA_MDR><seq=0><BE32 len=1><0x00><sum>) <0x3C>
            var body = new List<byte> { 12, 0, 0, 0, 0, 1, 0x00 };
            byte sum = 0; foreach (var b in body) sum += b;
            body.Add(sum);
            var framed = new List<byte> { 0x3E };
            foreach (var b in body)
            {
                if (b == 0x3C || b == 0x3D || b == 0x3E) { framed.Add(0x3D); framed.Add((byte)(b - 16)); }
                else framed.Add(b);
            }
            framed.Add(0x3C);
            var bytes = framed.ToArray();
            W($"  [tx] {Hex(bytes, bytes.Length)}");
            int sent = send(s, bytes, bytes.Length, 0);
            W($"  send={sent} wsa={WSAGetLastError()}");

            var buf = new byte[2048];
            var sw = Stopwatch.StartNew();
            int replies = 0;
            while (sw.ElapsedMilliseconds < 2000)
            {
                if (WaitReadable(s, 300_000) <= 0) break;
                int n = recv(s, buf, buf.Length, 0);
                if (n <= 0) break;
                replies++;
                W($"  [rx-after-tx{replies}] {n}B {Hex(buf, n)}");
            }
            if (replies == 0) W("  (no reply to probe)");
        }

        private static string Hex(byte[] b, int n) => BitConverter.ToString(b, 0, Math.Min(n, 96)).Replace("-", " ");

        private static string DescribeWsa(int e) => e switch
        {
            10049 => "WSAEADDRNOTAVAIL",
            10060 => "WSAETIMEDOUT",
            10061 => "WSAECONNREFUSED",
            10065 => "WSAEHOSTUNREACH",
            10050 => "WSAENETDOWN",
            10051 => "WSAENETUNREACH",
            10022 => "WSAEINVAL",
            _ => "other"
        };
    }
}
