using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace L2capProbe
{
    /// <summary>
    /// Tries to open a raw L2CAP channel (SOCK_SEQPACKET + BTHPROTO_L2CAP) to a given
    /// PSM of a paired device. Windows historically only allows RFCOMM from user mode,
    /// so this is the experiment that decides whether the earbuds' HID interrupt
    /// channel (PSM 0x0013) - the 25 Hz pose feed - can be read without any driver work.
    ///
    /// Usage: L2capProbe &lt;bdaddr-hex&gt; &lt;psm[,psm...]&gt; [seconds]
    /// </summary>
    internal static class Program
    {
        private const int AF_BTH = 32;
        private const int SOCK_SEQPACKET = 5;
        private const int BTHPROTO_L2CAP = 0x0100;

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
            if (args.Length < 2) { Console.WriteLine("usage: L2capProbe <bdaddr-hex> <psm,...> [seconds]"); return 2; }
            ulong addr = Convert.ToUInt64(args[0].Replace(":", ""), 16);
            int seconds = args.Length > 2 && int.TryParse(args[2], out int s) ? s : 4;
            WSAStartup(0x202, out _);

            foreach (var t in args[1].Split(','))
            {
                int psm = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? Convert.ToInt32(t, 16)
                    : int.Parse(t);
                Console.WriteLine($"\n===== PSM 0x{psm:X4} =====");
                Probe(addr, (uint)psm, seconds);
            }
            return 0;
        }

        private static void Probe(ulong addr, uint psm, int seconds)
        {
            IntPtr sock = socket(AF_BTH, SOCK_SEQPACKET, BTHPROTO_L2CAP);
            if (sock == (IntPtr)(-1))
            {
                Console.WriteLine($"  socket(SOCK_SEQPACKET, BTHPROTO_L2CAP) failed wsa={WSAGetLastError()}");
                return;
            }

            var sa = new SOCKADDR_BTH { addressFamily = AF_BTH, btAddr = addr, serviceClassId = Guid.Empty, port = psm };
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

            Console.WriteLine("  CONNECTED (raw L2CAP accepted!)");
            var buf = new byte[4096];
            var sw = Stopwatch.StartNew();
            int frames = 0;
            double t0 = -1, tLast = -1;
            while (sw.Elapsed.TotalSeconds < seconds)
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
                if (n <= 0) { Console.WriteLine($"  peer closed wsa={WSAGetLastError()}"); break; }
                frames++;
                double t = sw.Elapsed.TotalSeconds;
                if (t0 < 0) t0 = t;
                tLast = t;
                if (frames <= 12)
                {
                    var sb = new StringBuilder();
                    for (int i = 0; i < Math.Min(n, 32); i++) sb.Append(buf[i].ToString("X2")).Append(' ');
                    Console.WriteLine($"    {t,6:F3}s {n,4}B | {sb}");
                }
            }
            if (frames > 1)
                Console.WriteLine($"  frames={frames} rate={(frames - 1) / Math.Max(0.001, tLast - t0):F1} Hz");
            else
                Console.WriteLine($"  frames={frames}");
            closesocket(sock);
        }

        private static string Describe(int e) => e switch
        {
            10049 => "WSAEADDRNOTAVAIL",
            10060 => "WSAETIMEDOUT",
            10061 => "WSAECONNREFUSED",
            10065 => "WSAEHOSTUNREACH",
            10022 => "WSAEINVAL",
            10047 => "WSAEAFNOSUPPORT",
            10043 => "WSAEPROTONOSUPPORT",
            10044 => "WSAESOCKTNOSUPPORT",
            10050 => "WSAENETDOWN",
            _ => "other"
        };
    }
}
