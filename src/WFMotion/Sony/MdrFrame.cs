using System;
using System.Collections.Generic;
using System.IO;

namespace WFMotion.Sony
{
    /// <summary>
    /// Minimal implementation of the Sony "MDR" style framing that the official
    /// Sound Connect app uses on RFCOMM:
    ///
    ///   &lt;0x3E&gt;  escape( &lt;dataType&gt;&lt;seq&gt;&lt;BE32 payloadLen&gt;&lt;payload&gt;&lt;sum8&gt; )  &lt;0x3C&gt;
    ///
    /// Bytes 0x3C/0x3D/0x3E inside the body are escaped as 0x3D followed by (byte-0x10).
    /// The checksum is the 8-bit sum of the unescaped body.
    ///
    /// NOTE: this only covers transport framing, which is stable across the Sony
    /// headphone family. The *semantics* of each dataType / command byte are NOT
    /// public - decoding pose data is the open problem described in docs/FEASIBILITY.md.
    /// </summary>
    public static class MdrFrame
    {
        public const byte StartMarker = 0x3E;
        public const byte EndMarker = 0x3C;
        private const byte Escape = 0x3D;

        public static byte[] Build(byte dataType, byte seq, byte[] payload)
        {
            payload ??= Array.Empty<byte>();
            var body = new List<byte>(payload.Length + 7) { dataType, seq };
            body.Add((byte)(payload.Length >> 24));
            body.Add((byte)(payload.Length >> 16));
            body.Add((byte)(payload.Length >> 8));
            body.Add((byte)payload.Length);
            body.AddRange(payload);

            byte sum = 0;
            foreach (var b in body) sum += b;
            body.Add(sum);

            var framed = new List<byte>(body.Count + 2) { StartMarker };
            foreach (var b in body)
            {
                if (b == StartMarker || b == EndMarker || b == Escape)
                {
                    framed.Add(Escape);
                    framed.Add((byte)(b - 0x10));
                }
                else framed.Add(b);
            }
            framed.Add(EndMarker);
            return framed.ToArray();
        }

        /// <summary>
        /// Pulls one complete message out of <paramref name="buffer"/>.
        /// Returns false when more bytes are needed (the caller keeps buffering).
        /// </summary>
        public static bool TryExtract(List<byte> buffer, out byte dataType, out byte seq, out byte[] payload)
        {
            dataType = 0; seq = 0; payload = null;

            int start = buffer.IndexOf(StartMarker);
            if (start < 0) { buffer.Clear(); return false; }
            if (start > 0) buffer.RemoveRange(0, start);

            int end = buffer.IndexOf(EndMarker, 1);
            if (end < 0)
            {
                if (buffer.Count > 8192) buffer.Clear();
                return false;
            }

            var raw = buffer.GetRange(1, end - 1).ToArray();
            buffer.RemoveRange(0, end + 1);

            var body = new List<byte>(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] == Escape)
                {
                    if (i + 1 >= raw.Length) return false;
                    body.Add((byte)(raw[i + 1] + 0x10));
                    i++;
                }
                else body.Add(raw[i]);
            }

            if (body.Count < 7) return false;

            byte sum = 0;
            for (int i = 0; i < body.Count - 1; i++) sum += body[i];
            if (sum != body[body.Count - 1]) return false;

            dataType = body[0];
            seq = body[1];
            int len = (body[2] << 24) | (body[3] << 16) | (body[4] << 8) | body[5];
            if (len < 0 || len > body.Count - 7) return false;
            payload = body.GetRange(6, len).ToArray();
            return true;
        }

        public static string Hex(byte[] data, int max = 128)
        {
            if (data == null) return "";
            int n = Math.Min(data.Length, max);
            var s = BitConverter.ToString(data, 0, n).Replace("-", " ");
            return data.Length > max ? s + " …" : s;
        }
    }

    /// <summary>Appends every undecoded Sony frame to a log file so captures can be mined offline.</summary>
    public sealed class FrameLogger : IDisposable
    {
        private readonly StreamWriter _w;
        private readonly object _lock = new object();
        private long _written;

        public FrameLogger(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
                _w = new StreamWriter(path, append: true) { AutoFlush = true };
                _w.WriteLine($"# WFMotion sony frame log, {DateTime.Now:u}");
            }
            catch { _w = null; }
        }

        public long Count => System.Threading.Interlocked.Read(ref _written);

        public void Write(byte dataType, byte seq, byte[] payload)
        {
            if (_w == null) return;
            lock (_lock)
            {
                if (_written > 200000) return;
                _w.WriteLine($"{DateTime.Now:HH:mm:ss.fff} type={dataType,3} seq={seq,3} len={payload.Length,4} | {MdrFrame.Hex(payload)}");
                System.Threading.Interlocked.Increment(ref _written);
            }
        }

        public void Dispose() { try { _w?.Flush(); _w?.Dispose(); } catch { } }
    }
}

