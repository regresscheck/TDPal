using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace TDPal
{
    // Holds the profile in force (Default, or the own settings of a running game), applies it to the hardware
    // (EC, fans, Intel driver FPS cap, CPU boost), and runs the fan guard.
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

            // The FPS cap goes up to the screen's highest refresh rate, whichever rate is in use right now.
            int[] rates = DisplayMode.Rates();
            RefreshHz = DisplayMode.Current();
            RefreshChoices = Choices(rates, RefreshHz);
            int hz = rates.Length > 0 ? rates[rates.Length - 1] : FrameLimit.RefreshRateHz();
            MaxFps = hz >= 60 && hz <= 300 ? hz / FpsStep * FpsStep : 120;

            LoadManualX();
            frameLimit.RecordOriginal();
            PredatorSenseOn = !AcerService.IsDisabled();
            ShowFpsCounter = Settings.ReadBool("fps_counter", false);
            GameInput = Clamp(Settings.ReadInt("game_input", InputBlock), InputShared, InputBlock);
            WakeOnButton = Settings.ReadBool("wake_on_button", true);
            OpenFromOtherPad = Settings.ReadBool("open_other_pad", true);
            OpenCombo = Clamp(Settings.ReadInt("open_combo", PadWatcher.ComboViewMenu), PadWatcher.ComboViewMenu, PadWatcher.ComboSticks);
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
            RefreshChargeLimit();
            RefreshStartup();
            Sound = new Sound();
            Sound.Changed += OnSoundChanged;
            Brightness = TDPal.Brightness.Read();
        }

        public static string ModeName(int m)
        {
            switch (m)
            {
                case 0: return "Balanced";
                case 1: return "Turbo";
                case 2: return "Quiet";
                case 3: return "Manual";
                default: return "?";
            }
        }

        // Only Manual takes the user's limits. Limits written into a preset are stored by the EC but were measured
        // not to be enforced, so the presets are left alone.
        public static bool HasCustomLimits(int mode) { return mode == 3; }

        // The EC takes three limits per mode. The middle one (X) had no measurable effect when changed, so it is
        // not a setting: Manual is always written with the X value found on the device.
        int manualX = 30; // as found on the tested unit; PredatorSense never changes it

        void LoadManualX()
        {
            int mx = Settings.ReadInt("manual_x", -1);
            if (mx > 0) { manualX = mx; return; }
            int[] m = ec.GetLimits(3);
            if (m != null && m[1] > 0) manualX = m[1];
            Settings.WriteInt("manual_x", manualX);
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

        void UpdateBattery(bool known, bool ac, int dis, int chg, int rem, int full)
        {
            batteryKnown = known;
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
            if (p.Mode < 0 || p.Mode > 3) p.Mode = 2; // also the removed mode 4 (Quiet with custom limits) of 0.1.0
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

        // Called by the overlay: updates the profile in force, saves it, and applies it after a short pause.
        public void Update(Profile p)
        {
            Current = Sanitize(p.Clone());
            ProfileStore.Save(ActiveGame == null ? DefaultName : GameFile(ActiveGame), Current);
            RaiseChanged();
            applyTimer.Stop();
            applyTimer.Start();
        }

        // ---- own settings per game ----
        // Default is in force unless a running app has own settings (the "Own settings for ..." switch on the Quick
        // tab). An app is known by its process name. Its settings come into force when it is in front and stay
        // until it exits or another app with own settings comes to the front: following every change of the
        // foreground window would rewrite the EC and the power plan on each alt-tab.

        public string FrontApp { get; private set; }     // the app in front, which the switch is about; null on the desktop
        public bool FrontAppOwn { get; private set; }    // FrontApp has own settings switched on
        public string ActiveGame { get; private set; }   // the app whose settings are in force; null = Default
        public string ProfileName { get { return ActiveGame ?? "Default"; } }

        static readonly uint ownPid = (uint)Process.GetCurrentProcess().Id;
        static readonly HashSet<string> NotApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer", "TDPal", "ApplicationFrameHost", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost",
            "TextInputHost", "LockApp", "dwm", "csrss", "Idle", "System",
        };
        uint frontPid;

        static string GameFile(string app) { return "game-" + app; }
        static bool SameApp(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        static bool HasOwn(string app)
        {
            try { return ProfileStore.Exists(GameFile(app)) && ProfileStore.Load(GameFile(app)).Own; }
            catch { return false; }
        }

        static bool IsRunning(string app)
        {
            try
            {
                Process[] all = Process.GetProcessesByName(app);
                foreach (Process p in all) p.Dispose();
                return all.Length > 0;
            }
            catch { return true; } // cannot tell: keep its settings
        }

        // Looks at the foreground window and switches profile if needed. Runs on the 2 s tick (screen on) and when
        // the panel opens; the process is looked up only when the foreground window's process changed.
        public void TrackGame()
        {
            IntPtr h = Native.GetForegroundWindow();
            uint pid = 0;
            if (h != IntPtr.Zero) Native.GetWindowThreadProcessId(h, out pid);
            TrackGame(pid);
        }

        // pid: the process that owns the foreground window; 0 when there is none.
        void TrackGame(uint pid)
        {
            bool changed = false;
            if (pid != ownPid && pid != frontPid) // the panel itself can be in front ("Take focus"): the app behind it counts
            {
                frontPid = pid;
                string name = null;
                if (pid != 0)
                    try { using (Process p = Process.GetProcessById((int)pid)) name = p.ProcessName; }
                    catch { } // it just exited
                if (name != null && NotApps.Contains(name)) name = null;
                if (!SameApp(name, FrontApp)) { FrontApp = name; FrontAppOwn = name != null && HasOwn(name); changed = true; }
            }
            string want = ActiveGame;
            if (FrontApp != null && FrontAppOwn) want = FrontApp;
            else if (ActiveGame != null && !IsRunning(ActiveGame)) want = null;
            if (!SameApp(want, ActiveGame)) Activate(want);
            else if (changed) RaiseChanged();
        }

        void Activate(string app)
        {
            ActiveGame = app;
            Current = Sanitize(ProfileStore.Load(app == null ? DefaultName : GameFile(app)));
            AppLog.Write("profile: " + (app == null ? "Default" : app + " (own settings)"));
            applyTimer.Stop();
            RaiseChanged();
            ApplyAsync();
        }

        // The switch on the Quick tab, for the app in front. On: its settings start as a copy of Default, or are the
        // ones it had when the switch was last on. Off: it uses Default again and its settings are kept.
        public void SetOwnSettings(bool on)
        {
            string app = FrontApp;
            if (app == null || on == FrontAppOwn) return;
            string file = GameFile(app);
            Profile p = ProfileStore.Load(ProfileStore.Exists(file) ? file : DefaultName);
            p.Own = on;
            if (on || ProfileStore.Exists(file)) ProfileStore.Save(file, p);
            FrontAppOwn = on;
            AppLog.Write("own settings for " + app + " " + (on ? "on" : "off"));
            if (on) Activate(app);
            else if (SameApp(ActiveGame, app)) Activate(null);
            else RaiseChanged();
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
                        if (p.Mode == 3 && !ec.SetLimits(3, p.Pl1, manualX, Math.Max(p.Pl1, p.Pl2))) error = "TDP write failed";
                        if (!ec.SetMode((byte)p.Mode)) error = "mode write failed";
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
                    if (!(p.CpuBoost ? CpuBoost.TurnOn() : CpuBoost.TurnOff())) error = "CPU boost write failed";
                    LastError = error;
                    AppLog.Write("apply " + ModeName(p.Mode) + (p.Mode == 3 ? " " + p.Pl1 + "/" + manualX + "/" + Math.Max(p.Pl1, p.Pl2) + " W" : "") +
                        ", fans " + FanModeName(guard ? Fans.Auto : p.FanMode) + (p.CpuBoost ? "" : ", CPU boost off") +
                        (error != null ? " - " + error : "") + "; EC now " + DescribeEc());
                }
                catch (Exception ex) { LastError = ex.Message; AppLog.Write("apply failed: " + ex.Message); }
            }
        }

        string DescribeEc()
        {
            int m = ec.GetMode();
            int[] man = ec.GetLimits(3);
            return "mode " + m + ", Manual " + (man == null ? "?" : man[0] + "/" + man[1] + "/" + man[2]);
        }

        // Something outside the app (Acer's service; possibly standby) can change the mode or reset Manual's limits.
        // Every few seconds the EC is compared with the profile, and the profile is written again if they differ
        // (at most every 10 s). Each case is logged.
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
                        // The power plan: another program, or Windows switching plans, can bring turbo back.
                        if (!p.CpuBoost && !CpuBoost.IsOff())
                        {
                            AppLog.Write("power plan changed outside the app; turning CPU boost off again");
                            CpuBoost.TurnOff();
                        }
                        else if (p.CpuBoost && CpuBoost.IsModeDisabled()) CpuBoost.TurnOn(); // logs what it did
                        int m = ec.GetMode();
                        if (m < 0) return;
                        string diff = null;
                        if (m != p.Mode) diff = "mode " + m + " instead of " + p.Mode;
                        else if (p.Mode == 3)
                        {
                            int[] l = ec.GetLimits(3);
                            if (l == null) return;
                            int pl2 = Math.Max(p.Pl1, p.Pl2);
                            if (l[0] != p.Pl1 || l[1] != manualX || l[2] != pl2)
                                diff = "limits " + l[0] + "/" + l[1] + "/" + l[2] + " instead of " + p.Pl1 + "/" + manualX + "/" + pl2;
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
                RefreshLight();
                RefreshBack();
                if (gen != vibGeneration) return; // a newer change from the panel wins
                if (ok && (!PadOk || l != VibLeft || r != VibRight || m != MotorType))
                    AppLog.Write(PadOk ? "rumble changed outside TDPal: " + VibLeft + "/" + VibRight + " %, type " + MotorType + " -> " + l + "/" + r + " %, type " + m
                                       : "rumble " + l + "/" + r + " %, type " + m);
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
                AppLog.Write("rumble set " + l + "/" + r + " %, type " + m + (ok ? "" : " - write failed"));
                if (ok) { if (LastError == "vibration write failed") LastError = null; PadVibration.TestBuzz(); }
                else LastError = "vibration write failed";
                RaiseChanged();
            });
        }

        public void TestVibration() { ThreadPool.QueueUserWorkItem(delegate { PadVibration.TestBuzz(); }); }

        // ---- Stick lights (also in the controller's flash, the same for all games) ----
        // A change goes to the controller's RAM at once (the lights follow a slider drag), and is saved to flash
        // once the changes stop for a moment.
        public bool LightOk { get; private set; }
        public int LightBrightness { get; private set; }   // 0-100, 0 = off
        public int LightColor { get; private set; }        // 0xRRGGBB, or -1: an effect set in PredatorSense
        public int LightOnBrightness = 10;                 // what turning the lights back on restores
        int lightGeneration, lightWantB, lightWantRgb;
        long lightDone = -1;
        bool lightWriting, lightSave;
        readonly object lightGate = new object();
        System.Windows.Forms.Timer lightSaveTimer;

        // Worker thread, with the rumble read.
        void RefreshLight()
        {
            int gen = lightGeneration, b, rgb;
            bool ok;
            lock (vibGate) ok = pad.ReadLight(out b, out rgb);
            if (gen != lightGeneration || (lightSaveTimer != null && lightSaveTimer.Enabled)) return; // a newer change from the panel wins
            if (ok && (!LightOk || b != LightBrightness || rgb != LightColor))
                AppLog.Write((LightOk ? "stick lights changed outside TDPal: " : "stick lights ") + LightText(b, rgb));
            LightOk = ok;
            if (ok) { LightBrightness = b; LightColor = rgb; if (b > 0) LightOnBrightness = b; }
        }

        static string LightText(int b, int rgb) { return b + " %, " + (rgb < 0 ? "effect" : "#" + rgb.ToString("X6")); }

        public void SetLight(int brightness, int rgb)
        {
            if (!LightOk) return;
            LightBrightness = Clamp(brightness, 0, 100);
            if (rgb >= 0) LightColor = rgb & 0xFFFFFF; // else: brightness only (keeps an effect)
            if (LightBrightness > 0) LightOnBrightness = LightBrightness;
            lightGeneration++;
            RaiseChanged();
            if (lightSaveTimer == null)
            {
                lightSaveTimer = new System.Windows.Forms.Timer();
                lightSaveTimer.Interval = 1500;
                lightSaveTimer.Tick += delegate { lightSaveTimer.Stop(); WriteLight(true); };
            }
            lightSaveTimer.Stop();
            lightSaveTimer.Start();
            WriteLight(false);
        }

        // Latest value wins: one write at a time, and whatever was asked for meanwhile is written next.
        void WriteLight(bool save)
        {
            lock (lightGate)
            {
                lightWantB = LightBrightness; lightWantRgb = LightColor;
                if (save) { lightSave = true; lightDone = -1; }
                if (lightWriting) return;
                lightWriting = true;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                while (true)
                {
                    int b, rgb; bool sv;
                    lock (lightGate)
                    {
                        b = lightWantB; rgb = lightWantRgb; sv = lightSave;
                        long key = ((long)b << 32) | (uint)(rgb + 1);
                        if (key == lightDone && !sv) { lightWriting = false; return; }
                        lightDone = key; lightSave = false;
                    }
                    bool ok;
                    lock (vibGate) ok = pad.WriteLight(b, rgb, sv);
                    if (sv || !ok) AppLog.Write("stick lights set " + LightText(b, rgb) + (ok ? "" : " - write failed"));
                    if (ok) { if (LastError == "light write failed") LastError = null; }
                    else { LastError = "light write failed"; RaiseChanged(); }
                }
            });
        }

        // ---- Back buttons (in the controller's flash too, the same for all games) ----
        // Each acts as a gamepad button (held while held), plays PredatorSense's macro (PadVibration.BackMacro), or
        // does nothing (BackNone). -1: something this doesn't know, set in PredatorSense.
        public bool BackOk { get; private set; }
        public int BackM1 { get; private set; }
        public int BackM2 { get; private set; }
        int backGeneration;
        readonly object backGate = new object();
        bool backWriting, backPending;

        // Worker thread, with the rumble read.
        void RefreshBack()
        {
            int gen = backGeneration, m1, m2;
            bool ok;
            lock (vibGate) ok = pad.ReadBack(out m1, out m2);
            if (gen != backGeneration || backWriting) return; // a newer change from the panel wins
            if (ok && (!BackOk || m1 != BackM1 || m2 != BackM2))
                AppLog.Write((BackOk ? "back buttons changed outside TDPal: " : "back buttons ") + BackText(m1, m2));
            BackOk = ok;
            if (ok) { BackM1 = m1; BackM2 = m2; }
        }

        static string BackText(int m1, int m2) { return "M1 " + BackName(m1) + ", M2 " + BackName(m2); }
        static string BackName(int v) { return v == PadVibration.BackMacro ? "macro" : v == PadVibration.BackNone ? "nothing" : v < 0 ? "other" : "key " + (v & 0xFF) + (v >> 8 != 0 ? " with modifiers " + (v >> 8) : ""); }

        // which: 1 = M1, 2 = M2. Written and saved at once (a choice, not a drag); the latest choice wins.
        public void SetBack(int which, int value)
        {
            if (!BackOk) return;
            if (which == 1) BackM1 = value; else BackM2 = value;
            backGeneration++;
            RaiseChanged();
            lock (backGate)
            {
                backPending = true;
                if (backWriting) return;
                backWriting = true;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                while (true)
                {
                    int m1, m2;
                    lock (backGate)
                    {
                        if (!backPending) { backWriting = false; return; }
                        backPending = false;
                        m1 = BackM1; m2 = BackM2;
                    }
                    bool ok;
                    lock (vibGate) ok = pad.WriteBack(m1, m2);
                    AppLog.Write("back buttons set " + BackText(m1, m2) + (ok ? "" : " - write failed"));
                    if (ok) { if (LastError == "back button write failed") LastError = null; }
                    else LastError = "back button write failed";
                    RaiseChanged();
                }
            });
        }

        // ---- Controller presses kept away from the game while the panel is open ----
        // Shared: the game gets every press too. Focus: the panel takes the foreground, and games that ignore the
        // controller in the background stop reacting (all buttons keep working, but exclusive-fullscreen games
        // minimize). Block: PadCapture switches the controller out of XInput instead; the game keeps the
        // foreground and gets no gamepad input, but only d-pad, A and B reach the panel.
        public const int InputShared = 0, InputFocus = 1, InputBlock = 2; // in the panel: Game too, Take focus, Panel only
        public int GameInput { get; private set; }

        public void SetGameInput(int mode)
        {
            GameInput = Clamp(mode, InputShared, InputBlock);
            Settings.WriteInt("game_input", GameInput);
            RaiseChanged();
        }

        // The Predator button turns the screen on when it is off (OverlayForm.PredatorPressed).
        public bool WakeOnButton { get; private set; }

        public void SetWakeOnButton(bool on)
        {
            WakeOnButton = on;
            Settings.WriteBool("wake_on_button", on);
            AppLog.Write("wake the screen with the Predator button " + (on ? "on" : "off"));
            RaiseChanged();
        }

        // Opening the panel from another controller (PadWatcher): on or off, and the buttons to hold.
        public bool OpenFromOtherPad { get; private set; }
        public int OpenCombo { get; private set; }
        public int OpenComboInForce { get { return OpenFromOtherPad ? OpenCombo : PadWatcher.ComboOff; } }
        public Func<bool> OtherPadConnected = delegate { return false; }; // set by the panel, which owns the PadWatcher

        public void SetOpenFromOtherPad(bool on)
        {
            OpenFromOtherPad = on;
            Settings.WriteBool("open_other_pad", on);
            AppLog.Write("open from another controller " + (on ? "on" : "off"));
            RaiseChanged();
        }

        public void SetOpenCombo(int combo)
        {
            OpenCombo = Clamp(combo, PadWatcher.ComboViewMenu, PadWatcher.ComboSticks);
            Settings.WriteInt("open_combo", OpenCombo);
            AppLog.Write("open from another controller with " + (OpenCombo == PadWatcher.ComboViewMenu ? "View + Menu" : "L3 + R3"));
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

        // ---- Battery charge limit (kept by the firmware, not in the app's profile) ----
        readonly ChargeLimit chargeLimit = new ChargeLimit();
        readonly object chargeGate = new object();
        int chargeGeneration;
        bool chargeLogged;
        public bool ChargeLimitOk { get; private set; }
        public bool ChargeLimitOn { get; private set; }

        // Reads the device's current setting (e.g. after PredatorSense changed it). Runs off the UI thread.
        public void RefreshChargeLimit()
        {
            int gen = chargeGeneration;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool on, ok;
                lock (chargeGate) ok = chargeLimit.Read(out on);
                if (!chargeLogged) { chargeLogged = true; AppLog.Write("charge limit: " + (!ok ? "not available" : on ? "on (80 %)" : "off")); }
                if (gen != chargeGeneration) return; // a newer change from the panel wins
                bool changed = ok != ChargeLimitOk || on != ChargeLimitOn;
                ChargeLimitOk = ok; ChargeLimitOn = on;
                if (changed) RaiseChanged();
            });
        }

        // The panel shows the new state at once; the device is asked afterwards, and what it then reports is shown.
        public void SetChargeLimit(bool on)
        {
            if (!ChargeLimitOk) return;
            ChargeLimitOn = on;
            int gen = ++chargeGeneration;
            RaiseChanged();
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool now, read;
                int code;
                lock (chargeGate)
                {
                    code = chargeLimit.Set(on);
                    read = chargeLimit.Read(out now);
                }
                bool ok = read && now == on;
                AppLog.Write("charge limit " + (on ? "on" : "off") + (ok ? "" : " - not taken (return " + code + ", device reports " + (!read ? "nothing" : now ? "on" : "off") + ")"));
                if (gen != chargeGeneration) return;
                if (read) ChargeLimitOn = now;
                if (!ok) LastError = "charge limit write failed";
                else if (LastError == "charge limit write failed") LastError = null;
                RaiseChanged();
            });
        }

        // ---- Screen refresh rate (Windows' own display setting, not in the app's profile) ----
        readonly object displayGate = new object();
        int refreshGeneration;
        public int RefreshHz { get; private set; }
        // What the panel offers: 60 Hz and the screen's highest rate, plus the current rate if it is another one.
        public int[] RefreshChoices { get; private set; }

        static int[] Choices(int[] rates, int current)
        {
            var list = new List<int>();
            if (rates.Length > 0)
            {
                if (Array.IndexOf(rates, 60) >= 0) list.Add(60);
                int top = rates[rates.Length - 1];
                if (!list.Contains(top)) list.Add(top);
            }
            if (current > 0 && !list.Contains(current)) list.Add(current);
            list.Sort();
            return list.ToArray();
        }

        // Reads the rate and the choices again (changed in Windows' settings, or another screen was connected).
        // Listing the modes takes 0.1-0.3 s, so it runs off the UI thread.
        public void RefreshDisplayMode()
        {
            int gen = refreshGeneration;
            ThreadPool.QueueUserWorkItem(delegate
            {
                int[] rates = DisplayMode.Rates();
                int current = DisplayMode.Current();
                if (gen != refreshGeneration) return; // a newer change from the panel wins
                int[] choices = Choices(rates, current);
                bool changed = current != RefreshHz || string.Join(",", choices) != string.Join(",", RefreshChoices);
                RefreshHz = current; RefreshChoices = choices;
                if (changed) RaiseChanged();
            });
        }

        // The panel shows the new rate at once; Windows switches the screen afterwards (it goes black for a moment),
        // and what the screen then reports is shown.
        public void SetRefreshRate(int hz)
        {
            if (hz == RefreshHz) return;
            RefreshHz = hz;
            int gen = ++refreshGeneration;
            RaiseChanged();
            ThreadPool.QueueUserWorkItem(delegate
            {
                int code, now;
                lock (displayGate)
                {
                    if (gen != refreshGeneration) return; // switched again meanwhile: only the last choice is applied
                    code = DisplayMode.Set(hz);
                    now = DisplayMode.Current();
                }
                bool ok = code == 0 && now == hz;
                AppLog.Write("refresh rate " + hz + " Hz" + (ok ? "" : " - not taken (result " + code + ", screen reports " + now + " Hz)"));
                if (gen != refreshGeneration) return;
                if (now > 0) RefreshHz = now;
                if (!ok) LastError = "refresh rate change failed";
                else if (LastError == "refresh rate change failed") LastError = null;
                RaiseChanged();
            });
        }

        // ---- Brightness, sound and the touch keyboard (Windows' own settings, the same for all games) ----
        public Sound Sound { get; private set; }
        int brightness = -1;
        public int Brightness { get { return brightness; } private set { brightness = value; } } // 0-100; -1 = not available
        public bool BrightnessOk { get { return Brightness >= 0; } }
        int brightnessWanted = -1, brightnessSetAt;
        bool brightnessWriting;
        readonly object brightnessGate = new object();

        // Reads the brightness again (changed with Windows' slider meanwhile). Not right after a change from the
        // panel, which Windows may not report yet.
        public void RefreshBrightness()
        {
            if (Environment.TickCount - brightnessSetAt < 2000) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                int b = TDPal.Brightness.Read();
                if (Environment.TickCount - brightnessSetAt < 2000 || b == Brightness) return;
                Brightness = b;
                RaiseChanged();
            });
        }

        // The panel shows the new value at once. While a slider is dragged only the latest value is written: one
        // worker writes until it has caught up.
        public void SetBrightness(int pct)
        {
            if (!BrightnessOk) return;
            Brightness = pct;
            brightnessSetAt = Environment.TickCount;
            lock (brightnessGate)
            {
                brightnessWanted = pct;
                if (brightnessWriting) return;
                brightnessWriting = true;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                int done = -1;
                while (true)
                {
                    int want;
                    lock (brightnessGate)
                    {
                        want = brightnessWanted;
                        if (want == done) { brightnessWriting = false; return; }
                    }
                    if (!TDPal.Brightness.Set(want)) { AppLog.Write("brightness " + want + " % - not taken"); lock (brightnessGate) brightnessWriting = false; return; }
                    done = want;
                    brightnessSetAt = Environment.TickCount;
                }
            });
        }

        // Volume changes from the volume keys or other apps refresh an open panel; a closed one reads them on opening.
        void OnSoundChanged(object sender, EventArgs e) { if (PanelOpen) RaiseChanged(); }

        public void SetVolume(int pct) { Sound.SetVolume(pct); }
        public void SetMuted(bool on) { Sound.SetMuted(on); }
        public void SetMicMuted(bool on) { Sound.SetMicMuted(on); AppLog.Write("microphone " + (on ? "muted" : "on")); }

        // Moves to the next sound output in Windows' list.
        public void NextOutput()
        {
            var list = Sound.Outputs;
            if (list.Count < 2) return;
            int i = list.FindIndex(o => o.Id == Sound.OutputId);
            Sound.Output next = list[(i + 1) % list.Count];
            bool ok = Sound.SetOutput(next.Id);
            AppLog.Write("sound output " + next.Name + (ok ? "" : " - not taken"));
            if (!ok) LastError = "sound output change failed";
            else if (LastError == "sound output change failed") LastError = null;
            RaiseChanged();
        }

        public void ToggleKeyboard() { ThreadPool.QueueUserWorkItem(delegate { AppLog.Write(TouchKeyboard.Toggle()); }); }

        // "Disable PredatorSense" (on while this is false): Acer's central and lighting services and PredatorSense's
        // sign-in task (AcerService in Program.cs). True while the central service is not disabled.
        public bool PredatorSenseOn { get; private set; }
        public bool PredatorSenseSwitching { get; private set; }

        public void RefreshPredatorSenseState()
        {
            if (!PredatorSenseSwitching) PredatorSenseOn = !AcerService.IsDisabled();
        }

        // Starting/stopping the service can take several seconds, so it runs off the UI thread.
        public void SetPredatorSenseOn(bool enabled)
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
                    PredatorSenseOn = !AcerService.IsDisabled();
                    if (error != null) LastError = error;
                    RaiseChanged();
                }, null);
            });
        }

        // ---- "Start with Windows": the sign-in task (Startup in Program.cs) ----
        // Asking and changing both start a process, so they run off the UI thread; the panel shows the new state at
        // once and then what Windows reports.
        readonly object startupGate = new object();
        int startupGeneration;
        public bool StartWithWindows { get; private set; }

        public void RefreshStartup()
        {
            int gen = startupGeneration;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool on;
                lock (startupGate) on = Startup.IsEnabled();
                if (gen != startupGeneration || on == StartWithWindows) return;
                StartWithWindows = on;
                RaiseChanged();
            });
        }

        public void SetStartWithWindows(bool on)
        {
            StartWithWindows = on;
            int gen = ++startupGeneration;
            RaiseChanged();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                bool now;
                lock (startupGate)
                {
                    try { Startup.Set(on); } catch (Exception ex) { error = ex.Message; }
                    now = Startup.IsEnabled();
                }
                bool ok = error == null && now == on;
                AppLog.Write("start with Windows " + (on ? "on" : "off") + (ok ? "" : " - failed" + (error != null ? ": " + error : "")));
                if (gen != startupGeneration) return;
                StartWithWindows = now;
                if (!ok) LastError = "start with Windows change failed";
                else if (LastError == "start with Windows change failed") LastError = null;
                RaiseChanged();
            });
        }

        // The 2 s tick does only what someone needs. Sensors are read while the panel is open (its status header)
        // or the fans are on Custom (fan guard, which has to stay quick); otherwise only the EC drift check runs,
        // every ~6 s. With the screen off and no custom fans that drops to one drift check a minute.
        public bool PanelOpen { get; private set; }
        bool screenOff;
        int offTick;

        public void SetPanelOpen(bool open)
        {
            if (open == PanelOpen) return;
            PanelOpen = open;
            if (!open) return;
            sensors.PackageWatts();                               // start a fresh measuring window
            deviceWattsFast = deviceWattsSlow = double.NaN;       // the averages are from the last time it was open
            guardTimer.Stop(); guardTimer.Interval = 300; guardTimer.Start(); // first values soon, then every 2 s
        }

        public void SetScreenOff(bool off)
        {
            if (screenOff && !off) verifyTick = 2; // check the EC on the first tick after the screen comes back
            screenOff = off;
        }

        void CheckGuard()
        {
            if (guardTimer.Interval != 2000) guardTimer.Interval = 2000;
            bool guarding = Current.FanMode == Fans.Custom;
            if (screenOff && !guarding)
            {
                // Screen off: only the drift check, once a minute. Not zero, so a missed "screen on" notice
                // cannot leave the app idle for good.
                if (++offTick % 30 == 0 && !applyTimer.Enabled) VerifyAsync();
                return;
            }
            TrackGame();
            if (!(PanelOpen || guarding)) { AfterSensors(); return; }
            // The reads are WMI calls that take tens of milliseconds, so they run off the UI thread (the panel
            // would stutter every 2 s while scrolling); the values and the fan guard follow when they are in.
            if (Interlocked.Exchange(ref readingSensors, 1) == 1) return; // the last read is still running
            SynchronizationContext ui = SynchronizationContext.Current;
            ThreadPool.QueueUserWorkItem(delegate
            {
                double watts = double.NaN;
                int t = -1, rpm1 = -1, rpm2 = -1, dis = 0, chg = 0, rem = 0, full = 0;
                bool known = false, ac = false;
                try
                {
                    watts = sensors.PackageWatts();
                    t = fans.ReadSensor(0x01);
                    rpm1 = fans.ReadSensor(0x04);
                    rpm2 = fans.ReadSensor(0x08);
                    known = sensors.ReadBattery(out ac, out dis, out chg, out rem, out full);
                }
                catch { }
                SendOrPostCallback done = delegate
                {
                    Interlocked.Exchange(ref readingSensors, 0);
                    if (disposed) return;
                    lastWatts = watts;
                    lastTemp = t > 0 && t < 130 ? t : double.NaN;
                    lastRpm1 = rpm1; lastRpm2 = rpm2;
                    UpdateBattery(known, ac, dis, chg, rem, full);
                    AfterSensors();
                };
                try { if (ui != null) ui.Post(done, null); else done(null); }
                catch { Interlocked.Exchange(ref readingSensors, 0); } // the message loop is gone: the app is exiting
            });
        }

        int readingSensors;
        bool disposed;

        // Fan guard, drift check and the panel's refresh, with the values CheckGuard just read (if it read any).
        void AfterSensors()
        {
            bool guarding = Current.FanMode == Fans.Custom;
            bool wasActive = FanGuardActive;
            if (!guarding) FanGuardActive = false;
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
            if (PanelOpen || wasActive != FanGuardActive) RaiseChanged();
        }

        // On exit: fans back to Auto so nothing is left at a custom (possibly 0 %) speed, the driver's FPS cap
        // back to what it was before the app first ran, and CPU boost back on (neither has a switch in Windows'
        // own settings). The power mode stays as it is.
        public void Dispose()
        {
            applyTimer.Stop(); guardTimer.Stop();
            disposed = true;
            AppLog.Write("exit");
            lock (applyGate)
            {
                try { if (FansOk) fans.SetMode(Fans.Auto); } catch { }
                try { frameLimit.RestoreOriginal(); } catch { }
                try { CpuBoost.Restore(); } catch { }
            }
            if (vibTimer != null && vibTimer.Enabled) { vibTimer.Stop(); lock (vibGate) pad.Write(VibLeft, VibRight, MotorType); } // pending change
            if (lightSaveTimer != null && lightSaveTimer.Enabled) { lightSaveTimer.Stop(); lock (vibGate) pad.WriteLight(LightBrightness, LightColor, true); }
            pad.Dispose();
            if (Sound != null) Sound.Dispose();
            frameLimit.Dispose();
            ec.Dispose();
        }

        // The same reset as Dispose, without a running instance: used by "--cleanup" (uninstall), which also covers
        // an instance that was killed instead of exited. Each part is skipped if its device or saved value is missing.
        public static void RestoreHardwareDefaults()
        {
            try { var f = new Fans(); if (f.Available) f.SetMode(Fans.Auto); } catch { }
            try { using (var fl = new FrameLimit()) fl.RestoreOriginal(); } catch { }
            try { CpuBoost.Restore(); } catch { }
        }
    }
}
