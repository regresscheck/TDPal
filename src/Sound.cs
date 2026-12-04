using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TDPal
{
    // Volume, mute, microphone mute and the sound output, through Windows' Core Audio API: the same settings as the
    // volume keys and Settings > Sound, so Windows keeps them and they are the same for every game. Created and used
    // on the UI thread only. Windows reports changes made elsewhere (volume keys, other apps, a headset plugged in)
    // on its own threads; those only update the cached values and raise Changed, and a device change is picked up
    // on the UI thread by the next RefreshIfDirty. Changes made here carry their own event context, so they do not
    // come back as Changed. Switching the output uses IPolicyConfig: not documented, but what Windows' own sound
    // settings and every output switcher use.
    internal sealed class Sound : IDisposable
    {
        public sealed class Output { public string Id, Name; public bool Headphones; }

        public event EventHandler Changed;

        static Guid ownContext = new Guid("6f0c1a3e-2b7d-4d61-9a55-3f1e0d7b8c21");
        const int eRender = 0, eCapture = 1, eConsole = 0, DEVICE_STATE_ACTIVE = 1, CLSCTX_ALL = 23;

        IMMDeviceEnumerator enumerator;
        NotificationClient notify;
        IAudioEndpointVolume outVol, micVol;
        VolumeCallback outCb, micCb;
        volatile bool dirty = true;

        public bool OutputOk { get { return outVol != null; } }
        public bool MicOk { get { return micVol != null; } }
        public int Volume { get; private set; }        // 0-100
        public bool Muted { get; private set; }
        public bool MicMuted { get; private set; }
        public List<Output> Outputs { get; private set; }
        public string OutputId { get; private set; }   // the default output, null if none

        public Sound()
        {
            Outputs = new List<Output>();
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
                notify = new NotificationClient(this);
                enumerator.RegisterEndpointNotificationCallback(notify);
            }
            catch (Exception e) { enumerator = null; AppLog.Write("sound: not available (" + e.Message + ")"); }
            RefreshIfDirty();
        }

        public Output Current
        {
            get { foreach (Output o in Outputs) if (o.Id == OutputId) return o; return null; }
        }

        // Re-reads the devices after Windows reported a change (or the first time).
        public void RefreshIfDirty()
        {
            if (!dirty || enumerator == null) return;
            dirty = false;
            Release(ref outVol, ref outCb);
            Release(ref micVol, ref micCb);
            var list = new List<Output>();
            string defaultId = null;
            try
            {
                IMMDeviceCollection col;
                if (enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out col) == 0)
                {
                    int n; col.GetCount(out n);
                    for (int i = 0; i < n; i++)
                    {
                        IMMDevice d;
                        if (col.Item(i, out d) != 0) continue;
                        string id; d.GetId(out id);
                        string desc = Prop(d, DeviceDesc), iface = Prop(d, InterfaceName);
                        string kind = desc ?? "";
                        list.Add(new Output
                        {
                            Id = id, Name = Clean(desc ?? iface ?? "Output " + (i + 1)),
                            Headphones = kind.IndexOf("head", StringComparison.OrdinalIgnoreCase) >= 0 || kind.IndexOf("ear", StringComparison.OrdinalIgnoreCase) >= 0,
                        });
                        ifaceNames[id] = iface; // the adapter's name, for telling two "Headphones" apart below
                        Marshal.ReleaseComObject(d);
                    }
                    Marshal.ReleaseComObject(col);
                }
                // Two outputs with the same name ("Headphones" twice): show the adapter's name instead.
                foreach (Output o in list)
                    if (list.FindAll(x => x.Name == o.Name).Count > 1)
                    {
                        string alt; ifaceNames.TryGetValue(o.Id, out alt);
                        if (!string.IsNullOrEmpty(alt)) o.Name = Clean(alt);
                    }

                IMMDevice def;
                if (enumerator.GetDefaultAudioEndpoint(eRender, eConsole, out def) == 0)
                {
                    def.GetId(out defaultId);
                    outVol = Activate(def);
                    Marshal.ReleaseComObject(def);
                }
                if (enumerator.GetDefaultAudioEndpoint(eCapture, eConsole, out def) == 0)
                {
                    micVol = Activate(def);
                    Marshal.ReleaseComObject(def);
                }
            }
            catch (Exception e) { AppLog.Write("sound: " + e.Message); }
            Outputs = list;
            OutputId = defaultId;
            if (outVol != null)
            {
                float v; bool m;
                if (outVol.GetMasterVolumeLevelScalar(out v) == 0) Volume = (int)Math.Round(v * 100);
                if (outVol.GetMute(out m) == 0) Muted = m;
                outCb = new VolumeCallback(this, false);
                outVol.RegisterControlChangeNotify(outCb);
            }
            if (micVol != null)
            {
                bool m;
                if (micVol.GetMute(out m) == 0) MicMuted = m;
                micCb = new VolumeCallback(this, true);
                micVol.RegisterControlChangeNotify(micCb);
            }
        }

        readonly Dictionary<string, string> ifaceNames = new Dictionary<string, string>();

        // "Speakers (2- SoundWire Audio)" style names lose the bracket; long names are cut.
        static string Clean(string s)
        {
            int b = s.IndexOf(" (", StringComparison.Ordinal);
            if (b > 0) s = s.Substring(0, b);
            s = s.Trim();
            return s.Length <= 18 ? s : s.Substring(0, 17) + "…";
        }

        public void SetVolume(int pct)
        {
            if (outVol == null) return;
            pct = Math.Max(0, Math.Min(100, pct));
            Volume = pct;
            outVol.SetMasterVolumeLevelScalar(pct / 100f, ref ownContext);
            if (Muted) SetMuted(false); // moving the slider unmutes, as in Windows
        }

        public void SetMuted(bool on)
        {
            if (outVol == null) return;
            Muted = on;
            outVol.SetMute(on, ref ownContext);
        }

        public void SetMicMuted(bool on)
        {
            if (micVol == null) return;
            MicMuted = on;
            micVol.SetMute(on, ref ownContext);
        }

        // Makes the output Windows' default for every role (games, media, calls). False if Windows refused.
        public bool SetOutput(string id)
        {
            if (id == null || id == OutputId) return true;
            try
            {
                var pc = (IPolicyConfig)new PolicyConfigCo();
                int hr = 0;
                for (int role = 0; role < 3; role++) hr |= pc.SetDefaultEndpoint(id, role);
                Marshal.ReleaseComObject(pc);
                if (hr != 0) return false;
                dirty = true;
                RefreshIfDirty(); // pick up the new device's volume at once instead of waiting for the notice
                return OutputId == id;
            }
            catch (Exception e) { AppLog.Write("sound: output switch failed (" + e.Message + ")"); return false; }
        }

        void Notify() { EventHandler h = Changed; if (h != null) h(this, EventArgs.Empty); }

        IAudioEndpointVolume Activate(IMMDevice d)
        {
            Guid iid = typeof(IAudioEndpointVolume).GUID;
            object o;
            return d.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o) == 0 ? (IAudioEndpointVolume)o : null;
        }

        static void Release(ref IAudioEndpointVolume v, ref VolumeCallback cb)
        {
            if (v != null)
            {
                try { if (cb != null) v.UnregisterControlChangeNotify(cb); } catch { }
                try { Marshal.ReleaseComObject(v); } catch { }
            }
            v = null; cb = null;
        }

        public void Dispose()
        {
            Release(ref outVol, ref outCb);
            Release(ref micVol, ref micCb);
            if (enumerator != null)
            {
                try { enumerator.UnregisterEndpointNotificationCallback(notify); } catch { }
                try { Marshal.ReleaseComObject(enumerator); } catch { }
                enumerator = null;
            }
        }

        // ---- properties ----
        static readonly PROPERTYKEY DeviceDesc = new PROPERTYKEY(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);
        static readonly PROPERTYKEY InterfaceName = new PROPERTYKEY(new Guid("026e516e-b814-414b-83cd-856d6fef4822"), 2);

        static string Prop(IMMDevice d, PROPERTYKEY key)
        {
            IPropertyStore ps;
            if (d.OpenPropertyStore(0, out ps) != 0) return null;
            try
            {
                PROPVARIANT v;
                if (ps.GetValue(ref key, out v) != 0) return null;
                string s = v.vt == 31 ? Marshal.PtrToStringUni(v.p) : null; // VT_LPWSTR
                PropVariantClear(ref v);
                return string.IsNullOrWhiteSpace(s) ? null : s;
            }
            finally { Marshal.ReleaseComObject(ps); }
        }

        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT v);

        // ---- callbacks (Windows' threads) ----
        sealed class VolumeCallback : IAudioEndpointVolumeCallback
        {
            readonly Sound owner; readonly bool mic;
            public VolumeCallback(Sound owner, bool mic) { this.owner = owner; this.mic = mic; }
            public int OnNotify(IntPtr data)
            {
                try
                {
                    Guid ctx = (Guid)Marshal.PtrToStructure(data, typeof(Guid));
                    bool muted = Marshal.ReadInt32(data, 16) != 0;
                    float vol = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(data, 20)), 0);
                    if (mic) owner.MicMuted = muted;
                    else { owner.Muted = muted; owner.Volume = (int)Math.Round(vol * 100); }
                    if (ctx != ownContext) owner.Notify();
                }
                catch { }
                return 0;
            }
        }

        sealed class NotificationClient : IMMNotificationClient
        {
            readonly Sound owner;
            public NotificationClient(Sound owner) { this.owner = owner; }
            void Dirty() { owner.dirty = true; owner.Notify(); }
            public int OnDeviceStateChanged(string id, int state) { Dirty(); return 0; }
            public int OnDeviceAdded(string id) { Dirty(); return 0; }
            public int OnDeviceRemoved(string id) { Dirty(); return 0; }
            public int OnDefaultDeviceChanged(int flow, int role, string id) { if (role == eConsole) Dirty(); return 0; }
            public int OnPropertyValueChanged(string id, PROPERTYKEY key) { return 0; }
        }

        // ---- COM declarations ----
        [StructLayout(LayoutKind.Sequential)]
        internal struct PROPERTYKEY { public Guid fmtid; public int pid; public PROPERTYKEY(Guid g, int p) { fmtid = g; pid = p; } }

        [StructLayout(LayoutKind.Sequential)]
        struct PROPVARIANT { public short vt, r1, r2, r3; public IntPtr p; public IntPtr p2; }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCo { }
        [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")] class PolicyConfigCo { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int Item(int index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object o);
            [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore props);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetState(out int state);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetAt(int index, out PROPERTYKEY key);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback cb);
            [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback cb);
            [PreserveSig] int GetChannelCount(out int count);
            [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid ctx);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
            [PreserveSig] int GetMasterVolumeLevel(out float db);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(int ch, float db, ref Guid ctx);
            [PreserveSig] int SetChannelVolumeLevelScalar(int ch, float level, ref Guid ctx);
            [PreserveSig] int GetChannelVolumeLevel(int ch, out float db);
            [PreserveSig] int GetChannelVolumeLevelScalar(int ch, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioEndpointVolumeCallback
        {
            [PreserveSig] int OnNotify(IntPtr data);
        }

        [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMNotificationClient
        {
            [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, int state);
            [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PROPERTYKEY key);
        }

        // Undocumented (Windows 7 and later); only SetDefaultEndpoint is called, the slots before it keep the order.
        [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPolicyConfig
        {
            [PreserveSig] int GetMixFormat();
            [PreserveSig] int GetDeviceFormat();
            [PreserveSig] int ResetDeviceFormat();
            [PreserveSig] int SetDeviceFormat();
            [PreserveSig] int GetProcessingPeriod();
            [PreserveSig] int SetProcessingPeriod();
            [PreserveSig] int GetShareMode();
            [PreserveSig] int SetShareMode();
            [PreserveSig] int GetPropertyValue();
            [PreserveSig] int SetPropertyValue();
            [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
            [PreserveSig] int SetEndpointVisibility();
        }
    }
}
