using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace WFMotion
{
    /// <summary>System-wide recenter hotkey (default Ctrl+Shift+F11), no window required.</summary>
    public sealed class GlobalHotkey : IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_WIN = 0x0008;
        private const int HOTKEY_ID = 0xB10;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);
        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);
        [DllImport("user32.dll")]
        private static extern void PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x, y; }

        private readonly uint _mods, _vk;
        private Thread _thread;
        private uint _threadId;
        private volatile bool _run;

        public event Action Pressed;
        public bool Registered { get; private set; }
        public string Description { get; }

        public GlobalHotkey(uint mods = MOD_CONTROL | MOD_SHIFT, uint vk = 0x7A /* F11 */)
        {
            _mods = mods;
            _vk = vk;
            Description = Describe(mods, vk);
        }

        private static string Describe(uint mods, uint vk)
        {
            var parts = new System.Collections.Generic.List<string>();
            if ((mods & MOD_CONTROL) != 0) parts.Add("Ctrl");
            if ((mods & MOD_SHIFT) != 0) parts.Add("Shift");
            if ((mods & MOD_ALT) != 0) parts.Add("Alt");
            if ((mods & MOD_WIN) != 0) parts.Add("Win");
            string key = vk switch
            {
                0x7A => "F11",
                0x70 => "F1",
                0x71 => "F2",
                0x72 => "F3",
                0x73 => "F4",
                _ => "0x" + vk.ToString("X2")
            };
            return string.Join("+", parts) + "+" + key;
        }

        public void Start()
        {
            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "hotkey" };
            _thread.Start();
            Thread.Sleep(50);
        }

        private void Loop()
        {
            _threadId = GetCurrentThreadId();
            Registered = RegisterHotKey(IntPtr.Zero, HOTKEY_ID, _mods, _vk);
            while (_run && GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_HOTKEY && msg.wParam.ToInt32() == HOTKEY_ID) Pressed?.Invoke();
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            if (Registered) UnregisterHotKey(IntPtr.Zero, HOTKEY_ID);
        }

        public void Stop()
        {
            if (!_run) return;
            _run = false;
            try { PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero); } catch { }
        }

        public void Dispose() => Stop();
    }
}
