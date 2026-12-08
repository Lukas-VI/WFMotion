using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace BtProbe
{
    // Read-only diagnostic probe: what does the paired Sony WF-1000XM5 actually expose
    // over (a) Classic SDP/RFCOMM and (b) BLE GATT notifications on this PC?
    internal static class Program
    {
        private static readonly StringBuilder Log = new StringBuilder();
        private static readonly object LogLock = new object();

        private static void W(string s)
        {
            lock (LogLock)
            {
                Console.WriteLine(s);
                Log.AppendLine(s);
            }
        }

        private static async Task<int> Main(string[] args)
        {
            int listenSeconds = 25;
            if (args.Length > 0 && int.TryParse(args[0], out int secs)) listenSeconds = secs;

            W("=== BtProbe " + DateTime.Now.ToString("u") + " ===");

            // ---------- 1. paired Classic devices ----------
            W("\n--- [1] Paired devices (Classic) ---");
            var targets = new List<BluetoothDevice>();
            try
            {
                var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
                var infos = await DeviceInformation.FindAllAsync(selector);
                foreach (var info in infos)
                {
                    BluetoothDevice dev = null;
                    try { dev = await BluetoothDevice.FromIdAsync(info.Id); } catch (Exception ex) { W($"  [warn] FromIdAsync failed: {ex.Message}"); }
                    if (dev == null) continue;
                    W($"  {dev.Name} | {dev.BluetoothAddress:X12} | connected={dev.ConnectionStatus} | {info.Id}");
                    targets.Add(dev);
                }
            }
            catch (Exception ex)
            {
                W("  [error] classic enumeration: " + ex.Message);
            }

            // ---------- 2. BLE advertisements ----------
            W("\n--- [2] BLE advertisement scan (8s) ---");
            var seen = new ConcurrentDictionary<ulong, (string name, short rssi, string uuids)>();
            try
            {
                var watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Active
                };
                watcher.Received += (s, e) =>
                {
                    var uuids = string.Join(",", e.Advertisement.ServiceUuids.Select(u => u.ToString()));
                    seen[e.BluetoothAddress] = (e.Advertisement.LocalName ?? "", e.RawSignalStrengthInDBm, uuids);
                };
                watcher.Start();
                await Task.Delay(8000);
                watcher.Stop();
                foreach (var kv in seen.OrderByDescending(k => k.Value.rssi))
                {
                    W($"  {kv.Key:X12} rssi={kv.Value.rssi,4} name='{kv.Value.name}' svc=[{kv.Value.uuids}]");
                }
            }
            catch (Exception ex)
            {
                W("  [error] advertisement scan: " + ex.Message);
            }

            // ---------- 3. Classic SDP records ----------
            W("\n--- [3] Classic SDP records ---");
            foreach (var dev in targets.Where(d => d.Name?.Contains("WF-1000", StringComparison.OrdinalIgnoreCase) == true
                                               || d.Name?.Contains("Sony", StringComparison.OrdinalIgnoreCase) == true))
            {
                W($"  device: {dev.Name} ({dev.BluetoothAddress:X12})");
                try
                {
                    var res = await dev.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
                    W($"    SDP error={res.Error}, count={res.Services.Count}");
                    foreach (var svc in res.Services)
                    {
                        string attrInfo = "";
                        try
                        {
                            var attrs = await svc.GetSdpRawAttributesAsync(BluetoothCacheMode.Uncached);
                            var parts = new List<string>();
                            foreach (var kv in attrs)
                            {
                                var r = Windows.Storage.Streams.DataReader.FromBuffer(kv.Value);
                                var bytes = new byte[kv.Value.Length];
                                r.ReadBytes(bytes);
                                parts.Add($"0x{kv.Key:X4}={BitConverter.ToString(bytes).Replace("-", "")}");
                            }
                            attrInfo = " attrs: " + string.Join(" ; ", parts);
                        }
                        catch (Exception ex) { attrInfo = " attrs unreadable: " + ex.Message; }
                        W($"    [{svc.ServiceId.Uuid}] {svc.ServiceId.AsString()} host={svc.ConnectionHostName} port={svc.ConnectionServiceName}{attrInfo}");
                    }
                }
                catch (Exception ex)
                {
                    W("    [error] SDP: " + ex.Message);
                }
            }

            // ---------- 4. BLE GATT enumeration + notification sniff ----------
            W("\n--- [4] BLE GATT enumeration & notification sniff ---");
            ulong leAddr = 0;
            // prefer an advertisement match, else reuse the classic address of the paired XM5
            var advMatch = seen.Keys.FirstOrDefault();
            var classicXm5 = targets.FirstOrDefault(d => d.Name?.Contains("WF-1000", StringComparison.OrdinalIgnoreCase) == true);
            if (classicXm5 != null) leAddr = classicXm5.BluetoothAddress;
            else if (advMatch != 0) leAddr = advMatch;
            if (leAddr == 0)
            {
                W("  no candidate LE address found");
            }
            else
            {
                W($"  target LE address: {leAddr:X12}");
                BluetoothLEDevice le = null;
                try
                {
                    le = await BluetoothLEDevice.FromBluetoothAddressAsync(leAddr, BluetoothAddressType.Public);
                }
                catch (Exception ex) { W("  FromBluetoothAddressAsync error: " + ex.Message); }
                if (le == null) W("  LE device object == null (not LE-paired / not reachable over LE)");
                else
                {
                    W($"  LE device: name='{le.Name}' status={le.ConnectionStatus} deviceId={le.DeviceId}");
                    GattDeviceServicesResult svcRes = null;
                    try { svcRes = await le.GetGattServicesAsync(BluetoothCacheMode.Uncached); }
                    catch (Exception ex) { W("  GetGattServicesAsync error: " + ex.Message); }
                    if (svcRes != null)
                    {
                        W($"  GATT status={svcRes.Status} services={svcRes.Services.Count}");
                        var subs = new List<(GattCharacteristic ch, Counter counter, string path)>();
                        var counters = new ConcurrentDictionary<string, Counter>();
                        foreach (var svc in svcRes.Services)
                        {
                            W($"   service {svc.Uuid}");
                            GattCharacteristicsResult chRes = null;
                            try { chRes = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Uncached); }
                            catch (Exception ex) { W("     chars error: " + ex.Message); }
                            if (chRes == null) continue;
                            foreach (var ch in chRes.Characteristics)
                            {
                                var props = ch.CharacteristicProperties.ToString();
                                var path = $"    char {ch.Uuid} [{props}]";
                                string valueHex = "";
                                try
                                {
                                    var vr = await ch.ReadValueAsync(BluetoothCacheMode.Uncached);
                                    if (vr.Status == GattCommunicationStatus.Success)
                                    {
                                        var bytes = new byte[vr.Value.Length];
                                        Windows.Storage.Streams.DataReader.FromBuffer(vr.Value).ReadBytes(bytes);
                                        valueHex = " value=" + BitConverter.ToString(bytes).Replace("-", "");
                                    }
                                }
                                catch { }
                                W(path + valueHex);

                                bool notifiable = (ch.CharacteristicProperties & (GattCharacteristicProperties.Notify | GattCharacteristicProperties.Indicate)) != 0;
                                if (!notifiable) continue;
                                var counter = counters.GetOrAdd(ch.Uuid.ToString(), _ => new Counter());
                                ch.ValueChanged += (s, e) =>
                                {
                                    var bytes = new byte[e.CharacteristicValue.Length];
                                    Windows.Storage.Streams.DataReader.FromBuffer(e.CharacteristicValue).ReadBytes(bytes);
                                    counter.Add(bytes);
                                };
                                try
                                {
                                    var st = await ch.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
                                    W($"      subscribe -> {st}");
                                    if (st == GattCommunicationStatus.Success) subs.Add((ch, counter, ch.Uuid.ToString()));
                                }
                                catch (Exception ex) { W("      subscribe error: " + ex.Message); }
                            }
                        }

                        W($"  listening {listenSeconds}s for notifications... (move/shake the earbuds NOW)");
                        await Task.Delay(listenSeconds * 1000);

                        W("\n  --- notification summary ---");
                        foreach (var s in subs)
                        {
                            var c = counters[s.path];
                            W($"   {s.path}: frames={c.Count} rate={c.RateHz:F1}Hz distinct={c.DistinctCount} first={c.FirstHex} last={c.LastHex}");
                        }
                        if (subs.Count == 0) W("   (no notifiable characteristics could be subscribed)");
                    }
                }
            }

            var outPath = Path.Combine(AppContext.BaseDirectory, $"btprobe-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            try { File.WriteAllText(outPath, Log.ToString()); Console.WriteLine("\nlog written: " + outPath); } catch { }
            return 0;
        }

        private sealed class Counter
        {
            private readonly object _lock = new object();
            private DateTime _first = DateTime.MinValue, _last = DateTime.MinValue;
            private readonly HashSet<string> _distinct = new HashSet<string>();
            public int Count { get; private set; }
            public string FirstHex { get; private set; } = "";
            public string LastHex { get; private set; } = "";
            public int DistinctCount { get { lock (_lock) return _distinct.Count; } }
            public double RateHz
            {
                get
                {
                    lock (_lock)
                    {
                        if (Count < 2) return 0;
                        var span = (_last - _first).TotalSeconds;
                        return span <= 0 ? 0 : (Count - 1) / span;
                    }
                }
            }
            public void Add(byte[] data)
            {
                var hex = BitConverter.ToString(data).Replace("-", "");
                lock (_lock)
                {
                    if (_first == DateTime.MinValue) _first = DateTime.UtcNow;
                    _last = DateTime.UtcNow;
                    Count++;
                    if (_distinct.Count < 64) _distinct.Add(hex);
                    if (Count == 1) FirstHex = hex;
                    LastHex = hex;
                }
            }
        }
    }
}

