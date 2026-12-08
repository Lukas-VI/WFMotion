using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;
using WFMotion.Sony;

namespace WFMotion.Sources
{
    /// <summary>
    /// EXPERIMENTAL. Attaches to one of the private RFCOMM services that Sony sound
    /// products publish (WF-1000XM5 exposes 10 of them, see docs/FEASIBILITY.md) and
    /// feeds everything the earbuds send into the MDR frame parser.
    ///
    /// Verified on 2026-12-08: a third-party Windows host can connect without the
    /// Sony app and receives plaintext MDR frames (device list on channel 9, a
    /// heartbeat on channel 30). What is still missing is the *subscribe* command
    /// that turns on a head-pose stream, and the payload layout:
    /// plug both into <see cref="TryDecodePose"/> once a phone capture proves them.
    /// </summary>
    public sealed class SonyRfcommSource : IPoseSource
    {
        private readonly string _nameHint;
        private readonly string _frameLogPath;
        private readonly int _preferredChannel;
        private readonly FrameLogger _logger;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private System.Threading.Tasks.Task _task;
        private StreamSocket _socket;
        private volatile bool _run;
        private long _frames;
        private long _rawBytes;
        private string _detail = "not started";

        public SonyRfcommSource(string nameHint = "WF-1000", string frameLogPath = null, int preferredChannel = 9)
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
            _task = System.Threading.Tasks.Task.Run(LoopAsync);
        }

        private async System.Threading.Tasks.Task LoopAsync()
        {
            try
            {
                var dev = await ResolveDeviceAsync();
                if (dev == null) { _detail = $"device '{_nameHint}' not found"; return; }

                var services = await dev.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
                RfcommDeviceService chosen = null;
                uint chosenChannel = 0;
                foreach (var svc in services.Services)
                {
                    uint ch = await ChannelOfAsync(svc);
                    if ((int)ch == _preferredChannel) { chosen = svc; chosenChannel = ch; break; }
                }
                chosen ??= services.Services.FirstOrDefault();

                _detail = $"{dev.Name} {dev.BluetoothAddress:X12} ch={chosenChannel}";

                _socket = new StreamSocket();
                try
                {
                    await _socket.ConnectAsync(chosen.ConnectionHostName, chosen.ConnectionServiceName,
                                               SocketProtectionLevel.BluetoothEncryptionWithAuthentication);
                }
                catch (Exception ex)
                {
                    _detail = $"connect failed: {ex.Message.Split('\n')[0]}";
                    return;
                }

                _detail = $"connected {chosen.ServiceId.Uuid} ch={chosenChannel}; raw={System.Threading.Interlocked.Read(ref _rawBytes)}B frames={System.Threading.Interlocked.Read(ref _frames)}";
                var reader = new DataReader(_socket.InputStream) { InputStreamOptions = InputStreamOptions.Partial };
                var buffer = new List<byte>(8192);

                // exactly one LoadAsync may be in flight; a second one invalidates the first
                var pending = reader.LoadAsync(2048).AsTask();
                while (_run)
                {
                    if (await System.Threading.Tasks.Task.WhenAny(pending, System.Threading.Tasks.Task.Delay(500)) != pending)
                        continue;
                    uint n;
                    try { n = await pending; }
                    catch (Exception ex) { _detail = "read failed: " + ex.Message.Split('\n')[0]; break; }
                    if (n == 0) { _detail = $"peer closed after {System.Threading.Interlocked.Read(ref _rawBytes)}B"; break; }

                    var chunk = new byte[n];
                    reader.ReadBytes(chunk);
                    System.Threading.Interlocked.Add(ref _rawBytes, chunk.Length);
                    buffer.AddRange(chunk);

                    while (MdrFrame.TryExtract(buffer, out byte type, out byte seq, out byte[] payload))
                    {
                        System.Threading.Interlocked.Increment(ref _frames);
                        if (TryDecodePose(type, payload, out var q))
                            PoseReceived?.Invoke(q, _clock.Elapsed.TotalSeconds);
                        else
                            _logger.Write(type, seq, payload);
                    }
                    pending = reader.LoadAsync(2048).AsTask();
                }
            }
            catch (Exception ex) { _detail = "error: " + ex.Message.Split('\n')[0]; }
            finally { try { _socket?.Dispose(); } catch { } }
        }

        private static async System.Threading.Tasks.Task<uint> ChannelOfAsync(RfcommDeviceService svc)
        {
            try
            {
                var attrs = await svc.GetSdpRawAttributesAsync(BluetoothCacheMode.Uncached);
                if (attrs.TryGetValue(0x0004, out var buf))
                {
                    var bytes = new byte[buf.Length];
                    DataReader.FromBuffer(buf).ReadBytes(bytes);
                    for (int i = 0; i < bytes.Length - 1; i++)
                        if (bytes[i] == 0x08) return bytes[i + 1];
                }
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// TODO(research): decode head orientation from a Sony vendor message.
        /// Candidate layouts to test against a real capture, in order of likelihood:
        ///   a) 4 x int16 (Q14/Q15 fixed point, XYZW or WXYZ)
        ///   b) 4 x float32 (little endian)
        ///   c) 3 x int16 Euler in 0.01 deg units
        /// Identification hint: a pose stream updates at a steady 10-100 Hz and changes
        /// monotonically while the head turns around a single axis.
        /// </summary>
        private static bool TryDecodePose(byte dataType, byte[] payload, out Quat q)
        {
            q = Quat.Identity;
            return false;
        }

        private async System.Threading.Tasks.Task<BluetoothDevice> ResolveDeviceAsync()
        {
            var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            var infos = await DeviceInformation.FindAllAsync(selector);
            foreach (var info in infos)
            {
                BluetoothDevice d = null;
                try { d = await BluetoothDevice.FromIdAsync(info.Id); } catch { }
                if (d?.Name != null && d.Name.Contains(_nameHint, StringComparison.OrdinalIgnoreCase)) return d;
            }
            return null;
        }

        public void Stop() => _run = false;

        public void Dispose()
        {
            Stop();
            try { _socket?.Dispose(); } catch { }
            _logger.Dispose();
        }
    }
}



