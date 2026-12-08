using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using WFMotion.Output;
using WFMotion.Sources;

namespace WFMotion
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            var opt = Options.Parse(args);
            if (opt.ShowHelp) { Options.PrintHelp(); return 0; }

            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("WFMotion 0.1.0 — head tracking for Windows (PodMotion-compatible telemetry)\n");

            var cfg = new PipelineConfig();
            var pipeline = new PosePipeline(cfg);

            IPoseSource source = opt.Source switch
            {
                "synthetic" => new SyntheticSource(opt.Hz),
                "udp" => new UdpJsonSource(opt.UdpPort),
                "sony" => new SonyRfcommSource(opt.DeviceHint, opt.FrameLog, opt.RfcommChannel),
                _ => throw new ArgumentException("unknown --source")
            };

            using var output = new OpenTrackUdp(opt.BinPort, opt.JsonPort, opt.EnableBin, opt.EnableJson);
            using var sourceDisposable = source;
            using var hotkey = new GlobalHotkey();

            long seq = 0;
            double rate = 0;
            var lastPoseT = 0.0;
            var rateWindow = new Stopwatch();
            int windowFrames = 0;

            hotkey.Pressed += () =>
            {
                pipeline.Recenter();
                Console.WriteLine("[recenter] reference pose updated");
            };

            source.PoseReceived += (raw, t) =>
            {
                if (!pipeline.TryProcess(raw, t, out var euler, out var rel)) return;

                if (rateWindow.IsRunning)
                {
                    windowFrames++;
                    if (rateWindow.ElapsedMilliseconds >= 500)
                    {
                        rate = windowFrames / rateWindow.Elapsed.TotalSeconds;
                        rateWindow.Restart();
                        windowFrames = 0;
                    }
                }
                else rateWindow.Start();

                Interlocked.Increment(ref seq);
                output.Send(euler, rel, raw, (t - lastPoseT) * 1000.0 + seq * 20.0, seq, source.Name, rate);
            };

            Console.WriteLine($"source      : {source.Name} ({source.Detail})");
            Console.WriteLine($"openTrack   : binary udp://127.0.0.1:{output.BinPort}={(opt.EnableBin ? "on" : "off")}  json udp://127.0.0.1:{output.JsonPort}={(opt.EnableJson ? "on" : "off")}");
            Console.WriteLine($"recenter    : {hotkey.Description}  (or Ctrl+C to quit)");
            Console.WriteLine("");

            source.Start();
            hotkey.Start();

            var clock = Stopwatch.StartNew();
            var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; stop.Set(); };

            while (!stop.Wait(1000))
            {
                var detail = source.Detail;
                Console.WriteLine($"[{clock.Elapsed.TotalSeconds,6:F0}s] {source.Name,-9} {detail,-42} " +
                                  $"frames={Interlocked.Read(ref seq),6} rate={(rate > 0 ? rate.ToString("F1") + " Hz" : "  -  ")} " +
                                  $"acc={pipeline.Accepted,6} rej={pipeline.Rejected,4} " +
                                  $"last={pipeline.LastRelative}");

                if (opt.Seconds > 0 && clock.Elapsed.TotalSeconds >= opt.Seconds)
                {
                    Console.WriteLine($"\n--seconds {opt.Seconds} reached, stopping.");
                    break;
                }
            }

            source.Stop();
            hotkey.Stop();
            return 0;
        }

        private sealed class Options
        {
            public string Source = "synthetic";
            public double Hz = 50.0;
            public int UdpPort = 4244;
            public int BinPort = 4242;
            public int JsonPort = 4243;
            public bool EnableBin = true;
            public bool EnableJson = true;
            public int Seconds = 0;
            public string DeviceHint = "WF-1000";
            public string FrameLog = null;
            public int RfcommChannel = 30;
            public bool ShowHelp;

            public static Options Parse(string[] args)
            {
                var o = new Options();
                for (int i = 0; i < args.Length; i++)
                {
                    string Next() => i + 1 < args.Length ? args[++i] : "";
                    switch (args[i])
                    {
                        case "-h": case "--help": o.ShowHelp = true; break;
                        case "--source": o.Source = Next(); break;
                        case "--hz": double.TryParse(Next(), out o.Hz); break;
                        case "--udp-port": int.TryParse(Next(), out o.UdpPort); break;
                        case "--bin-port": int.TryParse(Next(), out o.BinPort); break;
                        case "--json-port": int.TryParse(Next(), out o.JsonPort); break;
                        case "--no-bin": o.EnableBin = false; break;
                        case "--no-json": o.EnableJson = false; break;
                        case "--seconds": int.TryParse(Next(), out o.Seconds); break;
                        case "--device": o.DeviceHint = Next(); break;
                        case "--frame-log": o.FrameLog = Next(); break;
                        case "--rfcomm-channel": int.TryParse(Next(), out o.RfcommChannel); break;
                        default:
                            Console.Error.WriteLine($"unknown option: {args[i]}");
                            o.ShowHelp = true;
                            break;
                    }
                }
                return o;
            }

            public static void PrintHelp()
            {
                Console.WriteLine("""
WFMotion — 3-DOF head tracking for Windows, PodMotion-compatible UDP telemetry.

Usage: wfmotion [options]

  --source <synthetic|udp|sony>  sensor source (default: synthetic)
  --hz <n>                       synthetic source rate (default: 50)
  --udp-port <n>                 UDP JSON listen port for --source udp (default: 4244)
  --bin-port <n>                 OpenTrack binary output port (default: 4242)
  --json-port <n>                JSON telemetry output port (default: 4243)
  --no-bin / --no-json           disable one of the outputs
  --seconds <n>                  stop automatically after n seconds (0 = run forever)
  --device <substring>           Bluetooth name hint for --source sony (default: WF-1000)
  --rfcomm-channel <n>           Sony private RFCOMM channel to attach (default: 30)
  --frame-log <path>             file for undecoded Sony frames (default: ./sony-frames.log)
  -h, --help                     show this help

Recenter with Ctrl+Shift+F11 at any time.
""");
            }
        }
    }
}
