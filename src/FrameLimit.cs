using System;
using System.Management;
using System.Runtime.InteropServices;

namespace TDPal
{
    // The Intel graphics driver's own frame limiter (Intel Graphics Control Library, ControlLib.dll, installed
    // with the driver). Feature CTL_3D_FEATURE_FRAME_LIMIT = 2, int32 FPS, 30–300. This app sets the global value
    // (empty application name). The driver reports it for DX9/DX11 games, with live change (misc flags 0x13).
    // Layouts are for x64, from igcl_api.h v1-r1.
    internal sealed class FrameLimit : IDisposable
    {
        const int FeatureFrameLimit = 2;
        const int GetSetSize = 56;

        [StructLayout(LayoutKind.Sequential)]
        struct InitArgs
        {
            public uint Size;
            public byte Version;
            public uint AppVersion;
            public uint Flags;
            public uint SupportedVersion;
            public Guid ApplicationUID;
        }

        [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)] static extern uint ctlInit(ref InitArgs args, out IntPtr api);
        [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)] static extern uint ctlClose(IntPtr api);
        [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)] static extern uint ctlEnumerateDevices(IntPtr api, ref uint count, IntPtr devices);
        [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)] static extern uint ctlEnumerateDevices(IntPtr api, ref uint count, [Out] IntPtr[] devices);
        [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)] static extern uint ctlGetSet3DFeature(IntPtr device, IntPtr feature);

        readonly object gate = new object();
        IntPtr api = IntPtr.Zero, device = IntPtr.Zero;

        public bool Available { get { return device != IntPtr.Zero; } }

        public FrameLimit()
        {
            try
            {
                var args = new InitArgs();
                args.Size = (uint)Marshal.SizeOf(typeof(InitArgs));
                args.AppVersion = (1u << 16) | 1u;
                args.Flags = 1;
                args.ApplicationUID = Guid.Empty; // a made-up ID is rejected (0x40000021)
                if (ctlInit(ref args, out api) != 0) { api = IntPtr.Zero; return; }
                uint count = 0;
                if (ctlEnumerateDevices(api, ref count, IntPtr.Zero) != 0 || count == 0) return;
                var devices = new IntPtr[count];
                if (ctlEnumerateDevices(api, ref count, devices) != 0) return;
                bool on; int v;
                if (GetSet(devices[0], false, false, 0, out on, out v)) device = devices[0];
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        bool GetSet(IntPtr dev, bool set, bool enable, int fps, out bool enabled, out int value)
        {
            enabled = false; value = 0;
            IntPtr f = Marshal.AllocHGlobal(GetSetSize);
            IntPtr name = Marshal.AllocHGlobal(1); // empty application name = global setting
            try
            {
                for (int i = 0; i < GetSetSize; i++) Marshal.WriteByte(f, i, 0);
                Marshal.WriteByte(name, 0, 0);
                Marshal.WriteInt32(f, 0, GetSetSize);    // Size
                Marshal.WriteInt32(f, 8, FeatureFrameLimit); // FeatureType
                Marshal.WriteIntPtr(f, 16, name);        // ApplicationName
                Marshal.WriteByte(f, 24, 0);             // ApplicationNameLength
                Marshal.WriteByte(f, 25, (byte)(set ? 1 : 0)); // bSet
                Marshal.WriteInt32(f, 28, 2);            // ValueType = INT32
                Marshal.WriteByte(f, 32, (byte)(enable ? 1 : 0)); // Value.IntType.Enable
                Marshal.WriteInt32(f, 36, fps);          // Value.IntType.Value
                if (ctlGetSet3DFeature(dev, f) != 0) return false;
                enabled = Marshal.ReadByte(f, 32) != 0;
                value = Marshal.ReadInt32(f, 36);
                return true;
            }
            finally { Marshal.FreeHGlobal(f); Marshal.FreeHGlobal(name); }
        }

        public bool Get(out bool enabled, out int fps)
        {
            enabled = false; fps = 0;
            lock (gate) return Available && GetSet(device, false, false, 0, out enabled, out fps);
        }

        // fps = 0 turns the cap off. Writes only when the driver's value differs.
        public bool Set(int fps)
        {
            lock (gate)
            {
                if (!Available) return false;
                bool on; int v;
                bool want = fps > 0;
                if (GetSet(device, false, false, 0, out on, out v) && on == want && (!want || v == fps)) return true;
                return GetSet(device, true, want, want ? fps : (v >= 30 ? v : 60), out on, out v);
            }
        }

        // The driver keeps this setting after the app exits, so the value found on first run is recorded once
        // and written back on exit.
        public void RecordOriginal()
        {
            if (Settings.ReadInt("fps_orig_on", -1) >= 0) return;
            bool on; int v;
            if (!Get(out on, out v)) return;
            Settings.WriteInt("fps_orig_on", on ? 1 : 0);
            Settings.WriteInt("fps_orig_value", v);
        }

        public void RestoreOriginal()
        {
            int on = Settings.ReadInt("fps_orig_on", -1);
            if (on < 0) return;
            int v = Settings.ReadInt("fps_orig_value", 0);
            Set(on == 1 && v >= 30 ? v : 0);
        }

        public static int RefreshRateHz()
        {
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT CurrentRefreshRate FROM Win32_VideoController"))
                    foreach (ManagementObject o in s.Get())
                        using (o)
                        {
                            object r = o["CurrentRefreshRate"];
                            if (r != null) { int hz = Convert.ToInt32(r); if (hz > 0) return hz; }
                        }
            }
            catch { }
            return 0;
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (api != IntPtr.Zero) { try { ctlClose(api); } catch { } }
                api = IntPtr.Zero; device = IntPtr.Zero;
            }
        }
    }
}
