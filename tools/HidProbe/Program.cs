using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace HidProbe
{
    /// <summary>
    /// Enumerates every HID collection Windows knows about, opens each one and listens
    /// for input reports, so a head-tracking HID device can be identified.
    ///
    /// Context: the Sony earbuds send a 25 Hz, 15-byte uplink stream that turned out to
    /// be HID: 0xA1 (input report) + report ID + 13 payload bytes on L2CAP PSM 0x0013
    /// (HID interrupt). If Windows bound that HID device, this tool can read it without
    /// any driver work - exactly what WFMotion needs.
    ///
    /// Usage: HidProbe [seconds] [filter substring]
    /// </summary>
    internal static class Program
    {
        private const uint DIGCF_PRESENT = 0x02;
        private const uint DIGCF_DEVICEINTERFACE = 0x10;
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x01;
        private const uint FILE_SHARE_WRITE = 0x02;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDD_ATTRIBUTES
        {
            public int Size;
            public ushort VendorID;
            public ushort ProductID;
            public ushort VersionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OVERLAPPED2
        {
            public IntPtr Internal, InternalHigh;
            public int Offset, OffsetHigh;
            public IntPtr hEvent;
        }

        [DllImport("hid.dll")]
        private static extern void HidD_GetHidGuid(out Guid guid);
        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr pp);
        [DllImport("hid.dll")]
        private static extern bool HidD_FreePreparsedData(IntPtr p);
        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(IntPtr preparsed, ref HIDP_CAPS caps);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr enumerator, IntPtr hwnd, uint flags);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, int index, ref SP_DEVICE_INTERFACE_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA ifData, IntPtr detail, int detailSize, out int required, IntPtr devInfo);
        [DllImport("setupapi.dll")]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(SafeFileHandle h, byte[] buf, int toRead, IntPtr read, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(SafeFileHandle h, IntPtr ov, out int transferred, bool wait);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIo(SafeFileHandle h);

        private static int Main(string[] args)
        {
            int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 5;
            string filter = args.Length > 1 && args[1] != "-" ? args[1] : null;
            string dumpFile = args.Length > 2 ? args[2] : null;
            System.IO.StreamWriter dump = null;
            if (dumpFile != null)
            {
                dump = new System.IO.StreamWriter(dumpFile, false) { AutoFlush = true };
                dump.WriteLine($"# HidProbe dump {DateTime.Now:u} filter={filter}");
            }

            HidD_GetHidGuid(out Guid hidGuid);
            IntPtr set = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == (IntPtr)(-1)) { Console.WriteLine("SetupDiGetClassDevs failed"); return 2; }

            var paths = new List<string>();
            var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref ifData); i++)
            {
                SetupDiGetDeviceInterfaceDetail(set, ref ifData, IntPtr.Zero, 0, out int required, IntPtr.Zero);
                if (required <= 0) continue;
                IntPtr detail = Marshal.AllocHGlobal(required);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6); // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA
                    if (SetupDiGetDeviceInterfaceDetail(set, ref ifData, detail, required, out _, IntPtr.Zero))
                    {
                        string path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                        if (!string.IsNullOrEmpty(path)) paths.Add(path);
                    }
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
            SetupDiDestroyDeviceInfoList(set);

            Console.WriteLine($"HID interfaces found: {paths.Count}\n");

            var results = new List<(string path, string desc, int frames, string sample, int len, double rate)>();
            foreach (var path in paths)
            {
                string desc = Describe(path);
                if (filter != null && !path.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                   && !desc.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                var (frames, len, sample, rate) = Listen(path, seconds, dump);
                results.Add((path, desc, frames, sample, len, rate));
            }

            Console.WriteLine("\n================ summary ================");
            foreach (var r in results)
            {
                Console.WriteLine($"[{r.frames,4} frames {r.rate,6:F1} Hz len={r.len,3}] {r.desc}");
                if (r.sample != null) Console.WriteLine($"        sample: {r.sample}");
            }
            return 0;
        }

        private static string Describe(string path)
        {
            using var h = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return "(cannot open)";
            var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
            string ids = HidD_GetAttributes(h, ref attr) ? $"VID_{attr.VendorID:X4}&PID_{attr.ProductID:X4} v{attr.VersionNumber:X4}" : "?";
            // the interface path carries the parent device instance, which contains the BT MAC
            return ids + "  " + path;
        }

        private static (int frames, int len, string sample, double rate) Listen(string path, int seconds, System.IO.StreamWriter dump = null)
        {
            using var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE,
                                     FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero,
                                     OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (h.IsInvalid) return (0, 0, null, 0);

            int bufLen = 64;
            if (HidD_GetPreparsedData(h, out IntPtr prep))
            {
                var caps = new HIDP_CAPS { Reserved = new ushort[17] };
                if (HidP_GetCaps(prep, ref caps) >= 0 && caps.InputReportByteLength > 0)
                    bufLen = Math.Max(64, (int)caps.InputReportByteLength);
                HidD_FreePreparsedData(prep);
            }

            var buf = new byte[bufLen];
            var ov = Marshal.AllocHGlobal(Marshal.SizeOf<OVERLAPPED2>());
            var evt = CreateEventW(IntPtr.Zero, true, false, null);
            Marshal.StructureToPtr(new OVERLAPPED2 { hEvent = evt }, ov, false);

            var sw = Stopwatch.StartNew();
            int frames = 0, lastLen = 0;
            string sample = null;
            double firstT = 0, lastT = 0;

            while (sw.Elapsed.TotalSeconds < seconds)
            {
                if (!ReadFile(h, buf, buf.Length, IntPtr.Zero, ov))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 997) break; // ERROR_IO_PENDING
                    if (WaitForSingleObject(evt, 500) != 0) { CancelIo(h); ResetEvent(evt); continue; }
                }
                if (!GetOverlappedResult(h, ov, out int got, false)) { ResetEvent(evt); continue; }
                ResetEvent(evt);

                if (got > 0)
                {
                    frames++;
                    lastLen = got;
                    double t = sw.Elapsed.TotalSeconds;
                    if (frames == 1) firstT = t;
                    lastT = t;
                    if (sample == null)
                    {
                        var sb = new StringBuilder();
                        for (int i = 0; i < Math.Min(got, 24); i++) sb.Append(buf[i].ToString("X2")).Append(' ');
                        sample = sb.ToString();
                    }
                    if (dump != null)
                    {
                        var sb = new StringBuilder();
                        for (int i = 0; i < got; i++) sb.Append(buf[i].ToString("X2")).Append(' ');
                        dump.WriteLine($"{sw.Elapsed.TotalSeconds:F3} {got,3} {sb}");
                    }
                }
            }

            CloseHandle(evt);
            Marshal.FreeHGlobal(ov);
            double span = lastT - firstT;
            return (frames, lastLen, sample, span > 0 ? (frames - 1) / span : 0);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateEventW(IntPtr sec, bool manual, bool initial, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr h, int ms);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ResetEvent(IntPtr h);
    }
}


