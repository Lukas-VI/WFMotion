using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using WFMotion.Sony;

namespace WFMotion.Sources
{
    /// <summary>
    /// EXPERIMENTAL. Connects to one of the private RFCOMM services that Sony sound
    /// products publish (WF-1000XM5 advertises 10 of them, see docs/FEASIBILITY.md)
    /// and streams everything the earbuds send into the MDR frame parser.
    ///
    /// The transport works today; the *payload decoding* is the open research task:
    /// <see cref="TryDecodePose"/> is the single place to plug in the quaternion
    /// layout once a capture proves that head orientation is actually transmitted.
    /// Until then every frame is written to the frame log for offline analysis.
    /// </summary>
    public sealed class SonyRfcommSource : IPoseSource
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

        private readonly string _nameHint;
        private readonly string _frameLogPath;
        private readonly int _preferredChannel;
        private readonly FrameLogger _logger;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private IntPtr _sock = (IntPtr)(-1);
        private Thread _thread;
        private volatile bool _run;
        private long _frames;
        private string _detail = "not started";

        public SonyRfcommSource(string nameHint = "WF-1000", string frameLogPath = null, int preferredChannel = 30)
        {
            _nameHint = nameHint;
            _preferredChannel = preferredChannel;
            _frameLogPath = frameLogPath ?? Path.Combine(AppContext.BaseDirectory, "sony-frames.log");
            _logger = new FrameLogger(_frameLogPath);
        }

        public string Name => "sony";
        public string Detail => _detail;
        public bool Healthy => _run && _frames > 0;
        public long FrameCount => System.Threading.Interlocked.Read(ref _frames);
        public event Action<Quat, double> PoseReceived;

        public void Start()
        {
            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "sony-rfcomm" };
            _thread.Start();
        }

        private void Loop()
        {
            try
            {
                var dev = ResolveDevice().GetAwaiter().GetResult();
                if (dev == null) { _detail = $"device '{_nameHint}' not found"; return; }

                ulong addr = dev.BluetoothAddress;
                _detail = $"{dev.Name} {addr:X12}";

                var services = dev.GetRfcommServicesAsync(BluetoothCacheMode.Uncached).AsTask().GetAwaiter().GetResult();
                Guid chosen = Guid.Empty;
                uint channel = 0;
                foreach (var svc in services.Services)
                {
                    var uuid = svc.ServiceId.Uuid;
                    uint ch = 0;
                    try
                    {
                        var attrs = svc.GetSdpRawAttributesAsync(BluetoothCacheMode.Uncached).AsTask().GetAwaiter().GetResult();
                        if (attrs.TryGetValue(0x0004, out var buf))
                        {
                            var bytes = new byte[buf.Length];
                            Windows.Storage.Streams.DataReader.FromBuffer(buf).ReadBytes(bytes);
                            for (int i = 0; i < bytes.Length - 1; i++)
                                if (bytes[i] == 0x08) { ch = bytes[i + 1]; break; }
                        }
                    }
                    catch { }
                    if ((int)ch == _preferredChannel) { chosen = uuid; channel = ch; break; }
                }

                _sock = Connect(addr, chosen, channel);
                if (_sock == (IntPtr)(-1))
                {
                    _detail = $"connect failed (wsa={WSAGetLastError()}), earbuds powered on and connected?";
                    return;
                }
                _detail = $"connected {chosen} ch={channel}; logging frames -> {Path.GetFileName(_frameLogPath)}";

                var buffer = new List<byte>(4096);
                var chunk = new byte[2048];
                while (_run)
                {
                    int n = recv(_sock, chunk, chunk.Length, 0);
                    if (n <= 0) { _detail = $"link closed (wsa={WSAGetLastError()})"; break; }
                    for (int i = 0; i < n; i++) buffer.Add(chunk[i]);

                    while (Sony.MdrFrame.TryExtract(buffer, out byte type, out byte seq, out byte[] payload))
                    {
                        System.Threading.Interlocked.Increment(ref _frames);
                        if (TryDecodePose(type, payload, out var q))
                            PoseReceived?.Invoke(q, _clock.Elapsed.TotalSeconds);
                        else
                            _logger.Write(type, seq, payload);
                    }
                }
            }
            catch (Exception ex) { _detail = "error: " + ex.Message; }
            finally
            {
                if (_sock != (IntPtr)(-1)) { closesocket(_sock); _sock = (IntPtr)(-1); }
            }
        }

        /// <summary>
        /// TODO(research): decode head orientation from a Sony vendor message.
        /// Candidate layouts to test against a real capture, in order of likelihood:
        ///   a) 4 x int16 (Q14/Q15 fixed point, XYZW or WXYZ)
        ///   b) 4 x float32 (little endian)
        ///   c) 3 x int16 Euler in 0.01 deg units
        /// Identification hint: a pose stream must update at a steady 10-100 Hz and
        /// change monotonically while the head rotates on a single axis.
        /// </summary>
        private static bool TryDecodePose(byte dataType, byte[] payload, out Quat q)
        {
            q = Quat.Identity;
            return false;
        }

        private static async Task<BluetoothDevice> ResolveDevice()
        {
            var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            foreach (var info in await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(selector))
            {
                BluetoothDevice d = null;
                try { d = await BluetoothDevice.FromIdAsync(info.Id); } catch { }
                if (d?.Name != null && d.Name.Contains("WF-1000", StringComparison.OrdinalIgnoreCase)) return d;
            }
            return null;
        }

        private static IntPtr Connect(ulong addr, Guid serviceUuid, uint channel)
        {
            var s = socket(AF_BTH, SOCK_STREAM, BTHPROTO_RFCOMM);
            if (s == (IntPtr)(-1)) return s;

            var sa = new SOCKADDR_BTH { addressFamily = AF_BTH, btAddr = addr, serviceClassId = serviceUuid, port = channel };
            int len = Marshal.SizeOf<SOCKADDR_BTH>();
            IntPtr p = Marshal.AllocHGlobal(len);
            Marshal.StructureToPtr(sa, p, false);
            int rc = connect(s, p, len);
            Marshal.FreeHGlobal(p);

            if (rc != 0) { closesocket(s); return (IntPtr)(-1); }
            return s;
        }

        public void Stop() => _run = false;

        public void Dispose()
        {
            Stop();
            if (_sock != (IntPtr)(-1)) { closesocket(_sock); _sock = (IntPtr)(-1); }
            _logger.Dispose();
        }
    }
}

