using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace TDPal
{
    // Holds the profile, applies it to the hardware (EC, fans, Intel driver FPS cap), and runs the fan guard.
    // (Per-game profiles were removed for now; only "default" is used.)
    internal sealed class AppCore : IDisposable
    {
        public const string DefaultName = "default";

        // Fan guard: if fans are on Custom and the device gets hot, fall back to Auto until it cools down.
        // Uses Acer's CPU sensor (GetGamingSysInfo 0x01). It reads 33 °C idle / 42 °C at 8 W, lower than a
        // die temperature would, so the thresholds are conservative. The ACPI thermal zone is not used:
        // it stays at 56.1 °C regardless of load on this device.
        const double GuardTripC = 65, GuardReleaseC = 55;
        const double GuardTripWatts = 15, GuardReleaseWatts = 10; // used only when no temperature is available

        public event EventHandler Changed;

        readonly EcHid ec = new EcHid();
        readonly Fans fans = new Fans();
        readonly Sensors sensors = new Sensors();
        readonly FrameLimit frameLimit = new FrameLimit();
        readonly object applyGate = new object();
        readonly System.Windows.Forms.Timer applyTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer guardTimer = new System.Windows.Forms.Timer();
        double lastWatts = double.NaN, lastTemp = double.NaN;
        int lastRpm1 = -1, lastRpm2 = -1;

        // Battery / whole-device power. Two moving averages of the discharge rate (sampled every 2 s):
        // a fast one (~6 s) for the displayed watts and a slow one (~40 s) for the time-left estimate.
        bool batteryKnown, onAc;
        int chargeMw, remainingMwh, fullMwh;
        double deviceWattsFast = double.NaN, deviceWattsSlow = double.NaN;

        public Profile Current { get; private set; }
        public bool FanGuardActive { get; private set; }
        public string LastError { get; private set; }
        public int MinPl1 { get; private set; }
        public int MaxPl1 { get; private set; }
        public int MaxPl2 { get; private set; }

        public bool EcOk { get { return ec.IsOpen; } }
        public bool FansOk { get { return fans.Available; } }
        public bool FrameLimitOk { get { return frameLimit.Available; } }

        // FPS cap range offered in the panel; the driver accepts 30–300.
        public const int MinFps = 30, FpsStep = 5;
        public int MaxFps { get; private set; }

        public AppCore()
        {
            MinPl1 = 8;   // measured to be enforced; the EC advertises 10
            MaxPl1 = 40;
            MaxPl2 = 65;
            int v = ec.GetRange(2); if (v > 0) MaxPl1 = v;
            v = ec.GetRange(4); if (v > 0) MaxPl2 = v;

            int hz = FrameLimit.RefreshRateHz();
            MaxFps = hz >= 60 && hz <= 300 ? hz / FpsStep * FpsStep : 120;

            LoadQuietFactory();
            frameLimit.RecordOriginal();
            PredatorSenseOnButton = !AcerService.IsDisabled();
            ShowFpsCounter = Settings.ReadBool("fps_counter", false);
            GameInput = Clamp(Settings.ReadInt("game_input", InputBlock), InputShared, InputBlock);
            if (!ProfileStore.Exists(DefaultName)) ProfileStore.Save(DefaultName, FromHardware());
            Current = Sanitize(ProfileStore.Load(DefaultName));
            AppLog.Write("start, pid " + Process.GetCurrentProcess().Id + "; profile " + ModeName(Current.Mode) + " " + Current.Pl1 + "/" + Current.Pl2 +
                " W; EC " + (EcOk ? DescribeEc() : "not found"));

            applyTimer.Interval = 350;
            applyTimer.Tick += delegate { applyTimer.Stop(); ApplyAsync(); };
            guardTimer.Interval = 2000;
            guardTimer.Tick += delegate { CheckGuard(); };
            guardTimer.Start();

            ApplyAsync();
            RefreshVibration();
        }

        public static string ModeName(int m)
        {
            switch (m)
            {
                case 0: return "Balanced";
                case 1: return "Turbo";
                case 2: return "Quiet";
                case 3: return "Manual";
                case Profile.CustomSilent: return "Custom (silent)";
                default: return "?";
            }
        }

        public static bool HasCustomLimits(int mode) { return mode == 3 || mode == Profile.CustomSilent; }

        // Quiet's factory limits (PL1, X, PL2). "Custom (silent)" writes the user's limits into Quiet, so the
        // originals are recorded once and written back whenever another mode is chosen and on exit.
        // Factory values on the tested unit: 30 / 35 / 65 W.
        int[] quietFactory = { 30, 35, 65 };
        int manualDefaultX = 30; // Manual's X as found on this unit; PredatorSense never changes it

        // The EC takes three limits per mode. The middle one (X) had no measurable effect when changed, so it is
        // not a setting: each mode is always written with the X value found on the device.
        int DefaultX(int mode) { return mode == Profile.CustomSilent ? quietFactory[1] : manualDefaultX; }

        void LoadQuietFactory()
        {
            int mx = Settings.ReadInt("manual_x", -1);
            if (mx > 0) manualDefaultX = mx;
            else
            {
                int[] m = ec.GetLimits(3);
                if (m != null && m[1] > 0) manualDefaultX = m[1];
                Settings.WriteInt("manual_x", manualDefaultX);
            }
            int pl1 = Settings.ReadInt("quiet_pl1", -1), x = Settings.ReadInt("quiet_x", -1), pl2 = Settings.ReadInt("quiet_pl2", -1);
            if (pl1 > 0 && x > 0 && pl2 > 0) { quietFactory = new[] { pl1, x, pl2 }; return; }
            int[] l = ec.GetLimits(2);
            // Only trust a live reading that looks like a stock preset (PL2 above PL1); otherwise keep the measured defaults.
            if (l != null && l[2] > l[0]) quietFactory = l;
            Settings.WriteInt("quiet_pl1", quietFactory[0]);
            Settings.WriteInt("quiet_x", quietFactory[1]);
            Settings.WriteInt("quiet_pl2", quietFactory[2]);
        }

        // Caller holds applyGate.
        void RestoreQuietIfChanged()
        {
            int[] q = ec.GetLimits(2);
            if (q != null && (q[0] != quietFactory[0] || q[1] != quietFactory[1] || q[2] != quietFactory[2]))
            {
                AppLog.Write("restore Quiet factory limits " + quietFactory[0] + "/" + quietFactory[1] + "/" + quietFactory[2] + " (was " + q[0] + "/" + q[1] + "/" + q[2] + ")");
                ec.SetLimits(2, quietFactory[0], quietFactory[1], quietFactory[2]);
            }
        }

        public static string FanModeName(int m)
        {
            switch (m) { case Fans.Auto: return "Auto"; case Fans.Max: return "Max"; case Fans.Custom: return "Custom"; default: return "?"; }
        }

        public string StatusLine()
        {
            var parts = new List<string>();
            // RAPL "package" power covers the whole chip: CPU cores, integrated Arc GPU, memory controller, etc.
            parts.Add(double.IsNaN(lastWatts) ? "SoC -- W" : "SoC " + lastWatts.ToString("0.0") + " W");
            if (!double.IsNaN(lastTemp)) parts.Add(lastTemp.ToString("0") + " °C");
            if (lastRpm1 >= 0 && lastRpm2 >= 0) parts.Add("fans " + lastRpm1 + "/" + lastRpm2 + " rpm");
            if (!EcOk) parts.Add("EC not found");
            if (!FansOk) parts.Add("fan control unavailable");
            if (!FrameLimitOk) parts.Add("FPS cap unavailable");
            if (FanGuardActive) parts.Add("fan guard on");
            if (LastError != null) parts.Add("error: " + LastError);
            return string.Join("  ·  ", parts.ToArray());
        }

        void UpdateBattery()
        {
            bool ac; int dis, chg, rem, full;
            batteryKnown = sensors.ReadBattery(out ac, out dis, out chg, out rem, out full);
            if (!batteryKnown) return;
            if (ac || dis <= 0) { deviceWattsFast = deviceWattsSlow = double.NaN; } // averages restart after unplugging
            else
            {
                double w = dis / 1000.0;
                deviceWattsFast = double.IsNaN(deviceWattsFast) ? w : deviceWattsFast + 0.3 * (w - deviceWattsFast);
                deviceWattsSlow = double.IsNaN(deviceWattsSlow) ? w : deviceWattsSlow + 0.05 * (w - deviceWattsSlow);
            }
            onAc = ac; chargeMw = chg; remainingMwh = rem; fullMwh = full;
        }

        // Live values for the panel header (NaN / -1 when unknown).
        public double SocWatts { get { return lastWatts; } }
        public double CpuTempC { get { return lastTemp; } }
        public int Fan1Rpm { get { return lastRpm1; } }
        public int Fan2Rpm { get { return lastRpm2; } }
        public bool BatteryKnown { get { return batteryKnown; } }
        public bool OnAc { get { return onAc; } }
        public int ChargeMw { get { return chargeMw; } }
        public int RemainingMwh { get { return remainingMwh; } }
        public int BatteryPercent { get { return fullMwh > 0 ? (int)Math.Round(100.0 * remainingMwh / fullMwh) : -1; } }
        public double DeviceWatts { get { return deviceWattsFast; } }

        // Estimated time left on battery, e.g. "1 h 35 m", or null while it is still being measured.
        public string TimeLeft()
        {
            if (onAc || double.IsNaN(deviceWattsSlow) || deviceWattsSlow <= 0.5) return null;
            double hours = remainingMwh / 1000.0 / deviceWattsSlow;
            int h = (int)hours, m = (int)Math.Round((hours - h) * 60);
            if (m == 60) { h++; m = 0; }
            return h > 0 ? h + " h " + m + " m" : m + " m";
        }

        // Second status line: battery level, whole-device power and estimated time left.
        public string BatteryLine()
        {
            if (!batteryKnown) return "Battery: no data";
            string pct = fullMwh > 0 ? (100.0 * remainingMwh / fullMwh).ToString("0") + "%" : (remainingMwh / 1000.0).ToString("0.0") + " Wh";
            string energy = (remainingMwh / 1000.0).ToString("0.0") + " Wh";
            if (onAc)
                return "Battery " + pct + "  ·  on charger" + (chargeMw > 0 ? " (charging " + (chargeMw / 1000.0).ToString("0") + " W)" : "");
            if (double.IsNaN(deviceWattsFast)) return "Battery " + pct + " (" + energy + ")  ·  measuring device power…";
            string line = "Battery " + pct + "  ·  device " + deviceWattsFast.ToString("0.0") + " W";
            if (!double.IsNaN(deviceWattsSlow) && deviceWattsSlow > 0.5)
            {
                double hours = remainingMwh / 1000.0 / deviceWattsSlow;
                int h = (int)hours, m = (int)Math.Round((hours - h) * 60);
                if (m == 60) { h++; m = 0; }
                line += "  ·  ~" + (h > 0 ? h + " h " : "") + m + " min left";
            }
            return line;
        }

        Profile FromHardware()
        {
            var p = new Profile();
            int m = ec.GetMode();
            if (m >= 0 && m <= 3) p.Mode = m;
            int[] l = ec.GetLimits(3);
            if (l != null) { p.Pl1 = l[0]; p.Pl2 = l[2]; }
            p.FanMode = Fans.Auto;
            return p;
        }

        Profile Sanitize(Profile p)
        {
            if (p.Mode < 0 || p.Mode > Profile.CustomSilent) p.Mode = 2;
            p.Pl1 = Clamp(p.Pl1, MinPl1, MaxPl1);
            p.Pl2 = Clamp(p.Pl2, p.Pl1, MaxPl2);
            if (p.FanMode < Fans.Auto || p.FanMode > Fans.Custom) p.FanMode = Fans.Auto;
            p.Fan1 = Clamp(p.Fan1, 0, 100);
            p.Fan2 = Clamp(p.Fan2, 0, 100);
            if (p.FpsCap != 0) p.FpsCap = Clamp(p.FpsCap, MinFps, MaxFps);
            return p;
        }

        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }

        void RaiseChanged()
        {
            EventHandler h = Changed;
            if (h != null) h(this, EventArgs.Empty);
        }

        // Called by the overlay: updates the active profile, saves it, and applies it after a short pause.
        public void Update(Profile p)
        {
            Current = Sanitize(p.Clone());
            ProfileStore.Save(DefaultName, Current);
            RaiseChanged();
            applyTimer.Stop();
            applyTimer.Start();
        }

        void ApplyAsync()
        {
            Profile p = Current.Clone();
            bool guard = FanGuardActive;
            ThreadPool.QueueUserWorkItem(delegate { ApplyNow(p, guard); });
        }

        void ApplyNow(Profile p, bool guard)
        {
            lock (applyGate)
            {
                try
                {
                    string error = null;
                    if (EcOk)
                    {
                        byte ecMode = (byte)p.Mode;
                        int x = DefaultX(p.Mode);
                        if (p.Mode == 3)
                        {
                            if (!ec.SetLimits(3, p.Pl1, x, Math.Max(p.Pl1, p.Pl2))) error = "TDP write failed";
                        }
                        if (p.Mode == Profile.CustomSilent)
                        {
                            // Quiet with the user's limits: unlike Manual, Quiet lets custom fans stop.
                            ecMode = 2;
                            if (!ec.SetLimits(2, p.Pl1, x, Math.Max(p.Pl1, p.Pl2))) error = "TDP write failed";
                        }
                        else RestoreQuietIfChanged();
                        if (!ec.SetMode(ecMode)) error = "mode write failed";
                    }
                    if (FansOk)
                    {
                        int mode = guard ? Fans.Auto : p.FanMode;
                        if (!fans.SetMode(mode)) error = "fan mode write failed";
                        if (mode == Fans.Custom)
                        {
                            fans.SetSpeed(Fans.Fan1, p.Fan1);
                            fans.SetSpeed(Fans.Fan2, p.Fan2);
                        }
                    }
                    if (FrameLimitOk && !frameLimit.Set(p.FpsCap)) error = "FPS cap write failed";
                    LastError = error;
                    AppLog.Write("apply " + ModeName(p.Mode) + " " + p.Pl1 + "/" + DefaultX(p.Mode) + "/" + Math.Max(p.Pl1, p.Pl2) +
                        " W, fans " + FanModeName(guard ? Fans.Auto : p.FanMode) + (error != null ? " - " + error : "") + "; EC now " + DescribeEc());
                }
                catch (Exception ex) { LastError = ex.Message; AppLog.Write("apply failed: " + ex.Message); }
            }
        }

        string DescribeEc()
        {
            int m = ec.GetMode();
            int[] q = ec.GetLimits(2), man = ec.GetLimits(3);
            return "mode " + m + ", Quiet " + (q == null ? "?" : q[0] + "/" + q[1] + "/" + q[2]) +
                ", Manual " + (man == null ? "?" : man[0] + "/" + man[1] + "/" + man[2]);
        }

        // Something outside the app (seen right after start-up, and possible after standby) can put Quiet back to its
        // factory limits or change the mode. Every few seconds the EC is compared with the profile, and the profile
        // is written again if they differ (at most every 10 s). Each case is logged.
        int verifyTick;
        int verifying;
        DateTime lastReassert = DateTime.MinValue;

        void VerifyAsync()
        {
            if (!EcOk || Interlocked.Exchange(ref verifying, 1) == 1) return;
            Profile p = Current.Clone();
            bool guard = FanGuardActive;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (!Monitor.TryEnter(applyGate)) return; // an apply is running
                    try
                    {
                        int expectedMode = p.Mode == Profile.CustomSilent ? 2 : p.Mode;
                        int m = ec.GetMode();
                        if (m < 0) return;
                        string diff = null;
                        if (m != expectedMode) diff = "mode " + m + " instead of " + expectedMode;
                        else if (HasCustomLimits(p.Mode))
                        {
                            int[] l = ec.GetLimits((byte)expectedMode);
                            if (l == null) return;
                            int x = DefaultX(p.Mode), pl2 = Math.Max(p.Pl1, p.Pl2);
                            if (l[0] != p.Pl1 || l[1] != x || l[2] != pl2)
                                diff = "limits " + l[0] + "/" + l[1] + "/" + l[2] + " instead of " + p.Pl1 + "/" + x + "/" + pl2;
                        }
                        if (diff == null) return;
                        if (DateTime.UtcNow < lastReassert.AddSeconds(10)) { AppLog.Write("EC changed outside the app (" + diff + "); waiting before re-applying"); return; }
                        lastReassert = DateTime.UtcNow;
                        AppLog.Write("EC changed outside the app (" + diff + "); re-applying " + ModeName(p.Mode));
                        ApplyNow(p, guard);
                    }
                    finally { Monitor.Exit(applyGate); }
                }
                catch (Exception ex) { AppLog.Write("verify failed: " + ex.Message); }
                finally { Interlocked.Exchange(ref verifying, 0); }
            });
        }

        // ---- Controller vibration (stored in the controller's flash, not in the app's profile) ----
        readonly PadVibration pad = new PadVibration();
        readonly object vibGate = new object();
        System.Windows.Forms.Timer vibTimer;
        int vibGeneration;
        public bool PadOk { get; private set; }
        public int VibLeft { get; private set; }
        public int VibRight { get; private set; }
        public int MotorType { get; private set; }

        // Reads the controller's current values (e.g. after PredatorSense changed them). Runs off the UI thread.
        public void RefreshVibration()
        {
            int gen = vibGeneration;
            ThreadPool.QueueUserWorkItem(delegate
            {
                int l, r, m;
                bool ok;
                lock (vibGate) ok = pad.Read(out l, out r, out m);
                if (gen != vibGeneration) return; // a newer change from the panel wins
                PadOk = ok;
                if (ok) { VibLeft = l; VibRight = r; MotorType = m; }
                RaiseChanged();
            });
        }

        // Called by the panel; the write happens after a short pause so slider drags become one write and one flash save.
        public void SetVibration(int left, int right, int motorType)
        {
            if (!PadOk) return;
            VibLeft = Clamp(left, 0, 100); VibRight = Clamp(right, 0, 100);
            MotorType = Clamp(motorType, 0, PadVibration.MotorTypeNames.Length - 1);
            vibGeneration++;
            RaiseChanged();
            if (vibTimer == null)
            {
                vibTimer = new System.Windows.Forms.Timer();
                vibTimer.Interval = 450;
                vibTimer.Tick += delegate { vibTimer.Stop(); ApplyVibrationAsync(); };
            }
            vibTimer.Stop();
            vibTimer.Start();
        }

        void ApplyVibrationAsync()
        {
            int l = VibLeft, r = VibRight, m = MotorType;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok;
                lock (vibGate) ok = pad.Write(l, r, m);
                if (ok) { if (LastError == "vibration write failed") LastError = null; PadVibration.TestBuzz(); }
                else LastError = "vibration write failed";
                RaiseChanged();
            });
        }

        public void TestVibration() { ThreadPool.QueueUserWorkItem(delegate { PadVibration.TestBuzz(); }); }

        // ---- Controller presses kept away from the game while the panel is open ----
        // Shared: the game gets every press too. Focus: the panel takes the foreground, and games that ignore the
        // controller in the background stop reacting (all buttons keep working, but exclusive-fullscreen games
        // minimize). Block: PadCapture switches the controller out of XInput instead; the game keeps the
        // foreground and gets no gamepad input, but only d-pad, A and B reach the panel.
        public const int InputShared = 0, InputFocus = 1, InputBlock = 2;
        public int GameInput { get; private set; }

        public void SetGameInput(int mode)
        {
            GameInput = Clamp(mode, InputShared, InputBlock);
            Settings.WriteInt("game_input", GameInput);
            RaiseChanged();
        }

        // The controller's gamepad mode. These block for up to a second: call them off the UI thread.
        public bool PadReadMode(out int mode, out int mkeys) { lock (vibGate) return pad.ReadMode(out mode, out mkeys); }
        public bool PadSetMode(int mode, int mkeys) { lock (vibGate) return pad.SetMode(mode, mkeys); }
        public void PadRecoverMode() { lock (vibGate) PadCapture.Recover(pad); }

        // In-game FPS readout (FpsOverlay); the tray app shows or hides it on Changed.
        public bool ShowFpsCounter { get; private set; }

        public void SetShowFpsCounter(bool on)
        {
            ShowFpsCounter = on;
            Settings.WriteBool("fps_counter", on);
            RaiseChanged();
        }

        // PredatorSense reacts to the Predator button only while Acer's central service runs.
        public bool PredatorSenseOnButton { get; private set; }
        public bool PredatorSenseSwitching { get; private set; }

        public void RefreshPredatorSenseState()
        {
            if (!PredatorSenseSwitching) PredatorSenseOnButton = !AcerService.IsDisabled();
        }

        // Starting/stopping the service can take several seconds, so it runs off the UI thread.
        public void SetPredatorSenseOnButton(bool enabled)
        {
            if (PredatorSenseSwitching) return;
            PredatorSenseSwitching = true;
            RaiseChanged();
            var ui = System.Threading.SynchronizationContext.Current;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                try { AcerService.SetEnabled(enabled); }
                catch (Exception ex) { error = "PredatorSense switch failed: " + ex.Message; }
                ui.Post(delegate
                {
                    PredatorSenseSwitching = false;
                    PredatorSenseOnButton = !AcerService.IsDisabled();
                    if (error != null) LastError = error;
                    RaiseChanged();
                }, null);
            });
        }

        void CheckGuard()
        {
            lastWatts = sensors.PackageWatts();
            int t = fans.ReadSensor(0x01);
            lastTemp = t > 0 && t < 130 ? t : double.NaN;
            lastRpm1 = fans.ReadSensor(0x04);
            lastRpm2 = fans.ReadSensor(0x08);
            UpdateBattery();
            bool wasActive = FanGuardActive;
            if (Current.FanMode != Fans.Custom) FanGuardActive = false;
            else
            {
                bool lowFans = Math.Max(Current.Fan1, Current.Fan2) < 40;
                bool trip, release;
                if (!double.IsNaN(lastTemp)) { trip = lastTemp >= GuardTripC; release = lastTemp <= GuardReleaseC; }
                else { trip = lowFans && lastWatts >= GuardTripWatts; release = lastWatts < GuardReleaseWatts; }
                if (!FanGuardActive && trip) FanGuardActive = true;
                else if (FanGuardActive && release) FanGuardActive = false;
            }
            if (wasActive != FanGuardActive) ApplyAsync();
            else if (++verifyTick % 3 == 0 && !applyTimer.Enabled) VerifyAsync(); // every ~6 s, not while a change is pending
            RaiseChanged();
        }

        // On exit: fans back to Auto so nothing is left at a custom (possibly 0 %) speed, Quiet back to its
        // factory limits so the presets behave normally without this app, and the driver's FPS cap back to
        // what it was before the app first ran.
        public void Dispose()
        {
            applyTimer.Stop(); guardTimer.Stop();
            AppLog.Write("exit");
            lock (applyGate)
            {
                try { if (FansOk) fans.SetMode(Fans.Auto); } catch { }
                try { if (EcOk) RestoreQuietIfChanged(); } catch { }
                try { frameLimit.RestoreOriginal(); } catch { }
            }
            if (vibTimer != null && vibTimer.Enabled) { vibTimer.Stop(); lock (vibGate) pad.Write(VibLeft, VibRight, MotorType); } // pending change
            pad.Dispose();
            frameLimit.Dispose();
            ec.Dispose();
        }

        // The same reset as Dispose, without a running instance: used by "--cleanup" (uninstall), which also covers
        // an instance that was killed instead of exited. Each part is skipped if its device or saved value is missing.
        public static void RestoreHardwareDefaults()
        {
            try { var f = new Fans(); if (f.Available) f.SetMode(Fans.Auto); } catch { }
            try
            {
                int pl1 = Settings.ReadInt("quiet_pl1", -1), x = Settings.ReadInt("quiet_x", -1), pl2 = Settings.ReadInt("quiet_pl2", -1);
                if (pl1 > 0 && x > 0 && pl2 > 0)
                    using (var e = new EcHid())
                    {
                        int[] q = e.IsOpen ? e.GetLimits(2) : null;
                        if (q != null && (q[0] != pl1 || q[1] != x || q[2] != pl2))
                        {
                            AppLog.Write("cleanup: restore Quiet factory limits " + pl1 + "/" + x + "/" + pl2 + " (was " + q[0] + "/" + q[1] + "/" + q[2] + ")");
                            e.SetLimits(2, pl1, x, pl2);
                        }
                    }
            }
            catch { }
            try { using (var fl = new FrameLimit()) fl.RestoreOriginal(); } catch { }
        }
    }
}
