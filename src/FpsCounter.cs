using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace TDPal
{
    // Counts frames per process from ETW, the way PresentMon does: every DXGI Present (DX10/11/12) and
    // D3D9 Present raises a Present_Start event that carries the calling process ID. Needs administrator
    // rights (the app already runs elevated). Vulkan/OpenGL games are not counted.
    // Struct offsets are for x64 (evntrace.h / evntcons.h).
    internal sealed class FpsCounter : IDisposable
    {
        const string SessionName = "TDPalFps";
        static readonly Guid DxgiProvider = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9"); // Microsoft-Windows-DXGI
        static readonly Guid D3D9Provider = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9"); // Microsoft-Windows-D3D9
        const ushort DxgiPresentStart = 42, DxgiPresentMpoStart = 55, D3D9PresentStart = 1;

        const int PropsSize = 120, NameBytes = 1024;
        const uint WNODE_FLAG_TRACED_GUID = 0x00020000, EVENT_TRACE_REAL_TIME_MODE = 0x100;
        const uint EVENT_TRACE_CONTROL_STOP = 1, ERROR_ALREADY_EXISTS = 183;
        const uint PROCESS_TRACE_MODE_REAL_TIME = 0x100, PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
        const int LogfileSize = 448;
        static readonly ulong InvalidHandle = ulong.MaxValue;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate void EventRecordCallback(IntPtr record);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint StartTraceW(out ulong handle, string name, IntPtr props);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint ControlTraceW(ulong handle, string name, IntPtr props, uint code);
        [DllImport("advapi32.dll")] static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint control, byte level, ulong matchAny, ulong matchAll, uint timeout, IntPtr parameters);
        [DllImport("advapi32.dll", SetLastError = true)] static extern ulong OpenTraceW(IntPtr logfile);
        [DllImport("advapi32.dll")] static extern uint ProcessTrace([In] ulong[] handles, uint count, IntPtr start, IntPtr end);
        [DllImport("advapi32.dll")] static extern uint CloseTrace(ulong handle);

        readonly object gate = new object();
        readonly Dictionary<int, Queue<long>> presents = new Dictionary<int, Queue<long>>(); // pid -> recent QPC timestamps
        readonly EventRecordCallback callback;
        ulong session, trace = InvalidHandle;
        IntPtr logfile = IntPtr.Zero, loggerName = IntPtr.Zero;
        Thread thread;

        public bool Running { get; private set; }
        public string Error { get; private set; }

        public FpsCounter() { callback = OnEvent; }

        public void Start()
        {
            if (Running) return;
            Error = null;
            try
            {
                StopSession(); // a session left over from a crashed run
                IntPtr props = NewProps();
                try
                {
                    uint r = StartTraceW(out session, SessionName, props);
                    if (r != 0) { Error = "StartTrace " + r; return; }
                }
                finally { Marshal.FreeHGlobal(props); }

                Guid g = DxgiProvider;
                uint e1 = EnableTraceEx2(session, ref g, 1, 4, ulong.MaxValue, 0, 0, IntPtr.Zero);
                g = D3D9Provider;
                EnableTraceEx2(session, ref g, 1, 4, ulong.MaxValue, 0, 0, IntPtr.Zero);
                if (e1 != 0) { Error = "EnableTrace " + e1; StopSession(); return; }

                logfile = Marshal.AllocHGlobal(LogfileSize);
                for (int i = 0; i < LogfileSize; i++) Marshal.WriteByte(logfile, i, 0);
                loggerName = Marshal.StringToHGlobalUni(SessionName);
                Marshal.WriteIntPtr(logfile, 8, loggerName);                                              // LoggerName
                Marshal.WriteInt32(logfile, 28, unchecked((int)(PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD))); // ProcessTraceMode
                Marshal.WriteIntPtr(logfile, 424, Marshal.GetFunctionPointerForDelegate(callback));     // EventRecordCallback
                trace = OpenTraceW(logfile);
                if (trace == InvalidHandle) { Error = "OpenTrace " + Marshal.GetLastWin32Error(); StopSession(); FreeLogfile(); return; }

                Running = true;
                ulong h = trace;
                thread = new Thread(delegate() { try { ProcessTrace(new[] { h }, 1, IntPtr.Zero, IntPtr.Zero); } catch { } });
                thread.IsBackground = true;
                thread.Name = "FPS ETW";
                thread.Start();
            }
            catch (Exception ex) { Error = ex.Message; Stop(); }
        }

        public void Stop()
        {
            Running = false;
            StopSession(); // ends ProcessTrace
            if (trace != InvalidHandle) { CloseTrace(trace); trace = InvalidHandle; }
            if (thread != null) { thread.Join(2000); thread = null; }
            FreeLogfile();
            lock (gate) presents.Clear();
        }

        void FreeLogfile()
        {
            if (logfile != IntPtr.Zero) { Marshal.FreeHGlobal(logfile); logfile = IntPtr.Zero; }
            if (loggerName != IntPtr.Zero) { Marshal.FreeHGlobal(loggerName); loggerName = IntPtr.Zero; }
        }

        static IntPtr NewProps()
        {
            int size = PropsSize + NameBytes;
            IntPtr p = Marshal.AllocHGlobal(size);
            for (int i = 0; i < size; i++) Marshal.WriteByte(p, i, 0);
            Marshal.WriteInt32(p, 0, size);                                  // Wnode.BufferSize
            Marshal.WriteInt32(p, 40, 1);                                    // Wnode.ClientContext = QPC timestamps
            Marshal.WriteInt32(p, 44, unchecked((int)WNODE_FLAG_TRACED_GUID)); // Wnode.Flags
            Marshal.WriteInt32(p, 64, (int)EVENT_TRACE_REAL_TIME_MODE);      // LogFileMode
            Marshal.WriteInt32(p, 68, 1);                                    // FlushTimer, seconds
            Marshal.WriteInt32(p, 116, PropsSize);                           // LoggerNameOffset
            return p;
        }

        static void StopSession()
        {
            IntPtr props = NewProps();
            try { ControlTraceW(0, SessionName, props, EVENT_TRACE_CONTROL_STOP); }
            finally { Marshal.FreeHGlobal(props); }
        }

        // EVENT_RECORD: EventHeader.ProcessId @12, TimeStamp @16, ProviderId @24, EventDescriptor.Id @40.
        void OnEvent(IntPtr rec)
        {
            try
            {
                ushort id = (ushort)Marshal.ReadInt16(rec, 40);
                if (id != DxgiPresentStart && id != DxgiPresentMpoStart && id != D3D9PresentStart) return;
                byte[] gb = new byte[16];
                Marshal.Copy(rec + 24, gb, 0, 16);
                var provider = new Guid(gb);
                bool match = provider == DxgiProvider ? (id == DxgiPresentStart || id == DxgiPresentMpoStart)
                           : provider == D3D9Provider && id == D3D9PresentStart;
                if (!match) return;
                int pid = Marshal.ReadInt32(rec, 12);
                long ts = Marshal.ReadInt64(rec, 16);
                lock (gate)
                {
                    Queue<long> q;
                    if (!presents.TryGetValue(pid, out q)) { q = new Queue<long>(); presents[pid] = q; }
                    q.Enqueue(ts);
                    long cutoff = ts - 2 * Stopwatch.Frequency;
                    while (q.Count > 0 && q.Peek() < cutoff) q.Dequeue();
                }
            }
            catch { }
        }

        // Frames per second of one process over its last ~1 s of presents; -1 if it has not presented recently.
        public double Fps(int pid)
        {
            long now = Stopwatch.GetTimestamp();
            lock (gate)
            {
                Queue<long> q;
                if (!presents.TryGetValue(pid, out q) || q.Count < 2) return -1;
                long[] t = q.ToArray();
                long last = t[t.Length - 1];
                if (now - last > 2 * Stopwatch.Frequency) return -1; // stale (events arrive up to ~1 s late)
                long from = last - Stopwatch.Frequency;
                int first = 0;
                while (first < t.Length - 1 && t[first] < from) first++;
                int frames = t.Length - 1 - first;
                if (frames < 1) return -1;
                return frames * (double)Stopwatch.Frequency / (last - t[first]);
            }
        }

        public void Dispose() { Stop(); }
    }
}
