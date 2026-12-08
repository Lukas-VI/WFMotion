using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HidEnable
{
    /// <summary>
    /// Tries to make the Sony earbuds' HID sensor start streaming.
    ///
    /// Per the HID Sensor usages spec a custom sensor stays silent until the host
    /// writes a feature report setting the reporting state / power state. We do not
    /// have the report descriptor yet (the BT HID stack refuses to hand it out), so
    /// this tool sweeps one byte at a time through the 40-byte feature report and
    /// listens after each write, reporting the first layout that produces input
    /// reports. All writes are session-local sensor settings and are dropped when
    /// the link goes down.
    ///
    /// Usage: HidEnable [filter=vid_054c] [reportId=1] [dwellMs=400]
    /// </summary>
    internal static class Program
    {
        private const uint DIGCF_PRESENT = 0x02, DIGCF_DEVICEINTERFACE = 0x10;
        private const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3, FILE_FLAG_OVERLAPPED = 0x40000000;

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
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeFileHandle h, byte[] buf, int n, IntPtr read, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(SafeFileHandle h, IntPtr ov, out int got, bool wait);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CancelIo(SafeFileHandle h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateEventW(IntPtr s, bool m, bool i, string n);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, int ms);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ResetEvent(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);

        private const int FeatureLen = 40;
        private const int InputLen = 64;

        private static IntPtr _ov, _evt;

        private static int Main(string[] args)
        {
            string filter = args.Length > 0 ? args[0] : "vid_054c";
            byte reportId = args.Length > 1 ? Convert.ToByte(args[1]) : (byte)1;
            int dwell = args.Length > 2 ? int.Parse(args[2]) : 400;
            double holdSeconds = args.Length > 3 ? double.Parse(args[3]) : 8;
            string outFile = args.Length > 4 ? args[4] : null;
            System.IO.StreamWriter dump = outFile != null ? new System.IO.StreamWriter(outFile, false) { AutoFlush = true } : null;
            dump?.WriteLine($"# HidEnable capture {DateTime.Now:u}");

            string path = null;
            foreach (var p in Enumerate())
                if (p.Contains(filter, StringComparison.OrdinalIgnoreCase)) { path = p; break; }
            if (path == null) { Console.WriteLine("device not found"); return 2; }
            Console.WriteLine($"device: {path}");

            using var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                     IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (h.IsInvalid) { Console.WriteLine($"open failed err={Marshal.GetLastWin32Error()}"); return 3; }
            var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
            if (HidD_GetAttributes(h, ref attr)) Console.WriteLine($"VID=0x{attr.VendorID:X4} PID=0x{attr.ProductID:X4}");

            _ov = Marshal.AllocHGlobal(Marshal.SizeOf<OVERLAPPED2>());
            _evt = CreateEventW(IntPtr.Zero, true, false, null);
            Marshal.StructureToPtr(new OVERLAPPED2 { hEvent = _evt }, _ov, false);

            // baseline: listen without touching anything
            int baseFrames = Listen(h, 1200, out var baseSample);
            Console.WriteLine($"baseline: {baseFrames} frames" + (baseSample != null ? $"  e.g. {baseSample}" : ""));

            // sweep: one set bit at a time through the feature report
            for (int pos = 1; pos < FeatureLen; pos++)
            {
                var feat = new byte[FeatureLen];
                feat[0] = reportId;
                feat[pos] = 0x01;
                if (!HidD_SetFeature(h, feat, FeatureLen))
                {
                    Console.WriteLine($"  set-feature pos {pos} failed err={Marshal.GetLastWin32Error()}");
                    continue;
                }
                int frames = Listen(h, dwell, out string sample);
                if (frames > 0)
                {
                    Console.WriteLine($"\n*** STREAM STARTED after SetFeature(report={reportId}, byte[{pos}]=1): {frames} frames");
                    Console.WriteLine($"    sample: {sample}");
                    // keep reading for a moment to show the cadence
                    for (int k = 0; k < 6; k++)
                    {
                        int f2 = Listen(h, 500, out string s2);
                        Console.WriteLine($"    +{k}: {f2} frames  {s2}");
                    }
                    return 0;
                }
                Console.WriteLine($"  pos {pos}: silent");
            }

            // last resort: all ones (this is what starts the device reporting)
            var all = new byte[FeatureLen];
            for (int i = 0; i < all.Length; i++) all[i] = 0xFF;
            all[0] = reportId;
            HidD_SetFeature(h, all, FeatureLen);
            int fr = Listen(h, 1500, out string sm);
            Console.WriteLine($"all-ones feature: {fr} frames {sm}");

            // hold mode: keep the handle open and print every report
            var holdBuf = new byte[InputLen];
            var sw = Stopwatch.StartNew();
            int shown = 0;
            while (sw.Elapsed.TotalSeconds < holdSeconds)
            {
                if (!ReadFile(h, holdBuf, holdBuf.Length, IntPtr.Zero, _ov))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 997) break;
                    if (WaitForSingleObject(_evt, 150) != 0) { CancelIo(h); ResetEvent(_evt); continue; }
                }
                if (!GetOverlappedResult(h, _ov, out int got, false)) { ResetEvent(_evt); continue; }
                ResetEvent(_evt);
                if (got > 0)
                {
                    var sb = new StringBuilder();
                    for (int i = 0; i < got; i++) sb.Append(holdBuf[i].ToString("X2")).Append(' ');
                    if (shown < 40) Console.WriteLine($"  {sw.Elapsed.TotalSeconds,6:F2}s {got,3}B | {sb}");
                    dump?.WriteLine($"{sw.Elapsed.TotalSeconds:F3} {got} {sb}");
                    shown++;
                }
            }

            CloseHandle(_evt); Marshal.FreeHGlobal(_ov);
            return 0;
        }

        private static int Listen(SafeFileHandle h, int ms, out string sample)
        {
            sample = null;
            var buf = new byte[InputLen];
            var sw = Stopwatch.StartNew();
            int frames = 0;
            while (sw.ElapsedMilliseconds < ms)
            {
                if (!ReadFile(h, buf, buf.Length, IntPtr.Zero, _ov))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 997) break;
                    if (WaitForSingleObject(_evt, 100) != 0) { CancelIo(h); ResetEvent(_evt); continue; }
                }
                if (!GetOverlappedResult(h, _ov, out int got, false)) { ResetEvent(_evt); continue; }
                ResetEvent(_evt);
                if (got > 0)
                {
                    frames++;
                    if (sample == null)
                    {
                        var sb = new StringBuilder();
                        for (int i = 0; i < Math.Min(got, 20); i++) sb.Append(buf[i].ToString("X2")).Append(' ');
                        sample = sb.ToString();
                    }
                }
            }
            return frames;
        }

        private static List<string> Enumerate()
        {
            var result = new List<string>();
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
                    if (SetupDiGetDeviceInterfaceDetail(set, ref ifd, det, req, out _, IntPtr.Zero))
                    {
                        var p = Marshal.PtrToStringUni(IntPtr.Add(det, 4));
                        if (!string.IsNullOrEmpty(p)) result.Add(p);
                    }
                }
                finally { Marshal.FreeHGlobal(det); }
            }
            SetupDiDestroyDeviceInfoList(set);
            return result;
        }
    }
}


