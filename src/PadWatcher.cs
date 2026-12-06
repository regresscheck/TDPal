using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace TDPal
{
    // Opens the panel from a controller other than the built-in one (an Xbox controller, or the virtual one of
    // DS4Windows or Steam Input), which has no Predator button: a button combination held for 0.7 s. Also keeps the
    // list of connected XInput slots, so the panel reads every controller without trying empty slots.
    //
    // Cost, measured on the Atlas 8: a read of an empty XInput slot takes ~3 M CPU cycles (~1 ms), a read of a
    // connected controller after a pause ~0.2 M, a thread waking up ~0.1 M; the same poll from a window timer cost
    // ~0.8 M, most of it WinForms handling the message. So:
    // - slots are looked up only at start, when a device is added or removed (WM_DEVICECHANGE, broadcast to every
    //   top-level window), when the screen comes on and when the panel opens; the built-in controller is told apart
    //   by its vendor and product ID;
    // - only connected other controllers are read, 5 times a second, by a thread of its own that sleeps in between,
    //   and only while the screen is on and the combination is not Off. With no other controller nothing is read
    //   and the thread is not even started.
    internal sealed class PadWatcher : NativeWindow, IDisposable
    {
        public const int ComboViewMenu = 0, ComboSticks = 1, ComboOff = 2; // order of the System tab's choice
        const ushort BACK = 0x0020, START = 0x0010, LEFT_THUMB = 0x0040, RIGHT_THUMB = 0x0080;
        const int Empty = 0, Builtin = 1, Other = 2;
        const int PollMs = 200, HoldMs = 700;
        const uint TimerScanSoon = 1, TimerScanLate = 2;
        const int WM_TIMER = 0x0113, WM_DEVICECHANGE = 0x0219, DBT_DEVNODES_CHANGED = 0x0007;
        const int WM_COMBO = 0x8000 + 1, WM_LOST = 0x8000 + 2; // WM_APP + n, posted by the polling thread

        // UI thread: writes these; the polling thread only reads them
        readonly int[] kind = new int[4];
        volatile ushort mask;          // buttons of the combination, 0 when Off
        volatile bool polling, disposed;
        int combo = ComboOff;
        bool screenOff;
        readonly IntPtr hwnd;
        Thread thread;
        readonly AutoResetEvent wake = new AutoResetEvent(false);

        // the polling thread's own
        readonly int[] seenKind = new int[4], since = new int[4];
        readonly bool[] armed = new bool[4], holding = new bool[4];
        ushort seenMask;

        internal static bool BuiltinCounts = false; // test harness only: the built-in controller counts as another one
        internal int Polls; internal long PollTicks; // test harness only: polls made and Stopwatch ticks spent in them

        // Raised on the UI thread with the slot whose combination was held.
        public event Action<int> ComboHeld;

        public PadWatcher()
        {
            CreateHandle(new CreateParams()); // a hidden top-level window: device changes are broadcast only to those
            hwnd = Handle;
            Rescan();
        }

        public int Combo
        {
            get { return combo; }
            set
            {
                if (value == combo) return;
                combo = value;
                mask = combo == ComboViewMenu ? (ushort)(BACK | START) : combo == ComboSticks ? (ushort)(LEFT_THUMB | RIGHT_THUMB) : (ushort)0;
                Update();
            }
        }

        public bool ScreenOff
        {
            set
            {
                if (value == screenOff) return;
                screenOff = value;
                if (!screenOff) Rescan(); else Update();
            }
        }

        public bool IsConnected(int user) { return kind[user] != Empty; }
        public bool IsBuiltin(int user) { return kind[user] == Builtin; }
        public bool AnyOther { get { for (int u = 0; u < 4; u++) if (kind[u] == Other) return true; return false; } }

        // A read of this slot failed: look again shortly (UI thread).
        public void Lost(int user)
        {
            if (kind[user] == Empty) return;
            kind[user] = Empty;
            AppLog.Write("XInput slot " + user + ": controller gone");
            Update();
            SetTimer(TimerScanSoon, 1500);
        }

        // Which slots are in use, and by which controller (UI thread). ~1 ms for each empty slot.
        public void Rescan()
        {
            if (disposed) return;
            for (int u = 0; u < 4; u++)
            {
                Native.XINPUT_STATE st;
                int k = Empty;
                string id = null;
                if (Native.XInputGetState(u, out st) == 0)
                {
                    k = Other;
                    Native.XINPUT_CAPABILITIES_EX caps;
                    try
                    {
                        if (Native.XInputGetCapabilitiesEx(1, u, 0, out caps) == 0)
                        {
                            id = caps.VendorId.ToString("X4") + ":" + caps.ProductId.ToString("X4");
                            if (caps.VendorId == 0x0502 && caps.ProductId == 0xF901 && !BuiltinCounts) k = Builtin;
                        }
                    }
                    catch (EntryPointNotFoundException) { } // older XInput: every controller counts as another one
                }
                if (k != kind[u])
                {
                    AppLog.Write("XInput slot " + u + ": " + (k == Empty ? "controller gone" : (k == Builtin ? "built-in controller" : "other controller") + (id != null ? " " + id : "")));
                    kind[u] = k;
                }
            }
            Update();
        }

        // Polls only while there is something to watch (UI thread).
        void Update()
        {
            if (disposed) return;
            bool any = false;
            for (int u = 0; u < 4; u++) if (kind[u] == Other) any = true;
            bool want = mask != 0 && !screenOff && any;
            if (want == polling) return;
            polling = want;
            if (want && thread == null)
            {
                thread = new Thread(PollLoop) { IsBackground = true, Name = "TDPal controller combination" };
                thread.Start();
            }
            wake.Set();
        }

        void PollLoop()
        {
            while (!disposed)
            {
                if (!polling) { wake.WaitOne(); continue; }
                if (wake.WaitOne(PollMs)) continue; // something changed: look at the flags again
                Poll();
            }
        }

        // Polling thread. The combination counts once per hold, and only after its buttons were all up: one held
        // when the controller turns up or the choice changes does not count.
        void Poll()
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); Polls++;
            ushort m = mask;
            bool reset = m != seenMask;
            seenMask = m;
            int now = Environment.TickCount;
            for (int u = 0; u < 4; u++)
            {
                int k = kind[u];
                if (reset || k != seenKind[u]) { seenKind[u] = k; armed[u] = false; holding[u] = false; }
                if (k != Other || m == 0) continue;
                Native.XINPUT_STATE st;
                if (Native.XInputGetState(u, out st) != 0) { PostMessage(hwnd, WM_LOST, (IntPtr)u, IntPtr.Zero); continue; }
                ushort b = st.Gamepad.wButtons;
                if ((b & m) != m) { holding[u] = false; if ((b & m) == 0) armed[u] = true; continue; }
                if (!armed[u]) continue;
                if (!holding[u]) { holding[u] = true; since[u] = now; }
                else if (now - since[u] >= HoldMs)
                {
                    holding[u] = false; armed[u] = false;
                    PostMessage(hwnd, WM_COMBO, (IntPtr)u, IntPtr.Zero);
                }
            }
            PollTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_COMBO) { if (!disposed && ComboHeld != null) ComboHeld((int)m.WParam); return; }
            if (m.Msg == WM_LOST) { Lost((int)m.WParam); return; }
            if (m.Msg == WM_TIMER)
            {
                uint id = (uint)(long)m.WParam;
                KillTimer(hwnd, (IntPtr)id);
                Rescan();
                return;
            }
            // A controller connected or removed. It can take a few seconds to appear in XInput (Bluetooth), so look
            // twice; a burst of these messages only moves the two lookups later.
            if (m.Msg == WM_DEVICECHANGE && (long)m.WParam == DBT_DEVNODES_CHANGED)
            {
                SetTimer(TimerScanSoon, 1500);
                SetTimer(TimerScanLate, 5000);
            }
            base.WndProc(ref m);
        }

        // Windows may run it up to 50 ms late, so the wake-up can share that of another timer.
        void SetTimer(uint id, int ms) { SetCoalescableTimer(hwnd, (IntPtr)id, (uint)ms, IntPtr.Zero, 50); }

        [DllImport("user32.dll")] static extern IntPtr SetCoalescableTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc, uint uToleranceDelay);
        [DllImport("user32.dll")] static extern bool KillTimer(IntPtr hWnd, IntPtr uIDEvent);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            polling = false;
            wake.Set(); // the thread ends
            DestroyHandle(); // its timers go with the window
        }
    }
}
