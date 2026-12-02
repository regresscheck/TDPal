using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TDPal
{
    // Vibration settings of the built-in controller (USB 0502:F901), stored in the controller's own profile and flash.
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

        // A short buzz through XInput so the new setting can be felt: strong (left) motor, then light (right) motor.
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
