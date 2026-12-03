using System;
using System.Collections.Generic;

namespace TDPal
{
    // The panel's content as data. Every setting is one of six row types (plus section headers, notes and divider
    // lines); the form lays them out and handles input the same way for all of them, so a new setting is a new
    // description here.
    internal enum RowType { Section, Slider, Segment, Toggle, Action, Info, Note, Divider }
    internal enum Level { Normal, Accent, Ok, Warn, Error }

    internal sealed class Row
    {
        public RowType Type;
        public string Id;                 // stable within its tab: keeps focus across rebuilds
        public string Label = "";
        public Func<string> Sub;          // slider: grey text; toggle: red error text in place of On / Off; stacked segment: describes the selection
        public Func<Level> SubLevel;
        public Func<bool> Enabled;        // null = enabled. Disabled rows are greyed and skipped.
        public Func<bool> Warn;           // amber state (fan guard, value pushed by another setting)
        public bool LockedWhenWarn;       // left/right does nothing while Warn is true
        public Action A;                  // the row's A action (footer shows AName)
        public Func<string> AName;

        // Section header: right-hand scope tag or inline warning.
        public Func<string> Scope;
        public Func<Level> ScopeLevel;

        // Slider
        public int Min, Max, Step;
        public Func<int> Get;
        public Action<int> Set;
        public string Unit = "";
        public bool OffEnd;               // one stop past Max means Off (Get returns 0 for Off)
        public Func<int> Floor;           // tick on the track; the thumb stops there
        public bool Prominent;            // 56 high, 8 px track, label over sub
        public Func<string> ErrorText;    // non-null: no thumb, red value text (e.g. "Unavailable")

        // Segmented choice
        public string[] Options;
        public Func<int> Selected;
        public Action<int> Select;
        public bool Stacked;              // 72 high, label line above the bar (4 to 6 options)

        // Toggle
        public Func<bool> On;
        public Func<bool> Busy;
        public Func<string> BusyText;
        public Action<bool> SetOn;

        // Action button caption / info value
        public string Button = "";
        public Func<string> Value;
        public Func<Level> ValueLevel;

        // Layout (set by the form)
        public float Y, H;

        public bool IsEnabled { get { return Enabled == null || Enabled(); } }
        public bool IsWarn { get { return Warn != null && Warn(); } }
        public bool Focusable
        {
            get { return (Type == RowType.Slider || Type == RowType.Segment || Type == RowType.Toggle || Type == RowType.Action) && IsEnabled; }
        }
        public bool Locked { get { return LockedWhenWarn && IsWarn; } }
        public bool HasValue { get { return Type == RowType.Slider || Type == RowType.Segment || Type == RowType.Toggle; } }

        public int NaturalHeight
        {
            get
            {
                switch (Type)
                {
                    case RowType.Section: return 28;
                    case RowType.Info: return 32;
                    case RowType.Note: return 24;
                    case RowType.Divider: return 13;
                    case RowType.Slider: return Prominent ? 56 : 44;
                    case RowType.Segment: return Stacked ? 72 : 44;
                    default: return 44;
                }
            }
        }
    }

    internal sealed class Tab
    {
        public string Name;
        public bool PerGame;  // dot before the name: follows the game profile (grey while that is Default)
        public readonly List<Row> Rows = new List<Row>();
        public Tab(string name, bool perGame) { Name = name; PerGame = perGame; }
    }

    internal sealed class PanelModel
    {
        static readonly int[] ModeValues = { 2, 0, 1, 3 };
        static readonly string[] ModeLabels = { "Quiet", "Balanced", "Turbo", "Manual" };
        static readonly string[] ModeHints = { "Quietest preset", "Preset", "Fastest preset", "Your power limits" };
        static readonly int[] FanValues = { Fans.Auto, Fans.Max, Fans.Custom };
        static readonly string[] FanLabels = { "Auto", "Max", "Custom" };

        readonly AppCore core;
        int lastFpsCap;               // what A on the FPS cap restores
        int pl2FlashUntil;            // Boost power shows amber after Sustained pushed it up

        public PanelModel(AppCore core) { this.core = core; }

        public string ProfileName { get { return "Default"; } }  // per-game profiles come later

        Profile P { get { return core.Current; } }

        void Update(Action<Profile> change)
        {
            Profile p = core.Current.Clone();
            change(p);
            core.Update(p);
        }

        public List<Tab> Build()
        {
            var tabs = new List<Tab>();
            bool custom = AppCore.HasCustomLimits(P.Mode);

            var quick = new Tab("Quick", false);
            quick.Rows.Add(Section("This game", ScopeProfile));
            quick.Rows.Add(ModeRow("q.mode"));
            if (custom) { quick.Rows.Add(Pl1Row("q.pl1")); quick.Rows.Add(Pl2Row("q.pl2")); }
            quick.Rows.Add(Divider()); // power above, frame rate below
            quick.Rows.Add(FpsRow("q.fps"));
            if (!core.EcOk && !core.FrameLimitOk)
                quick.Rows.Add(Note("Nothing on Quick works without the EC. LB / RB still reach the other tabs.", Level.Error));
            tabs.Add(quick);

            var power = new Tab("Power", true);
            power.Rows.Add(Section("Performance", ScopeProfile));
            power.Rows.Add(ModeRow("p.mode"));
            if (custom)
            {
                power.Rows.Add(Pl1Row("p.pl1"));
                power.Rows.Add(Pl2Row("p.pl2"));
            }
            power.Rows.Add(new Row
            {
                Type = RowType.Toggle, Id = "p.boost", Label = "CPU boost",
                On = delegate { return P.CpuBoost; },
                SetOn = delegate(bool v) { if (v != P.CpuBoost) Update(p => p.CpuBoost = v); },
            });
            power.Rows.Add(Section("Cooling", delegate
            {
                return !core.FansOk ? "Fan control unavailable" : core.FanGuardActive ? "Fan guard on" : null;
            }, delegate { return core.FanGuardActive || !core.FansOk ? Level.Warn : Level.Normal; }));
            power.Rows.Add(FansRow());
            bool guard = core.FanGuardActive;
            if (P.FanMode == Fans.Custom && !guard)
            {
                power.Rows.Add(PercentRow("p.fan1", "Fan 1", delegate { return P.Fan1; }, delegate(int v) { Update(p => p.Fan1 = v); }, FansEnabled));
                power.Rows.Add(PercentRow("p.fan2", "Fan 2", delegate { return P.Fan2; }, delegate(int v) { Update(p => p.Fan2 = v); }, FansEnabled));
            }
            if (guard) power.Rows.Add(Note("Locked to Auto while the guard is on.", Level.Warn));
            else if (P.Mode == 3 && P.FanMode == Fans.Custom) power.Rows.Add(Note("In Manual the fans run above ~42 °C", Level.Normal));
            tabs.Add(power);

            var display = new Tab("Display", true);
            display.Rows.Add(Section("Frame rate", delegate { return core.FrameLimitOk ? "Saved to " + ProfileName : "FPS cap unavailable"; },
                delegate { return core.FrameLimitOk ? Level.Normal : Level.Warn; }));
            display.Rows.Add(FpsRow("d.fps"));
            display.Rows.Add(Note("Intel driver cap. Works in DirectX 9 and 11 games only. Slide fully right for Off.", Level.Normal));
            display.Rows.Add(new Row
            {
                Type = RowType.Toggle, Id = "d.counter", Label = "Show FPS counter in game",
                On = delegate { return core.ShowFpsCounter; },
                SetOn = delegate(bool v) { if (v != core.ShowFpsCounter) core.SetShowFpsCounter(v); },
            });
            tabs.Add(display);

            if (core.PadOk)
            {
                var rumble = new Tab("Rumble", false);
                rumble.Rows.Add(Section("Intensity", AllGames));
                rumble.Rows.Add(MotorRow("r.left", "Left grip", true));
                rumble.Rows.Add(MotorRow("r.right", "Right grip", false));
                rumble.Rows.Add(Note("The controller buzzes briefly after each change. A repeats the test.", Level.Normal));
                rumble.Rows.Add(Section("Feel", null));
                rumble.Rows.Add(new Row
                {
                    Type = RowType.Segment, Id = "r.type", Label = "Vibration type", Stacked = true,
                    Sub = delegate { return "General is the default"; },
                    Options = PadVibration.MotorTypeNames,
                    Selected = delegate { return core.MotorType; },
                    Select = delegate(int i) { if (i != core.MotorType) core.SetVibration(core.VibLeft, core.VibRight, i); },
                    A = core.TestVibration, AName = delegate { return "Test buzz"; },
                });
                tabs.Add(rumble);
            }

            var system = new Tab("System", false);
            system.Rows.Add(Section("Predator button", AllGames));
            system.Rows.Add(new Row
            {
                Type = RowType.Toggle, Id = "s.ps", Label = "PredatorSense on Predator button",
                On = delegate { return core.PredatorSenseOnButton; },
                Busy = delegate { return core.PredatorSenseSwitching; },
                BusyText = delegate { return core.PredatorSenseOnButton ? "Stopping…" : "Starting…"; },
                SetOn = delegate(bool v) { if (v != core.PredatorSenseOnButton && !core.PredatorSenseSwitching) core.SetPredatorSenseOnButton(v); },
                Sub = delegate { return SwitchFailed ? "Failed · A retries" : null; },
                SubLevel = delegate { return Level.Error; },
            });
            system.Rows.Add(Note("Starts or stops a Windows service. Takes a few seconds.", Level.Normal));
            if (core.ChargeLimitOk)
            {
                system.Rows.Add(Section("Battery", AllGames));
                system.Rows.Add(new Row
                {
                    Type = RowType.Toggle, Id = "s.charge", Label = "Limit charge to 80%",
                    On = delegate { return core.ChargeLimitOn; },
                    SetOn = delegate(bool v) { if (v != core.ChargeLimitOn) core.SetChargeLimit(v); },
                });
            }
            system.Rows.Add(Section("Controller", AllGames));
            system.Rows.Add(new Row
            {
                Type = RowType.Segment, Id = "s.input", Label = "Game input while open", Stacked = true,
                Options = core.PadOk ? new[] { "Shared", "Focus", "Block" } : new[] { "Shared", "Focus" },
                Selected = delegate { return Math.Min(core.GameInput, core.PadOk ? 2 : 1); },
                Select = delegate(int i) { if (i != core.GameInput) core.SetGameInput(i); },
            });
            int input = Math.Min(core.GameInput, core.PadOk ? 2 : 1);
            system.Rows.Add(Note(
                input == AppCore.InputShared ? "The game gets every press too." :
                input == AppCore.InputFocus ? "The panel takes focus, so most games ignore the controller. Fullscreen games minimize; a few keep reading it." :
                "The game gets no controller input and stays on screen. Only the d-pad, A and B work here: go up to the tabs, then left / right.", Level.Normal));
            system.Rows.Add(Section("Device", null));
            system.Rows.Add(Info("Embedded controller", delegate { return core.EcOk; }, "Connected", "Not found", Level.Error));
            system.Rows.Add(Info("Fan control", delegate { return core.FansOk; }, "Available", "Unavailable", Level.Warn));
            system.Rows.Add(Info("FPS cap (Intel driver)", delegate { return core.FrameLimitOk; }, "Available", "Unavailable", Level.Warn));
            system.Rows.Add(Info("Controller", delegate { return core.PadOk; }, "Connected", "Not found", Level.Warn));
            tabs.Add(system);
            return tabs;
        }

        bool SwitchFailed { get { return core.LastError != null && core.LastError.StartsWith("PredatorSense switch failed"); } }

        // ---- scope tags ----
        string ScopeProfile() { return "Saved to " + ProfileName; }
        static string AllGames() { return "All games"; }

        // ---- row builders ----
        static Row Section(string label, Func<string> scope, Func<Level> level = null)
        {
            return new Row { Type = RowType.Section, Label = label, Scope = scope, ScopeLevel = level };
        }

        static Row Note(string text, Level level)
        {
            return new Row { Type = RowType.Note, Label = text, ValueLevel = delegate { return level; } };
        }

        static Row Divider() { return new Row { Type = RowType.Divider }; }

        static Row Info(string label, Func<bool> ok, string good, string bad, Level badLevel)
        {
            return new Row
            {
                Type = RowType.Info, Label = label,
                Value = delegate { return ok() ? good : bad; },
                ValueLevel = delegate { return ok() ? Level.Ok : badLevel; },
            };
        }

        bool EcEnabled() { return core.EcOk; }
        bool FansEnabled() { return core.FansOk; }

        Row ModeRow(string id)
        {
            return new Row
            {
                Type = RowType.Segment, Id = id, Label = "Mode", Stacked = true, Enabled = EcEnabled,
                Options = ModeLabels,
                Selected = delegate { return Math.Max(0, Array.IndexOf(ModeValues, P.Mode)); },
                Select = delegate(int i) { if (ModeValues[i] != P.Mode) Update(p => p.Mode = ModeValues[i]); },
                Sub = delegate { return ModeHints[Math.Max(0, Array.IndexOf(ModeValues, P.Mode))]; },
            };
        }

        Row FansRow()
        {
            return new Row
            {
                Type = RowType.Segment, Id = "p.fans", Label = "Fans", Enabled = FansEnabled,
                Options = FanLabels,
                Selected = delegate { return core.FanGuardActive ? 0 : Math.Max(0, Array.IndexOf(FanValues, P.FanMode)); },
                Select = delegate(int i) { if (FanValues[i] != P.FanMode) Update(p => p.FanMode = FanValues[i]); },
                Warn = delegate { return core.FanGuardActive; }, LockedWhenWarn = true,
            };
        }

        Row Pl1Row(string id)
        {
            return new Row
            {
                Type = RowType.Slider, Id = id, Label = "Sustained power", Unit = " W", Enabled = EcEnabled,
                Min = core.MinPl1, Max = core.MaxPl1, Step = 1,
                Get = delegate { return P.Pl1; },
                Set = delegate(int v)
                {
                    v = Clamp(v, core.MinPl1, core.MaxPl1);
                    if (v == P.Pl1) return;
                    bool push = P.Pl2 < v;
                    Update(p => { p.Pl1 = v; if (p.Pl2 < v) p.Pl2 = v; });
                    if (push) pl2FlashUntil = Environment.TickCount + 1000;
                },
            };
        }

        Row Pl2Row(string id)
        {
            return new Row
            {
                Type = RowType.Slider, Id = id, Label = "Boost power", Unit = " W", Enabled = EcEnabled,
                Min = core.MinPl1, Max = core.MaxPl2, Step = 1,
                Get = delegate { return P.Pl2; },
                Floor = delegate { return P.Pl1; },
                Set = delegate(int v)
                {
                    v = Clamp(v, Math.Max(core.MinPl1, P.Pl1), core.MaxPl2);
                    if (v != P.Pl2) Update(p => p.Pl2 = v);
                },
                Warn = delegate { return Environment.TickCount - pl2FlashUntil < 0; },
            };
        }

        // What A turns the cap on to while it is Off: the last cap used since start, else 60 fps.
        // A always does something on this row, so the footer always shows its hint.
        int CapForA() { return lastFpsCap != 0 ? lastFpsCap : Clamp(60, AppCore.MinFps, core.MaxFps); }

        Row FpsRow(string id)
        {
            return new Row
            {
                Type = RowType.Slider, Id = id, Label = "FPS cap", OffEnd = true,
                Enabled = delegate { return core.FrameLimitOk; },
                ErrorText = delegate { return core.FrameLimitOk ? null : "Unavailable"; },
                Min = AppCore.MinFps, Max = core.MaxFps, Step = AppCore.FpsStep,
                Get = delegate { return P.FpsCap; },
                Set = delegate(int v)
                {
                    int cap = v > core.MaxFps ? 0 : Clamp(v, AppCore.MinFps, core.MaxFps);
                    if (cap != P.FpsCap) Update(p => p.FpsCap = cap);
                },
                A = delegate
                {
                    if (P.FpsCap != 0) { lastFpsCap = P.FpsCap; Update(p => p.FpsCap = 0); }
                    else { int c = CapForA(); Update(p => p.FpsCap = c); }
                },
                AName = delegate { return P.FpsCap != 0 ? "Cap off" : "Cap " + CapForA(); },
            };
        }

        Row PercentRow(string id, string label, Func<int> get, Action<int> set, Func<bool> enabled)
        {
            return new Row
            {
                Type = RowType.Slider, Id = id, Label = label, Unit = "%", Enabled = enabled,
                Min = 0, Max = 100, Step = 5, Get = get,
                Set = delegate(int v) { v = Clamp(v, 0, 100); if (v != get()) set(v); },
            };
        }

        // The controller only calls its two motors left and right; whether they differ in strength is not known.
        Row MotorRow(string id, string label, bool left)
        {
            Row r = PercentRow(id, label,
                delegate { return left ? core.VibLeft : core.VibRight; },
                delegate(int v) { core.SetVibration(left ? v : core.VibLeft, left ? core.VibRight : v, core.MotorType); },
                null);
            r.Prominent = true;
            r.A = core.TestVibration;
            r.AName = delegate { return "Test buzz"; };
            return r;
        }

        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }
    }
}
