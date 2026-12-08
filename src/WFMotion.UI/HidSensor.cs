using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace WFMotion.UI
{
    /// <summary>
    /// Reads the Sony earbuds' HID sensor collection ("HID 自定义传感器",
    /// Usage Page 0x20 / Usage 0xE1) at ~25 Hz.
    ///
    /// Two quirks discovered by experiment:
    ///  1. the collection only appears after Windows is made to re-read SDP
    ///     (unpair/re-pair), and the inbox HID-sensor driver must be replaced by
    ///     the generic "HID-compliant device" driver;
    ///  2. the device stays silent until the host writes its 40-byte feature
    ///     report - writing all-0xFF (report id 1) makes it stream input reports.
    /// </summary>
    public sealed class HidSensor : IDisposable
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
        [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buf, int len);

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

        private readonly ushort _vid;
        private readonly byte _reportId;
        private readonly byte _fill;
        private Thread _thread;
        private volatile bool _run;
        private SafeFileHandle _handle;
        private IntPtr _ov, _evt;

        public event Action<byte[], double> ReportReceived;
        public string DevicePath { get; private set; }
        public string LastError { get; private set; }
        public bool Enabled { get; private set; }

        public HidSensor(ushort vid = 0x054C, byte reportId = 1, byte featureFill = 0xFF)
        {
            _vid = vid;
            _reportId = reportId;
            _fill = featureFill;
        }

        public static List<(string path, ushort vid, ushort pid)> Enumerate()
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

        public bool Start(out string error)
        {
            error = null;
            var all = Enumerate();
            var match = all.Find(t => t.vid == _vid);
            if (match.path == null)
            {
                error = $"找不到 VID 0x{_vid:X4} 的 HID 集合。请确认：1) 耳机已配对连接；2) 该集合已改用「符合 HID 标准的设备」驱动（设备管理器里 HID 自定义传感器 → 更新驱动）。";
                LastError = error;
                return false;
            }

            DevicePath = match.path;
            int lastErr = 0;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                _handle = CreateFile(match.path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                     IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
                if (!_handle.IsInvalid) break;
                lastErr = Marshal.GetLastWin32Error();
                System.Threading.Thread.Sleep(200);
            }
            if (_handle == null || _handle.IsInvalid)
            {
                error = $"打开 HID 设备失败 (err={lastErr})。可能被另一个 WFMotion 实例占用——请关掉其它实例后重试。";
                LastError = error;
                return false;
            }

            var feature = new byte[40];
            for (int i = 0; i < feature.Length; i++) feature[i] = _fill;
            feature[0] = _reportId;
            Enabled = HidD_SetFeature(_handle, feature, feature.Length);

            _ov = Marshal.AllocHGlobal(Marshal.SizeOf<OVERLAPPED2>());
            _evt = CreateEventW(IntPtr.Zero, true, false, null);
            Marshal.StructureToPtr(new OVERLAPPED2 { hEvent = _evt }, _ov, false);

            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "hid-sensor" };
            _thread.Start();
            return true;
        }

        private void Loop()
        {
            var buf = new byte[64];
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (_run)
            {
                if (!ReadFile(_handle, buf, buf.Length, IntPtr.Zero, _ov))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != ERROR_IO_PENDING) { LastError = $"ReadFile err={err}"; break; }
                    if (WaitForSingleObject(_evt, 200) != 0) { CancelIo(_handle); ResetEvent(_evt); continue; }
                }
                if (!GetOverlappedResult(_handle, _ov, out int got, false)) { ResetEvent(_evt); continue; }
                ResetEvent(_evt);
                if (got <= 0) continue;

                var frame = new byte[got];
                Array.Copy(buf, frame, got);
                try { ReportReceived?.Invoke(frame, clock.Elapsed.TotalSeconds); } catch { }
            }
        }

        public void Stop()
        {
            _run = false;
            try { _thread?.Join(500); } catch { }
            if (_ov != IntPtr.Zero) { Marshal.FreeHGlobal(_ov); _ov = IntPtr.Zero; }
            if (_evt != IntPtr.Zero) { CloseHandle(_evt); _evt = IntPtr.Zero; }
            try { _handle?.Dispose(); } catch { }
            _handle = null;
        }

        public void Dispose() => Stop();
    }
}

