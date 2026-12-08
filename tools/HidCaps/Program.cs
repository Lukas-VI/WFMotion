using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HidCaps
{
    /// <summary>
    /// Inspects one HID collection in depth: capabilities, the raw report descriptor,
    /// and whether an input report can be pulled on demand.
    ///
    /// This is the step that reveals the 13-byte payload layout of the Sony earbuds'
    /// "HID custom sensor" (Usage Page 0x20 / Usage 0xE1) without any sniffing.
    ///
    /// Usage: HidCaps [filter substring]   (default: 054c)
    /// </summary>
    internal static class Program
    {
        private const uint DIGCF_PRESENT = 0x02;
        private const uint DIGCF_DEVICEINTERFACE = 0x10;
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;

        private const uint IOCTL_HID_GET_REPORT_DESCRIPTOR = 0x000B0001;
        private const uint IOCTL_HID_GET_REPORT = 0x000B0004;
        private const uint IOCTL_HID_SET_IDLE = 0x000B000A;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID, ProductID, VersionNumber; }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
                          NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
                          NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_VALUE_CAPS
        {
            public ushort UsagePage;
            public byte ReportID;
            public bool IsAlias;
            public ushort BitField;
            public ushort LinkCollection;
            public ushort LinkUsage, LinkUsagePage;
            public bool IsRange, IsStringRange, IsDesignatorRange, IsAbsolute;
            public bool HasNull;
            public byte Reserved;
            public ushort BitSize, ReportCount;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public ushort[] Reserved2;
            public uint UnitsExp, Units;
            public int LogicalMin, LogicalMax, PhysicalMin, PhysicalMax;
            public ushort UsageMin, UsageMax;
            public ushort StringMin, StringMax, DesignatorMin, DesignatorMax, DataIndexMin, DataIndexMax;
        }

        [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
        [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
        [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr p);
        [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr p, ref HIDP_CAPS c);
        [DllImport("hid.dll")] private static extern int HidP_GetValueCaps(int type, [Out] HIDP_VALUE_CAPS[] caps, ref ushort len, IntPtr p);
        [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetInputReport(SafeFileHandle h, byte[] buf, int len);
        [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buf, int len);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr w, uint f);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref SP_DEVICE_INTERFACE_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref SP_DEVICE_INTERFACE_DATA d, IntPtr det, int size, out int req, IntPtr devInfo);
        [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string n, uint a, uint s, IntPtr sec, uint d, uint fl, IntPtr t);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int bytes, IntPtr ov);

        // METHOD_NEITHER IOCTLs take the target pointer as the "input buffer" itself
        private static int TryNeitherIoctl(SafeFileHandle h, uint code, IntPtr target, int size)
        {
            var inBuf = BitConverter.GetBytes(target.ToInt64());
            var dummy = new byte[1];
            bool ok = DeviceIoControl(h, code, inBuf, inBuf.Length, dummy, 0, out int bytes, IntPtr.Zero);
            if (!ok)
            {
                Console.WriteLine($"    ioctl 0x{code:X8} failed err={Marshal.GetLastWin32Error()}");
                return 0;
            }
            return bytes > 0 ? bytes : size;
        }

        private static int Main(string[] args)
        {
            string filter = args.Length > 0 ? args[0] : "054c";
            foreach (var path in Enumerate())
            {
                if (!path.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                Console.WriteLine($"\n=== {path} ===");
                Inspect(path);
            }
            return 0;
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

        private static void Inspect(string path)
        {
            using var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                     IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) { Console.WriteLine($"  cannot open (err={Marshal.GetLastWin32Error()})"); return; }

            var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
            if (HidD_GetAttributes(h, ref attr))
                Console.WriteLine($"  VID=0x{attr.VendorID:X4} PID=0x{attr.ProductID:X4} ver=0x{attr.VersionNumber:X4}");

            if (HidD_GetPreparsedData(h, out IntPtr prep))
            {
                var caps = new HIDP_CAPS { Reserved = new ushort[17] };
                if (HidP_GetCaps(prep, ref caps) >= 0)
                {
                    Console.WriteLine($"  UsagePage=0x{caps.UsagePage:X4} Usage=0x{caps.Usage:X4}");
                    Console.WriteLine($"  InputReportByteLength={caps.InputReportByteLength} FeatureReportByteLength={caps.FeatureReportByteLength}");
                    Console.WriteLine($"  NumberInputValueCaps={caps.NumberInputValueCaps} NumberFeatureValueCaps={caps.NumberFeatureValueCaps} LinkCollections={caps.NumberLinkCollectionNodes}");

                    if (caps.NumberInputValueCaps > 0)
                    {
                        var arr = new HIDP_VALUE_CAPS[caps.NumberInputValueCaps];
                        ushort len = caps.NumberInputValueCaps;
                        if (HidP_GetValueCaps(0 /*HidP_Input*/, arr, ref len, prep) >= 0)
                        {
                            Console.WriteLine("  input value caps:");
                            for (int i = 0; i < len; i++)
                            {
                                var v = arr[i];
                                Console.WriteLine($"    report={v.ReportID} page=0x{v.UsagePage:X4} usage=0x{v.UsageMin:X4}" +
                                                  $" bits={v.BitSize} count={v.ReportCount} log=[{v.LogicalMin},{v.LogicalMax}]" +
                                                  $" phys=[{v.PhysicalMin},{v.PhysicalMax}] unitsExp={v.UnitsExp} units=0x{v.Units:X}");
                            }
                        }
                    }
                }
                HidD_FreePreparsedData(prep);
            }

            // raw report descriptor (IOCTL is METHOD_NEITHER: pass a pointer inside the buffer)
            var desc = new byte[4096];
            IntPtr descPtr = Marshal.AllocHGlobal(desc.Length);
            var ptrBytes = BitConverter.GetBytes(descPtr.ToInt64());
            int got = TryNeitherIoctl(h, IOCTL_HID_GET_REPORT_DESCRIPTOR, descPtr, desc.Length);
            if (got > 0)
            {
                Marshal.Copy(descPtr, desc, 0, Math.Min(got, desc.Length));
            }
            Marshal.FreeHGlobal(descPtr);
            if (got > 0)
            {
                Console.WriteLine($"  report descriptor ({got} bytes):");
                for (int i = 0; i < got; i += 16)
                {
                    var sb = new StringBuilder();
                    for (int j = i; j < Math.Min(i + 16, got); j++) sb.Append(desc[j].ToString("X2")).Append(' ');
                    Console.WriteLine($"    {i,4:X4}: {sb}");
                }
            }
            else Console.WriteLine($"  report descriptor unavailable (err={Marshal.GetLastWin32Error()})");

            // try to pull an input report (report id 1) on demand
            var buf = new byte[64];
            buf[0] = 0x01;
            if (HidD_GetInputReport(h, buf, buf.Length))
            {
                var sb = new StringBuilder();
                for (int i = 0; i < Math.Min(buf.Length, 32); i++) sb.Append(buf[i].ToString("X2")).Append(' ');
                Console.WriteLine($"  HidD_GetInputReport(1) -> {sb}");
            }
            else Console.WriteLine($"  HidD_GetInputReport(1) failed (err={Marshal.GetLastWin32Error()})");

            var feat = new byte[64];
            feat[0] = 0x01;
            if (HidD_GetFeature(h, feat, feat.Length))
            {
                var sb = new StringBuilder();
                for (int i = 0; i < Math.Min(feat.Length, 32); i++) sb.Append(feat[i].ToString("X2")).Append(' ');
                Console.WriteLine($"  HidD_GetFeature(1) -> {sb}");
            }
            else Console.WriteLine($"  HidD_GetFeature(1) failed (err={Marshal.GetLastWin32Error()})");
        }
    }
}

