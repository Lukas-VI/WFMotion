using System;
using System.Runtime.InteropServices;

namespace BtServiceToggle
{
    /// <summary>
    /// Toggles a Bluetooth *service* of a paired device from user mode.
    /// BluetoothSetServiceState() is normally used for RFCOMM services, but it also
    /// drives the BTHENUM child devnode for L2CAP-based profiles - which is exactly
    /// what we need to make hidbth.sys open the HID control (0x11) / interrupt (0x13)
    /// channels of the Sony earbuds so Windows creates a readable HID collection.
    ///
    /// Usage: BtServiceToggle &lt;bdaddr-hex&gt; [serviceGuid] [on|off]
    ///   default guid = 00001124-0000-1000-8000-00805F9B34FB (HID)
    /// </summary>
    internal static class Program
    {
        private const uint BLUETOOTH_SERVICE_DISABLE = 0;
        private const uint BLUETOOTH_SERVICE_ENABLE = 1;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            public int dwSize;
            public bool fReturnAuthenticated;
            public bool fReturnRemembered;
            public bool fReturnUnknown;
            public bool fReturnConnected;
            public bool fIssueInquiry;
            public byte cTimeoutMultiplier;
            public IntPtr hRadio;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SYSTEMTIME
        {
            public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BLUETOOTH_ADDRESS
        {
            public ulong ullLong;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BLUETOOTH_DEVICE_INFO
        {
            public int dwSize;
            public BLUETOOTH_ADDRESS Address;
            public uint ulClassofDevice;
            public bool fConnected;
            public bool fRemembered;
            public bool fAuthenticated;
            public SYSTEMTIME stLastSeen;
            public SYSTEMTIME stLastUsed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BLUETOOTH_FIND_RADIO_PARAMS
        {
            public int dwSize;
        }

        [DllImport("bthprops.cpl", SetLastError = true)]
        private static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS p, out IntPtr phRadio);
        [DllImport("bthprops.cpl", SetLastError = true)]
        private static extern bool BluetoothFindRadioClose(IntPtr h);
        [DllImport("bthprops.cpl", SetLastError = true)]
        private static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS p, ref BLUETOOTH_DEVICE_INFO info);
        [DllImport("bthprops.cpl", SetLastError = true)]
        private static extern bool BluetoothFindNextDevice(IntPtr h, ref BLUETOOTH_DEVICE_INFO info);
        [DllImport("bthprops.cpl", SetLastError = true)]
        private static extern bool BluetoothFindDeviceClose(IntPtr h);
        [DllImport("bthprops.cpl", SetLastError = true)]
        private static extern uint BluetoothSetServiceState(IntPtr hRadio, ref BLUETOOTH_DEVICE_INFO info, ref Guid guid, uint flags);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr h);

        private static int Main(string[] args)
        {
            if (args.Length < 1)
            {
                Console.WriteLine("usage: BtServiceToggle <bdaddr-hex> [serviceGuid] [on|off]");
                return 2;
            }
            ulong addr = Convert.ToUInt64(args[0].Replace(":", ""), 16);
            Guid svc = args.Length > 1 ? Guid.Parse(args[1]) : new Guid("00001124-0000-1000-8000-00805F9B34FB");
            bool enable = args.Length <= 2 || !args[2].Equals("off", StringComparison.OrdinalIgnoreCase);

            var radioParams = new BLUETOOTH_FIND_RADIO_PARAMS { dwSize = Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>() };
            IntPtr radioFind = BluetoothFindFirstRadio(ref radioParams, out IntPtr radio);
            if (radioFind == IntPtr.Zero) { Console.WriteLine($"no radio (err={Marshal.GetLastWin32Error()})"); return 3; }

            try
            {
                var search = new BLUETOOTH_DEVICE_SEARCH_PARAMS
                {
                    dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
                    fReturnAuthenticated = true,
                    fReturnRemembered = true,
                    fReturnUnknown = true,
                    fReturnConnected = true,
                    fIssueInquiry = false,
                    cTimeoutMultiplier = 2,
                    hRadio = radio
                };
                var info = new BLUETOOTH_DEVICE_INFO { dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>() };
                IntPtr find = BluetoothFindFirstDevice(ref search, ref info);
                if (find == IntPtr.Zero) { Console.WriteLine("no devices"); return 4; }

                bool found = false;
                do
                {
                    if (info.Address.ullLong == addr)
                    {
                        found = true;
                        Console.WriteLine($"device: {info.szName} connected={info.fConnected} remembered={info.fRemembered}");
                        uint rc = BluetoothSetServiceState(radio, ref info, ref svc, enable ? BLUETOOTH_SERVICE_ENABLE : BLUETOOTH_SERVICE_DISABLE);
                        Console.WriteLine($"BluetoothSetServiceState({svc}, {(enable ? "enable" : "disable")}) -> {rc} (0 = ok), lastErr={Marshal.GetLastWin32Error()}");
                        break;
                    }
                } while (BluetoothFindNextDevice(find, ref info));
                BluetoothFindDeviceClose(find);

                if (!found) { Console.WriteLine($"device {args[0]} not found in the radio's list"); return 5; }
            }
            finally
            {
                BluetoothFindRadioClose(radioFind);
                CloseHandle(radio);
            }
            return 0;
        }
    }
}
