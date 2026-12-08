using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace RfcommChanProbe
{
    /// <summary>
    /// Connects to a *specific* RFCOMM server channel of a paired Bluetooth device,
    /// bypassing SDP. Sony earbuds are suspected to serve the 25 Hz orientation stream
    /// on a channel that is not advertised in SDP, so the SDP-based WinRT client can
    /// never reach it.
    ///
    /// Usage: RfcommChanProbe &lt;bdaddr hex, e.g. AC800A1000DB&gt; &lt;channel[,channel...]&gt; [seconds]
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

        [DllImport("ws2_32.dll")]
        private static extern int WSAStartup(ushort w, out WSADATA d);
        [DllImport("ws2_32.dll")]
        private static extern IntPtr socket(int af, int type, int protocol);
        [DllImport("ws2_32.dll")]
        private static extern int connect(IntPtr s, IntPtr name, int namelen);
        [DllImport("ws2_32.dll")]
        private static extern int recv(IntPtr s, byte[] buf, int len, int flags);
        [DllImport("ws2_32.dll")]
        private static extern int closesocket(IntPtr s);
        [DllImport("ws2_32.dll")]
        private static extern int WSAGetLastError();
        [DllImport("ws2_32.dll")]
        private static extern int select(int nfds, IntPtr rd, IntPtr wr, IntPtr ex, ref TIMEVAL t);

        private static int Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.WriteLine("usage: RfcommChanProbe <bdaddr-hex> <channels e.g. 20,9,30> [seconds=6]");
                return 2;
            }
            ulong addr = Convert.ToUInt64(args[0].Replace(":", ""), 16);
            int seconds = args.Length > 2 && int.TryParse(args[2], out int s) ? s : 6;
            WSAStartup(0x202, out _);

            foreach (var chText in args[1].Split(','))
            {
                if (Guid.TryParse(chText, out var uuid))
                {
                    Console.WriteLine($"\n===== service {uuid} =====");
                    Probe(addr, 0, seconds, uuid);
                    continue;
                }
                if (!int.TryParse(chText, out int ch)) continue;
                Console.WriteLine($"\n===== channel {ch} =====");
                Probe(addr, (uint)ch, seconds, Guid.Empty);
            }
            return 0;
        }

        private static void Probe(ulong addr, uint channel, int seconds, Guid uuid)
        {
            IntPtr sock = socket(AF_BTH, SOCK_STREAM, BTHPROTO_RFCOMM);
            if (sock == (IntPtr)(-1)) { Console.WriteLine($"  socket failed wsa={WSAGetLastError()}"); return; }

            var sa = new SOCKADDR_BTH
            {
                addressFamily = AF_BTH,
                btAddr = addr,
                serviceClassId = uuid,
                port = channel
            };
            int len = Marshal.SizeOf<SOCKADDR_BTH>();
            IntPtr p = Marshal.AllocHGlobal(len);
            Marshal.StructureToPtr(sa, p, false);
            int rc = connect(sock, p, len);
            int err = WSAGetLastError();
            Marshal.FreeHGlobal(p);

            if (rc != 0)
            {
                Console.WriteLine($"  connect failed wsa={err} ({Describe(err)})");
                closesocket(sock);
                return;
            }
            Console.WriteLine("  CONNECTED");

            var buf = new byte[4096];
            var sw = Stopwatch.StartNew();
            var t0 = sw.Elapsed.TotalSeconds;
            int frames = 0;
            double firstT = 0, lastT = 0;
            var lens = new Dictionary<int, int>();
            var samples = new List<string>();

            while (sw.Elapsed.TotalSeconds - t0 < seconds)
            {
                var tv = new TIMEVAL { tv_sec = 0, tv_usec = 300_000 };
                IntPtr set = Marshal.AllocHGlobal(8 + 8 * 64);
                int sel;
                try
                {
                    Marshal.WriteInt32(set, 1);
                    Marshal.WriteIntPtr(set, 4, sock);
                    sel = select(0, set, IntPtr.Zero, IntPtr.Zero, ref tv);
                }
                finally { Marshal.FreeHGlobal(set); }
                if (sel <= 0) continue;

                int n = recv(sock, buf, buf.Length, 0);
                if (n <= 0) { Console.WriteLine($"  peer closed (wsa={WSAGetLastError()})"); break; }
                frames++;
                double t = sw.Elapsed.TotalSeconds - t0;
                if (frames == 1) firstT = t;
                lastT = t;
                lens[n] = lens.TryGetValue(n, out int c) ? c + 1 : 1;
                if (samples.Count < 12)
                {
                    var sb = new StringBuilder();
                    for (int i = 0; i < Math.Min(n, 40); i++) sb.Append(buf[i].ToString("X2")).Append(' ');
                    samples.Add($"    {t,7:F3}s {n,4}B | {sb}");
                }
            }

            closesocket(sock);

            Console.WriteLine($"  frames={frames}");
            if (frames > 1)
            {
                double span = lastT - firstT;
                Console.WriteLine($"  span={span:F2}s  rate={(span > 0 ? (frames - 1) / span : 0):F1} Hz");
            }
            foreach (var kv in lens) Console.WriteLine($"  len {kv.Key}B x{kv.Value}");
            foreach (var s in samples) Console.WriteLine(s);
        }

        private static string Describe(int e) => e switch
        {
            10049 => "WSAEADDRNOTAVAIL",
            10060 => "WSAETIMEDOUT",
            10061 => "WSAECONNREFUSED",
            10065 => "WSAEHOSTUNREACH",
            10022 => "WSAEINVAL",
            10048 => "WSAEADDRINUSE",
            _ => "other"
        };
    }
}

