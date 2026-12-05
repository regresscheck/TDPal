using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TDPal
{
    // Vibration and stick-light settings of the built-in controller (USB 0502:F901), stored in the controller's own profile and flash.
    // Vendor HID collection: usage page 0xFFA0, 64-byte reports. Out: 0F 00 00 3C <cmd> ...; in: 10 00 00 3C <type> ...
    //   0x04 <profile> <offH> <offL> <len>         read profile bytes -> type 0x05 (data from byte 9)
    //   0x21 <profile> <offH> <offL> <len> <data>  write profile bytes to RAM -> ack type 0x06
    //   0x22                                       save RAM to flash -> ack type 0x06 after ~0.4 s
    // Profile offsets: 0x22 left motor %, 0x23 right motor %, 0x39 motor type (General, FPS, Racing, AVG, SPG, RPG).
    internal sealed class PadVibration : IDisposable
    {
        public const int OffLeft = 0x22, OffRight = 0x23, OffMotorType = 0x39;
        public static readonly string[] MotorTypeNames = { "General", "FPS", "Racing", "AVG", "SPG", "RPG" };
        const byte WriteProfile = 1; // PredatorSense writes profile 1; reads of profile 0 return profile 1

        readonly object gate = new object();
        readonly BlockingCollection<byte[]> replies = new BlockingCollection<byte[]>(64);
        FileStream stream;
        Thread reader;

        static string FindPath()
        {
            foreach (string p in Native.HidPaths())
            {
                if (p.IndexOf("vid_0502&pid_f901", StringComparison.OrdinalIgnoreCase) < 0) continue;
                ushort page; int outLen;
                if (Native.HidCaps(p, out page, out outLen) && page == 0xFFA0 && outLen == 64) return p;
            }
            return null;
        }

        // Caller holds gate.
        bool EnsureOpen()
        {
            if (stream != null) return true;
            string path = FindPath();
            if (path == null) return false;
            SafeFileHandle h = Native.CreateFile(path, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_RW,
                IntPtr.Zero, Native.OPEN_EXISTING, 0x40000000 /* FILE_FLAG_OVERLAPPED */, IntPtr.Zero);
            if (h.IsInvalid) return false;
            stream = new FileStream(h, FileAccess.ReadWrite, 64, true);
            FileStream s = stream;
            reader = new Thread(delegate()
            {
                var buf = new byte[64];
                try
                {
                    while (true)
                    {
                        int n = s.Read(buf, 0, 64);
                        if (n <= 0) break;
                        if (n == 64 && buf[0] == 0x10 && buf[3] == 0x3C) replies.TryAdd((byte[])buf.Clone());
                    }
                }
                catch { }
            });
            reader.IsBackground = true;
            reader.Name = "Pad HID reader";
            reader.Start();
            return true;
        }

        // Caller holds gate.
        void Close()
        {
            if (stream != null) { try { stream.Dispose(); } catch { } stream = null; }
            byte[] junk;
            while (replies.TryTake(out junk)) { }
        }

        // Caller holds gate. Sends a command and waits for a reply of the given type (byte 4); null on timeout.
        byte[] Send(byte[] args, byte replyType, int timeoutMs, Func<byte[], bool> match)
        {
            if (!EnsureOpen()) return null;
            byte[] junk;
            while (replies.TryTake(out junk)) { } // drop stale reports
            var rep = new byte[64];
            rep[0] = 0x0F; rep[3] = 0x3C;
            Array.Copy(args, 0, rep, 4, Math.Min(args.Length, 60));
            try { stream.Write(rep, 0, 64); }
            catch { Close(); return null; }
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                if (left <= 0) return null;
                byte[] r;
                if (!replies.TryTake(out r, left)) return null;
                if (r[4] == replyType && (match == null || match(r))) return r;
            }
        }

        // Reads left %, right %, motor type. False if the controller doesn't answer.
        public bool Read(out int left, out int right, out int motorType)
        {
            left = right = motorType = -1;
            lock (gate)
            {
                const int start = OffLeft, len = OffMotorType - OffLeft + 1;
                byte[] r = Send(new byte[] { 0x04, 0, 0, (byte)start, (byte)len }, 0x05, 1500,
                    delegate(byte[] x) { return x[6] == 0 && x[7] == start && x[8] == len; });
                if (r == null) return false;
                left = r[9 + OffLeft - start];
                right = r[9 + OffRight - start];
                motorType = r[9 + OffMotorType - start];
                return true;
            }
        }

        // Writes one profile byte to RAM.
        bool WriteByte(int offset, int value)
        {
            byte[] r = Send(new byte[] { 0x21, WriteProfile, (byte)(offset >> 8), (byte)offset, 1, (byte)value }, 0x06, 800, null);
            return r != null;
        }

        // Writes the values that differ from the controller's, then saves to flash once.
        public bool Write(int left, int right, int motorType)
        {
            lock (gate)
            {
                int l, r, m;
                if (!Read(out l, out r, out m)) return false;
                bool changed = false, ok = true;
                if (left != l) { ok &= WriteByte(OffLeft, left); changed = true; }
                if (right != r) { ok &= WriteByte(OffRight, right); changed = true; }
                if (motorType != m) { ok &= WriteByte(OffMotorType, motorType); changed = true; }
                if (changed && ok) ok = Send(new byte[] { 0x22 }, 0x06, 2000, null) != null;
                return ok;
            }
        }

        // ---- Stick lights ----
        // Light block at 0x248: active effect slot, audio rhythm, reserved; then 4 slots of 220 bytes from 0x24B:
        // keyframe count, effect number (9), speed, brightness 0-100, then up to 8 keyframes of 9 LEDs x RGB.
        // 0x09 asks the controller to apply the lights (it applies a write by itself as well; no reply).
        public const int OffLight = 0x248, OffLightSlot = 0x24B, LightSlotSize = 220, LightLeds = 9;

        // Brightness of the active effect, and its colour if it is one colour for all LEDs (0xRRGGBB), else -1
        // (an animated or mixed effect set in PredatorSense).
        public bool ReadLight(out int brightness, out int rgb)
        {
            brightness = rgb = -1;
            lock (gate)
            {
                byte[] b = ReadBytes(OffLight, 3 + 4 + 3 * LightLeds);
                if (b == null) return false;
                int active = b[0];
                if (active == 0)
                {
                    brightness = b[6];
                    bool one = b[3] == 1;
                    for (int i = 1; i < LightLeds && one; i++)
                        one = b[7 + 3 * i] == b[7] && b[8 + 3 * i] == b[8] && b[9 + 3 * i] == b[9];
                    if (one) rgb = (b[7] << 16) | (b[8] << 8) | b[9];
                    return true;
                }
                if (active > 3) return false;
                byte[] h = ReadBytes(OffLightSlot + active * LightSlotSize, 4);
                if (h == null) return false;
                brightness = h[3];
                return true;
            }
        }

        // rgb >= 0: one colour on every LED (slot 0, made the active one); rgb < 0: only the brightness of the
        // active effect. save: also store it in flash (else it lasts until the controller restarts).
        public bool WriteLight(int brightness, int rgb, bool save)
        {
            brightness = Math.Max(0, Math.Min(100, brightness));
            lock (gate)
            {
                byte[] b = ReadBytes(OffLight, 3 + 4);
                if (b == null) return false;
                bool ok;
                if (rgb < 0)
                {
                    int active = Math.Min((int)b[0], 3);
                    ok = WriteBytes(OffLightSlot + active * LightSlotSize + 3, new[] { (byte)brightness });
                }
                else
                {
                    ok = b[0] == 0 || WriteBytes(OffLight, new byte[] { 0 });
                    var slot = new byte[4 + 3 * LightLeds];
                    slot[0] = 1;                              // one keyframe: a steady colour
                    slot[1] = b[4] != 0 ? b[4] : (byte)9;     // effect number as stored
                    slot[2] = b[5];                           // speed as stored
                    slot[3] = (byte)brightness;
                    for (int i = 0; i < LightLeds; i++)
                    {
                        slot[4 + 3 * i] = (byte)(rgb >> 16); slot[5 + 3 * i] = (byte)(rgb >> 8); slot[6 + 3 * i] = (byte)rgb;
                    }
                    ok &= WriteBytes(OffLightSlot, slot);
                }
                Send(new byte[] { 0x09 }, 0x06, 60, null);
                if (ok && save) ok = Send(new byte[] { 0x22 }, 0x06, 2000, null) != null;
                return ok;
            }
        }

        // ---- Back buttons ----
        // M1 (key 17) and M2 (key 18) records at 0x0BA and 0x163 start like every key record: type, flags, turbo
        // speed, then the key it acts as. Type 1 = acts as that key (held for as long as the back button is held),
        // type 2 = plays the macro stored after the record (PredatorSense's setting; the macro itself is left alone).
        // Key numbers: 1-4 D-pad, 5/6 LB/RB, 7/8 L3/R3, 9-12 A B X Y, 14 View, 15 Menu, 19/20 LT/RT, 255 nothing.
        // Keyboard keys 50-156 (letters in keyboard rows), mouse 200-206. A key can be held with Ctrl, Shift, Alt and
        // Win: the record has 5 key slots, pressed together (the controller presses modifiers first in any order);
        // TDPal puts the modifiers in the slots before the key.
        public const int BackMacro = 0, BackNone = 255;
        public const int ModCtrl = 1, ModShift = 2, ModAlt = 4, ModWin = 8;   // value bits 8-11
        static readonly int[] ModKeys = { 116, 104, 118, 117 };               // left Ctrl, left Shift, left Alt, Win
        static readonly int[] BackOffsets = { 0x0BA, 0x163 };
        static readonly int[] BackOwnKeys = { 17, 18 };

        // Each value: the key the button acts as (plus Mod* << 8), BackMacro, or -1 (something this doesn't know).
        public bool ReadBack(out int m1, out int m2)
        {
            m1 = m2 = -1;
            lock (gate)
            {
                byte[] a = ReadBytes(BackOffsets[0], 8), b = a == null ? null : ReadBytes(BackOffsets[1], 8);
                if (b == null) return false;
                m1 = BackValue(a); m2 = BackValue(b);
                return true;
            }
        }

        static int BackValue(byte[] rec)
        {
            if (rec[0] == 2) return BackMacro;
            if (rec[0] != 1) return -1;
            int key = -1, mods = 0;
            for (int i = 3; i < 8 && rec[i] != 0; i++)
            {
                int m = Array.IndexOf(ModKeys, (int)rec[i]);
                bool last = i == 7 || rec[i + 1] == 0;
                if (!last && m >= 0) mods |= 1 << m;      // a modifier before the key
                else if (last) key = rec[i];
                else return -1;                            // two keys that are not modifiers: not set by TDPal
            }
            return key < 0 ? -1 : key | (mods << 8);
        }

        static byte[] BackMap(int v)
        {
            var map = new byte[5];
            int n = 0;
            for (int m = 0; m < ModKeys.Length; m++) if ((v >> 8 & (1 << m)) != 0) map[n++] = (byte)ModKeys[m];
            map[n] = (byte)v;
            return map;
        }

        // Writes the records that differ (flags and turbo speed kept) and saves them to flash.
        public bool WriteBack(int m1, int m2)
        {
            int[] want = { m1, m2 };
            lock (gate)
            {
                bool ok = true, changed = false;
                for (int i = 0; i < 2; i++)
                {
                    if (want[i] < 0) continue;
                    byte[] rec = ReadBytes(BackOffsets[i], 8);
                    if (rec == null) { ok = false; continue; }
                    if (BackValue(rec) == want[i]) continue;
                    bool macro = want[i] == BackMacro;
                    var data = new byte[8];
                    data[0] = (byte)(macro ? 2 : 1); data[1] = rec[1]; data[2] = rec[2];
                    if (macro) data[3] = (byte)BackOwnKeys[i]; else Array.Copy(BackMap(want[i]), 0, data, 3, 5);
                    ok &= WriteBytes(BackOffsets[i], data);
                    changed = true;
                }
                if (changed && ok) ok = Send(new byte[] { 0x22 }, 0x06, 2000, null) != null;
                return ok;
            }
        }

        // Caller holds gate. Profile bytes (len <= 55); null if the controller doesn't answer.
        byte[] ReadBytes(int offset, int len)
        {
            byte[] r = Send(new byte[] { 0x04, 0, (byte)(offset >> 8), (byte)offset, (byte)len }, 0x05, 1500,
                delegate(byte[] x) { return x[6] == (byte)(offset >> 8) && x[7] == (byte)offset && x[8] == len; });
            if (r == null) return null;
            var d = new byte[len];
            Array.Copy(r, 9, d, 0, len);
            return d;
        }

        // Caller holds gate. Writes profile bytes to RAM (len <= 55).
        bool WriteBytes(int offset, byte[] data)
        {
            var args = new byte[5 + data.Length];
            args[0] = 0x21; args[1] = WriteProfile; args[2] = (byte)(offset >> 8); args[3] = (byte)offset; args[4] = (byte)data.Length;
            Array.Copy(data, 0, args, 5, data.Length);
            return Send(args, 0x06, 800, null) != null;
        }

        // Gamepad mode (PadCapture): 0x26 reads it -> type 0x27 (byte 5 mode, byte 6 M-keys function);
        // 0x24 <mode> <M-keys> switches it -> ack type 0x06. Mode 1 = XInput, 4 = Desktop (keyboard and mouse).
        public bool ReadMode(out int mode, out int mkeys)
        {
            mode = mkeys = -1;
            lock (gate)
            {
                byte[] r = Send(new byte[] { 0x26 }, 0x27, 800, null);
                if (r == null) return false;
                mode = r[5]; mkeys = r[6];
                return true;
            }
        }

        // True when the controller reports the new mode (the ack alone can get lost among other replies).
        public bool SetMode(int mode, int mkeys)
        {
            lock (gate)
            {
                if (Send(new byte[] { 0x24, (byte)mode, (byte)mkeys }, 0x06, 800, null) != null) return true;
                int m, k;
                return ReadMode(out m, out k) && m == mode;
            }
        }

        // A short buzz through XInput so the new setting can be felt: left motor, then right motor.
        public static void TestBuzz()
        {
            int user = -1;
            for (int u = 0; u < 4; u++) { Native.XINPUT_STATE st; if (Native.XInputGetState(u, out st) == 0) { user = u; break; } }
            if (user < 0) return;
            var v = new Native.XINPUT_VIBRATION();
            v.wLeftMotorSpeed = 0xFFFF; Native.XInputSetState(user, ref v);
            Thread.Sleep(450);
            v.wLeftMotorSpeed = 0; Native.XInputSetState(user, ref v);
            Thread.Sleep(200);
            v.wRightMotorSpeed = 0xFFFF; Native.XInputSetState(user, ref v);
            Thread.Sleep(450);
            v.wRightMotorSpeed = 0; Native.XInputSetState(user, ref v);
        }

        public void Dispose() { lock (gate) Close(); }
    }
}
