using System;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace BtRepair
{
    /// <summary>
    /// Unpairs and re-pairs a paired Bluetooth device from user mode, which forces Windows
    /// to re-read the device's SDP records and recreate every service devnode - including
    /// the HID one that hidbth.sys failed to instantiate for the Sony earbuds.
    ///
    /// Usage: BtRepair &lt;name substring&gt; [pair|unpair|both]
    /// </summary>
    internal static class Program
    {
        private static async Task<int> Main(string[] args)
        {
            string hint = args.Length > 0 ? args[0] : "WF-1000";
            string mode = args.Length > 1 ? args[1] : "both";

            var info = await Find(hint);
            if (info == null) { Console.WriteLine($"paired device matching '{hint}' not found"); return 2; }
            Console.WriteLine($"found: {info.Name}  id={info.Id}  paired={info.Pairing.IsPaired}  canPair={info.Pairing.CanPair}");

            if (mode is "unpair" or "both")
            {
                Console.WriteLine("unpairing…");
                var r = await info.Pairing.UnpairAsync();
                Console.WriteLine($"  UnpairAsync -> status={r.Status}  (0=paired/ok)");
                if (r.Status != DeviceUnpairingResultStatus.Unpaired && r.Status != DeviceUnpairingResultStatus.AlreadyUnpaired)
                {
                    Console.WriteLine("  unpair failed, stopping");
                    return 3;
                }
                await Task.Delay(1500);
            }

            if (mode is "pair" or "both")
            {
                var again = await Find(hint);
                if (again == null)
                {
                    Console.WriteLine("device no longer enumerable after unpair - put the earbuds in pairing mode and pair from Windows Settings");
                    return 4;
                }
                Console.WriteLine($"re-pairing {again.Name} (canPair={again.Pairing.CanPair}, isPaired={again.Pairing.IsPaired})…");
                var p = await again.Pairing.PairAsync(DevicePairingProtectionLevel.Default);
                Console.WriteLine($"  PairAsync -> status={p.Status}");
                if (p.Status != DevicePairingResultStatus.Paired && p.Status != DevicePairingResultStatus.AlreadyPaired)
                {
                    Console.WriteLine("  pairing not completed; pair from Windows Settings → 蓝牙和设备 → 添加设备");
                    return 5;
                }
                await Task.Delay(2000);
                var after = await Find(hint);
                if (after != null) Console.WriteLine($"done: {after.Name} paired={after.Pairing.IsPaired}");
            }
            return 0;
        }

        private static async Task<DeviceInformation> Find(string hint)
        {
            var selector = BluetoothDevice.GetDeviceSelector();
            var all = await DeviceInformation.FindAllAsync(selector);
            foreach (var i in all)
            {
                if (i.Name != null && i.Name.Contains(hint, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return null;
        }
    }
}
