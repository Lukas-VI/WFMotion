using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace WFMotion.Sources
{
    /// <summary>
    /// Sony WF-1000XM5 head-tracking source over the standard Bluetooth HID sensor
    /// collection (Usage Page 0x20 / Usage 0xE1, report id 1, 14-byte input reports
    /// at ~25 Hz).
    ///
    /// Requirements on the Windows side (one-time, see docs/FEASIBILITY.md):
    ///  * the earbuds must be re-paired so Windows re-reads SDP and creates the HID
    ///    collection, and that collection must be bound to the generic
    ///    "HID-compliant device" driver instead of the inbox HID-sensor driver;
    ///  * the host must write the 40-byte feature report to make the sensor stream
    ///    (default: report id 1 filled with 0xFF).
    ///
    /// Payload layout measured on real hardware: 13 data bytes = three int16 LE
    /// channels at offsets 0 / 2 / 4, scale ~0.01 °/unit, plus a trailing counter.
    /// Axis order measured by single-axis motions: yaw←C, pitch←A, roll←B.
    /// </summary>
    public sealed class SonyHidSource : IPoseSource
    {
        private const uint DIGCF_PRESENT = 0x02, DIGCF_DEVICEINTERFACE = 0x10;
        private const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        private const int ERROR_IO_PENDING = 997;

        [StructLayout(LayoutKind.Sequential)] private struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)] private struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID, ProductID, VersionNumber; }
        [StructLayout(LayoutKind.Sequential)] private struct OVERLAPPED2 { public IntPtr Internal, InternalHigh; public int Offset, OffsetHigh; public IntPtr hEvent; }

        [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
        [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, int len);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr w, uint f);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref SP_DEVICE_INTERFACE_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref SP_DEVICE_INTERFACE_DATA d, IntPtr det, int size, out int req, IntPtr devInfo);
        [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string n, uint a, uint s, IntPtr sec, uint d, uint fl, IntPtr t);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeFileHandle h, byte[] b, int n, IntPtr read, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(SafeFileHandle h, IntPtr ov, out int got, bool wait);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CancelIo(SafeFileHandle h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateEventW(IntPtr s, bool m, bool i, string n);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, int ms);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ResetEvent(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);

        public ushort VendorId = 0x054C;
        public byte ReportId = 1;
        public byte FeatureFill = 0xFF;
        /// <summary>字段偏移（相对 13 字节数据体）：A / B / C。</summary>
        public int OffsetA = 0, OffsetB = 2, OffsetC = 4;
        /// <summary>轴排列：yaw/pitch/roll 各取自哪个字段，实测 "CAB"。</summary>
        public string Order = "CAB";
        public double ScaleYaw = 0.01, ScalePitch = 0.01, ScaleRoll = 0.01;
        public bool InvertYaw, InvertPitch, InvertRoll;

        private Thread _thread;
        private volatile bool _run;
        private SafeFileHandle _handle;
        private IntPtr _ov, _evt;
        private string _detail = "not started";

        public string Name => "sony-hid";
        public string Detail => _detail;
        public bool Healthy => _run && _frames > 0;
        public long FrameCount => System.Threading.Interlocked.Read(ref _frames);
        public event Action<Quat, double> PoseReceived;

        private long _frames;

        public void Start()
        {
            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "sony-hid" };
            _thread.Start();
        }

        private void Loop()
        {
            try
            {
                string path = null;
                foreach (var (p, vid, pid) in Enumerate())
                    if (vid == VendorId) { path = p; break; }

                if (path == null)
                {
                    _detail = $"未找到 VID 0x{VendorId:X4} 的 HID 集合（需重新配对 + 换成通用 HID 驱动）";
                    return;
                }

                _handle = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                     IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
                if (_handle.IsInvalid) { _detail = $"打开 HID 失败 err={Marshal.GetLastWin32Error()}"; return; }

                var feature = new byte[40];
                for (int i = 0; i < feature.Length; i++) feature[i] = FeatureFill;
                feature[0] = ReportId;
                HidD_SetFeature(_handle, feature, feature.Length);

                _ov = Marshal.AllocHGlobal(Marshal.SizeOf<OVERLAPPED2>());
                _evt = CreateEventW(IntPtr.Zero, true, false, null);
                Marshal.StructureToPtr(new OVERLAPPED2 { hEvent = _evt }, _ov, false);

                _detail = "HID 已连接，等待报文";
                var buf = new byte[64];
                var clock = System.Diagnostics.Stopwatch.StartNew();

                while (_run)
                {
                    if (!ReadFile(_handle, buf, buf.Length, IntPtr.Zero, _ov))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != ERROR_IO_PENDING) { _detail = $"ReadFile err={err}"; break; }
                        if (WaitForSingleObject(_evt, 200) != 0) { CancelIo(_handle); ResetEvent(_evt); continue; }
                    }
                    if (!GetOverlappedResult(_handle, _ov, out int got, false)) { ResetEvent(_evt); continue; }
                    ResetEvent(_evt);
                    if (got <= 1) continue;

                    System.Threading.Interlocked.Increment(ref _frames);
                    if (TryDecode(buf, got, out var q))
                        PoseReceived?.Invoke(q, clock.Elapsed.TotalSeconds);
                }
            }
            catch (Exception ex) { _detail = "error: " + ex.Message.Split('\n')[0]; }
            finally
            {
                if (_ov != IntPtr.Zero) { Marshal.FreeHGlobal(_ov); _ov = IntPtr.Zero; }
                if (_evt != IntPtr.Zero) { CloseHandle(_evt); _evt = IntPtr.Zero; }
                try { _handle?.Dispose(); } catch { }
            }
        }

        private bool TryDecode(byte[] report, int len, out Quat q)
        {
            q = Quat.Identity;
            // report[0] = report id, data body starts at 1
            int body = 1;
            if (len < body + 6) return false;

            short a = BitConverter.ToInt16(report, body + OffsetA);
            short b = BitConverter.ToInt16(report, body + OffsetB);
            short c = BitConverter.ToInt16(report, body + OffsetC);
            double[] ch = { a, b, c };

            string order = string.IsNullOrEmpty(Order) || Order.Length < 3 ? "ABC" : Order.ToUpperInvariant();
            int Idx(char ch2) => ch2 switch { 'B' => 1, 'C' => 2, _ => 0 };

            double yaw = ScaleYaw * ch[Idx(order[0])] * (InvertYaw ? -1 : 1);
            double pitch = ScalePitch * ch[Idx(order[1])] * (InvertPitch ? -1 : 1);
            double roll = ScaleRoll * ch[Idx(order[2])] * (InvertRoll ? -1 : 1);

            if (!double.IsFinite(yaw) || !double.IsFinite(pitch) || !double.IsFinite(roll)) return false;
            q = Quat.FromEulerDeg(yaw, pitch, roll);
            return true;
        }

        private static List<(string path, ushort vid, ushort pid)> Enumerate()
        {
            var list = new List<(string, ushort, ushort)>();
            HidD_GetHidGuid(out Guid g);
            IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            var ifd = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref ifd); i++)
            {
                SetupDiGetDeviceInterfaceDetail(set, ref ifd, IntPtr.Zero, 0, out int req, IntPtr.Zero);
                if (req <= 0) continue;
                IntPtr det = Marshal.AllocHGlobal(req);
                try
                {
                    Marshal.WriteInt32(det, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref ifd, det, req, out _, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringUni(IntPtr.Add(det, 4));
                    if (string.IsNullOrEmpty(path)) continue;
                    using var h = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                    if (h.IsInvalid) continue;
                    var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                    if (HidD_GetAttributes(h, ref attr)) list.Add((path, attr.VendorID, attr.ProductID));
                }
                finally { Marshal.FreeHGlobal(det); }
            }
            SetupDiDestroyDeviceInfoList(set);
            return list;
        }

        public void Stop() => _run = false;

        public void Dispose()
        {
            Stop();
            try { _thread?.Join(500); } catch { }
            try { _handle?.Dispose(); } catch { }
        }
    }
}
