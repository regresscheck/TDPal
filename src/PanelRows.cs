using System;
using System.Collections.Generic;

namespace TDPal
{
    // The panel's content as data. Every setting is one of six row types (plus section headers, notes and divider
    // lines); the form lays them out and handles input the same way for all of them, so a new setting is a new
    // description here.
    internal enum RowType { Section, Slider, Segment, Toggle, Action, Info, Note, Divider, Buttons, Choice }

    // One button of a Buttons row: icon over nothing, icon and short text side by side. Left/right picks one, A presses it.
    internal sealed class Pill
    {
        public Func<char> Icon;           // a Segoe Fluent Icons glyph
        public Func<string> Text;
        public Action Press;
        public Func<string> AName;        // footer text for A
        public Func<bool> Enabled;        // null = enabled
        public Func<bool> Alert;          // red look (e.g. microphone muted)
        public bool ClosesPanel;          // the panel closes after the press (e.g. the keyboard needs the game in view)
        public bool IsEnabled { get { return Enabled == null || Enabled(); } }
    }
    internal enum Level { Normal, Accent, Ok, Warn, Error }

    // A Choice row's picker: one page per tab, each with groups of options laid out Columns a line.
    internal sealed class PickPage
    {
        public string Name;
        public int Columns = 4;
        public string[] Mods;             // "Hold with" switches above the groups (e.g. Ctrl), or null
        public int[] ModBits;             // each switch's bit; the value carries them << 8
        public readonly List<PickGroup> Groups = new List<PickGroup>();
    }

    internal sealed class PickGroup
    {
        public string Name;               // heading; empty: none
        public string Summary;            // a folding group's row: what is inside
        public bool Folds;                // shown as one row that opens to its options (one open at a time)
        public string[] Labels;
        public int[] Values;
    }

    internal sealed class Row
    {
        public RowType Type;
        public string Id;                 // stable within its tab: keeps focus across rebuilds
        public string Label = "";               // note: {A} draws that button as a key cap
        public Func<string> Sub;          // slider: grey text; toggle: red error text in place of On / Off; stacked segment: describes the selection
        public string Hint;               // toggle: grey description under the label (56 high); the same whether on or off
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
        public int PadStep;               // controller step if not Step (drag moves by Step); values snap to it
        public Func<bool> Muted;          // grey fill and "Muted" as the value, thumb still movable
        public Func<int, string> Format;  // value text for a slider position (else the number and Unit)
        public Func<int[]> Gradient;      // track drawn as these colours (0xRRGGBB) spread evenly, no fill (e.g. hue)

        // Icon before the label (slider), a Segoe Fluent Icons glyph; IconTap: tapping it does this (e.g. mute)
        public Func<char> Icon;
        public Action IconTap;

        // Buttons row
        public Pill[] Pills;

        // Segmented choice
        public string[] Options;
        public Func<int> Selected;
        public Action<int> Select;
        public bool Stacked;              // 72 high, label line above the bar (4 to 6 options)

        // Choice: the row shows Value() and A opens a picker over the tabs and the list: PickPages as tabs, each a
        // grid of groups. PickGet / PickSet hold the value: an option's number, plus a page's modifier bits << 8.
        public List<PickPage> PickPages;
        public Func<int> PickGet;
        public Action<int> PickSet;
        public string PickTitle;          // above the picker, followed by Value()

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
            get { return (Type == RowType.Slider || Type == RowType.Segment || Type == RowType.Toggle || Type == RowType.Action || Type == RowType.Buttons || Type == RowType.Choice) && IsEnabled; }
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
                    case RowType.Toggle: return Hint != null ? 56 : 44;
                    case RowType.Buttons: return 52;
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
        static readonly int[] FanValues = { Fans.Auto, Fans.Max, Fans.Custom };
        static readonly string[] FanLabels = { "Auto", "Max", "Custom" };

        readonly AppCore core;
        int lastFpsCap;               // what A on the FPS cap restores
        int pl2FlashUntil;            // Boost power shows amber after Sustained pushed it up

        public PanelModel(AppCore core) { this.core = core; }

        // "Default", or the app whose own settings are in force, cut to fit a section header ("Saved to ...").
        public string ProfileName { get { return Short(core.ProfileName); } }
        public bool GameActive { get { return core.ActiveGame != null; } }

        static string Short(string name) { return name.Length <= 28 ? name : name.Substring(0, 27) + "…"; }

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

            var quick = new Tab("Quick", true);
            quick.Rows.Add(Section("Screen and sound", AllGames));
            if (core.BrightnessOk) quick.Rows.Add(BrightnessRow());
            if (core.Sound.OutputOk) quick.Rows.Add(VolumeRow());
            quick.Rows.Add(QuickButtons());
            quick.Rows.Add(Section("Performance", ScopeProfile, ProfileLevel));
            quick.Rows.Add(ModeRow("q.mode"));
            if (custom) { quick.Rows.Add(Pl1Row("q.pl1")); quick.Rows.Add(Pl2Row("q.pl2")); }
            quick.Rows.Add(Divider()); // power above, frame rate below
            quick.Rows.Add(FpsRow("q.fps"));
            if (!core.EcOk && !core.FrameLimitOk)
                quick.Rows.Add(Note("Nothing here works without the EC, {LB} {RB} still reach the other tabs", Level.Error));
            tabs.Add(quick);

            var power = new Tab("Power", true);
            power.Rows.Add(Section("Performance", ScopeProfile, ProfileLevel));
            power.Rows.Add(ModeRow("p.mode"));
            if (custom)
            {
                power.Rows.Add(Pl1Row("p.pl1"));
                power.Rows.Add(Pl2Row("p.pl2"));
            }
            power.Rows.Add(new Row
            {
                Type = RowType.Toggle, Id = "p.boost", Label = "CPU boost",
                Hint = "Short bursts of extra CPU speed, uses more power",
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
            if (!guard && P.Mode == 3 && P.FanMode == Fans.Custom) power.Rows.Add(Note("In Manual mode the fans start at about 42 °C anyway", Level.Normal));
            tabs.Add(power);

            var display = new Tab("Display", true);
            display.Rows.Add(Section("Frame rate", delegate { return core.FrameLimitOk ? "Saved to " + ProfileName : "FPS cap unavailable"; },
                delegate { return core.FrameLimitOk ? ProfileLevel() : Level.Warn; }));
            display.Rows.Add(FpsRow("d.fps"));
            display.Rows.Add(Note("Works in DirectX 9 and 11 games only", Level.Normal));
            display.Rows.Add(Section("Screen", AllGames)); // the counter is the same for every game, so it sits here
            display.Rows.Add(new Row
            {
                Type = RowType.Toggle, Id = "d.counter", Label = "Show FPS counter in game",
                On = delegate { return core.ShowFpsCounter; },
                SetOn = delegate(bool v) { if (v != core.ShowFpsCounter) core.SetShowFpsCounter(v); },
            });
            if (core.RefreshChoices.Length > 1)
            {
                int[] hz = core.RefreshChoices;
                display.Rows.Add(new Row
                {
                    Type = RowType.Segment, Id = "d.hz", Label = "Refresh rate",
                    Options = Array.ConvertAll(hz, x => x + " Hz"),
                    Selected = delegate { return Array.IndexOf(hz, core.RefreshHz); },
                    Select = delegate(int i) { if (hz[i] != core.RefreshHz) core.SetRefreshRate(hz[i]); },
                });
            }
            tabs.Add(display);

            if (core.PadOk)
            {
                var rumble = new Tab("Controller", false);
                rumble.Rows.Add(Section("Rumble", AllGames));
                rumble.Rows.Add(MotorRow("r.left", "Left grip", true));
                rumble.Rows.Add(MotorRow("r.right", "Right grip", false));
                rumble.Rows.Add(new Row
                {
                    Type = RowType.Segment, Id = "r.type", Label = "Vibration type", Stacked = true,
                    Sub = delegate { return "General is the default"; },
                    Options = PadVibration.MotorTypeNames,
                    Selected = delegate { return core.MotorType; },
                    Select = delegate(int i) { if (i != core.MotorType) core.SetVibration(core.VibLeft, core.VibRight, i); },
                    A = core.TestVibration, AName = delegate { return "Test buzz"; },
                });
                if (core.LightOk)
                {
                    rumble.Rows.Add(Section("Stick lights", AllGames));
                    rumble.Rows.Add(new Row
                    {
                        Type = RowType.Slider, Id = "l.bright", Label = "Brightness",
                        Min = 0, Max = LightLevels.Length - 1, Step = 1,
                        Get = delegate { return LightIndex(core.LightBrightness); },
                        Set = delegate(int i) { core.SetLight(LightLevels[Clamp(i, 0, LightLevels.Length - 1)], -1); },
                        Format = delegate(int i) { int v = LightLevels[Clamp(i, 0, LightLevels.Length - 1)]; return v == 0 ? "Off" : v + "%"; },
                        A = delegate { core.SetLight(core.LightBrightness > 0 ? 0 : core.LightOnBrightness, -1); },
                        AName = delegate { return core.LightBrightness > 0 ? "Turn off" : "Turn on"; },
                    });
                    rumble.Rows.Add(new Row
                    {
                        Type = RowType.Slider, Id = "l.hue", Label = "Hue", Min = 0, Max = 359, Step = 1, PadStep = 10,
                        Get = delegate { int h, s; LightHsv(out h, out s); return h; },
                        Set = delegate(int h) { int oh, s; LightHsv(out oh, out s); SetLightHsv(h, s == 0 ? 100 : s); }, // no colour to turn while white
                        Format = delegate(int h) { return h + "°"; },
                        Gradient = delegate { return HueStops; },
                    });
                    rumble.Rows.Add(new Row
                    {
                        Type = RowType.Slider, Id = "l.sat", Label = "Saturation", Min = 0, Max = 100, Step = 1, PadStep = 5, Unit = "%",
                        Get = delegate { int h, s; LightHsv(out h, out s); return s; },
                        Set = delegate(int s) { int h, os; LightHsv(out h, out os); SetLightHsv(h, s); },
                        Gradient = delegate { int h, s; LightHsv(out h, out s); return new[] { 0xFFFFFF, FromHsv(h, 100) }; },
                    });
                }
                if (core.BackOk)
                {
                    rumble.Rows.Add(Section("Back buttons", AllGames));
                    rumble.Rows.Add(BackRow("b.m1", "M1 (right)", 1)); // sides as the player holds the Atlas
                    rumble.Rows.Add(BackRow("b.m2", "M2 (left)", 2));
                }
                tabs.Add(rumble);
            }

            var system = new Tab("System", false);
            system.Rows.Add(Section("General", null));
            system.Rows.Add(new Row
            {
                Type = RowType.Toggle, Id = "s.startup", Label = "Start with Windows",
                On = delegate { return core.StartWithWindows; },
                SetOn = delegate(bool v) { if (v != core.StartWithWindows) core.SetStartWithWindows(v); },
            });
            system.Rows.Add(new Row
            {
                Type = RowType.Toggle, Id = "s.ps", Label = "Disable PredatorSense",
                Hint = "It won't start with Windows or open on the Predator button",
                On = delegate { return !core.PredatorSenseOn; },
                Busy = delegate { return core.PredatorSenseSwitching; },
                BusyText = delegate { return core.PredatorSenseOn ? "Stopping…" : "Starting…"; },
                SetOn = delegate(bool v) { if (v == core.PredatorSenseOn && !core.PredatorSenseSwitching) core.SetPredatorSenseOn(!v); },
                Sub = delegate { return SwitchFailed ? "Failed, try again" : null; },
                SubLevel = delegate { return Level.Error; },
            });
            system.Rows.Add(new Row
            {
                Type = RowType.Toggle, Id = "s.wake", Label = "Wake screen with Predator button",
                On = delegate { return core.WakeOnButton; },
                SetOn = delegate(bool v) { if (v != core.WakeOnButton) core.SetWakeOnButton(v); },
            });
            system.Rows.Add(new Row
            {
                Type = RowType.Toggle, Id = "s.otherpad", Label = "Open from another controller",
                Hint = "Hold two buttons on an Xbox or DS4Windows controller",
                On = delegate { return core.OpenFromOtherPad; },
                SetOn = delegate(bool v) { if (v != core.OpenFromOtherPad) core.SetOpenFromOtherPad(v); },
            });
            if (core.OpenFromOtherPad)
                system.Rows.Add(new Row
                {
                    Type = RowType.Segment, Id = "s.combo", Label = "Buttons to hold",
                    Options = new[] { "View + Menu", "L3 + R3" },
                    Selected = delegate { return core.OpenCombo; },
                    Select = delegate(int i) { if (i != core.OpenCombo) core.SetOpenCombo(i); },
                });
            if (core.ChargeLimitOk)
            {
                system.Rows.Add(Section("Battery", null));
                system.Rows.Add(new Row
                {
                    Type = RowType.Toggle, Id = "s.charge", Label = "Limit charge to 80%",
                    Hint = "Slows battery wear",
                    On = delegate { return core.ChargeLimitOn; },
                    SetOn = delegate(bool v) { if (v != core.ChargeLimitOn) core.SetChargeLimit(v); },
                });
            }
            system.Rows.Add(Section("Controller", AllGames));
            system.Rows.Add(new Row
            {
                Type = RowType.Segment, Id = "s.input", Label = "Presses while this panel is open", Stacked = true,
                Options = core.PadOk ? new[] { "Game too", "Take focus", "Panel only" } : new[] { "Game too", "Take focus" },
                Selected = delegate { return Math.Min(core.GameInput, core.PadOk ? 2 : 1); },
                Select = delegate(int i) { if (i != core.GameInput) core.SetGameInput(i); },
            });
            int input = Math.Min(core.GameInput, core.PadOk ? 2 : 1);
            system.Rows.Add(Note(
                input == AppCore.InputShared ? "The game reacts to every press as well" :
                input == AppCore.InputFocus ? "Most games ignore the controller, fullscreen ones minimize" :
                "The game gets nothing, and only the d-pad, {A} and {B} work here", Level.Normal));
            system.Rows.Add(Section("Device", null));
            system.Rows.Add(Info("Embedded controller", delegate { return core.EcOk; }, "Connected", "Not found", Level.Error));
            system.Rows.Add(Info("Fan control", delegate { return core.FansOk; }, "Available", "Unavailable", Level.Warn));
            system.Rows.Add(Info("FPS cap (Intel driver)", delegate { return core.FrameLimitOk; }, "Available", "Unavailable", Level.Warn));
            system.Rows.Add(Info("Controller", delegate { return core.PadOk; }, "Connected", "Not found", Level.Warn));
            system.Rows.Add(Info("Other controller", delegate { return core.OtherPadConnected(); }, "Connected", "None", Level.Normal));
            tabs.Add(system);
            return tabs;
        }

        bool SwitchFailed { get { return core.LastError != null && core.LastError.StartsWith("PredatorSense switch failed"); } }

        // ---- scope tags ----
        string ScopeProfile() { return "Saved to " + ProfileName; }
        Level ProfileLevel() { return GameActive ? Level.Accent : Level.Normal; } // blue while a game's own settings are in force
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

        // ---- screen and sound (Windows' settings, the same for all games) ----
        // Segoe Fluent Icons glyphs
        const char GlyphBrightness = '', GlyphMute = '', GlyphVol1 = '', GlyphVol2 = '', GlyphVol3 = '',
            GlyphMic = '', GlyphMicOff = '', GlyphSpeakers = '', GlyphHeadphones = '', GlyphKeyboard = '';

        Row BrightnessRow()
        {
            return new Row
            {
                Type = RowType.Slider, Id = "q.bright", Label = "Brightness", Unit = "%",
                Min = 0, Max = 100, Step = 1, PadStep = 5,
                Icon = delegate { return GlyphBrightness; },
                Get = delegate { return core.Brightness; },
                Set = delegate(int v) { v = Clamp(v, 0, 100); if (v != core.Brightness) core.SetBrightness(v); },
            };
        }

        Row VolumeRow()
        {
            Sound snd = core.Sound;
            return new Row
            {
                Type = RowType.Slider, Id = "q.vol", Label = "Volume", Unit = "%",
                Min = 0, Max = 100, Step = 1, PadStep = 5,
                Icon = delegate { int v = snd.Volume; return snd.Muted || v == 0 ? GlyphMute : v < 34 ? GlyphVol1 : v < 67 ? GlyphVol2 : GlyphVol3; },
                IconTap = delegate { core.SetMuted(!snd.Muted); },
                Muted = delegate { return snd.Muted; },
                Get = delegate { return snd.Volume; },
                Set = delegate(int v) { v = Clamp(v, 0, 100); if (v != snd.Volume || snd.Muted) core.SetVolume(v); },
                A = delegate { core.SetMuted(!snd.Muted); },
                AName = delegate { return snd.Muted ? "Unmute" : "Mute"; },
            };
        }

        // Microphone, sound output and the touch keyboard side by side.
        Row QuickButtons()
        {
            Sound snd = core.Sound;
            var pills = new List<Pill>();
            if (snd.MicOk)
                pills.Add(new Pill
                {
                    Icon = delegate { return snd.MicMuted ? GlyphMicOff : GlyphMic; },
                    Text = delegate { return snd.MicMuted ? "Mic off" : "Mic on"; },
                    Alert = delegate { return snd.MicMuted; },
                    Press = delegate { core.SetMicMuted(!snd.MicMuted); },
                    AName = delegate { return snd.MicMuted ? "Mic on" : "Mic off"; },
                });
            if (snd.OutputOk)
                pills.Add(new Pill
                {
                    Icon = delegate { Sound.Output o = snd.Current; return o != null && o.Headphones ? GlyphHeadphones : GlyphSpeakers; },
                    Text = delegate { Sound.Output o = snd.Current; return o != null ? o.Name : "Output"; },
                    Enabled = delegate { return snd.Outputs.Count > 1; }, // a single output is shown, not switchable
                    Press = core.NextOutput,
                    AName = delegate
                    {
                        var list = snd.Outputs;
                        int i = list.FindIndex(o => o.Id == snd.OutputId);
                        return list.Count > 1 ? "To " + list[(i + 1) % list.Count].Name : null;
                    },
                });
            pills.Add(new Pill
            {
                Icon = delegate { return GlyphKeyboard; },
                Text = delegate { return "Keyboard"; },
                Press = core.ToggleKeyboard, ClosesPanel = true,
                AName = delegate { return "Keyboard"; },
            });
            return new Row { Type = RowType.Buttons, Id = "q.buttons", Pills = pills.ToArray() };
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

        // ---- Back buttons ----
        // The picker's pages: the controller's key numbers (PadVibration) in the order shown. A keyboard key's value
        // carries the "Hold with" switches as PadVibration.Mod* << 8.
        static PickGroup G(string name, string summary, bool folds, params object[] labelValue)
        {
            var g = new PickGroup { Name = name, Summary = summary, Folds = folds, Labels = new string[labelValue.Length / 2], Values = new int[labelValue.Length / 2] };
            for (int i = 0; i < g.Labels.Length; i++) { g.Labels[i] = (string)labelValue[2 * i]; g.Values[i] = (int)labelValue[2 * i + 1]; }
            return g;
        }

        static readonly List<PickPage> BackPages = MakeBackPages();

        static List<PickPage> MakeBackPages()
        {
            var pad = new PickPage { Name = "Gamepad" };
            pad.Groups.Add(G("Buttons", null, false, "A", 9, "B", 10, "X", 11, "Y", 12));
            pad.Groups.Add(G("Shoulders and triggers", null, false, "LB", 5, "RB", 6, "LT", 19, "RT", 20));
            pad.Groups.Add(G("Sticks and menus", null, false, "L3", 7, "R3", 8, "View", 14, "Menu", 15));
            pad.Groups.Add(G("D-pad", null, false, "Up", 1, "Down", 2, "Left", 3, "Right", 4));
            pad.Groups.Add(G("", null, false, "Acer macro", PadVibration.BackMacro, "Nothing", PadVibration.BackNone));

            var kb = new PickPage
            {
                Name = "Keyboard", Columns = 6,
                Mods = new[] { "Ctrl", "Shift", "Alt", "Win" },
                ModBits = new[] { PadVibration.ModCtrl, PadVibration.ModShift, PadVibration.ModAlt, PadVibration.ModWin },
            };
            kb.Groups.Add(G("Common", "Esc, Tab, Enter, Space…", true, "Esc", 50, "Tab", 77, "Enter", 103, "Space", 119, "Bksp", 76, "Caps", 91));
            var letters = new List<object>();
            foreach (char c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ") { letters.Add(c.ToString()); letters.Add(LetterKey(c)); }
            kb.Groups.Add(G("Letters", "A–Z", true, letters.ToArray()));
            kb.Groups.Add(G("Numbers", "0–9", true, "1", 64, "2", 65, "3", 66, "4", 67, "5", 68, "6", 69, "7", 70, "8", 71, "9", 72, "0", 73));
            var f = new List<object>();
            for (int i = 1; i <= 12; i++) { f.Add("F" + i); f.Add(50 + i); }
            kb.Groups.Add(G("F keys", "F1–F12", true, f.ToArray()));
            kb.Groups.Add(G("Arrows and editing", "↑ ↓ ← →, Home, Del…", true, "↑", 128, "↓", 129, "←", 130, "→", 131,
                "Ins", 122, "Del", 125, "Home", 123, "End", 126, "PgUp", 124, "PgDn", 127));
            kb.Groups.Add(G("Symbols", "- = [ ] ; ' , . /", true, "`", 63, "-", 74, "=", 75, "[", 88, "]", 89, "\\", 90,
                ";", 101, "'", 102, ",", 112, ".", 113, "/", 114));
            var num = new List<object> { "Num", 132, "/", 133, "*", 134, "-", 135, "+", 136, ".", 137 };
            for (int i = 0; i <= 9; i++) { num.Add(i.ToString()); num.Add(139 + i); }
            num.Add("Enter"); num.Add(138);
            kb.Groups.Add(G("Number pad", "Num 0–9, + − * /", true, num.ToArray()));
            kb.Groups.Add(G("Modifier keys", "Shift, Ctrl, Alt, Win", true, "Shift", 104, "Ctrl", 116, "Alt", 118, "Win", 117,
                "R Shift", 115, "R Ctrl", 121, "R Alt", 120));

            var media = new PickPage { Name = "Media" };
            media.Groups.Add(G("Playback", null, false, "Play", 149, "Stop", 150, "Previous", 152, "Next", 151));
            media.Groups.Add(G("Volume", null, false, "Down", 154, "Up", 153, "Mute", 155));

            var mouse = new PickPage { Name = "Mouse" };
            mouse.Groups.Add(G("Buttons", null, false, "Left", 200, "Right", 202, "Middle", 201));
            mouse.Groups.Add(G("Side buttons", null, false, "Back", 203, "Forward", 204));
            mouse.Groups.Add(G("Wheel", null, false, "Up", 205, "Down", 206));
            return new List<PickPage> { pad, kb, media, mouse };
        }

        // The controller numbers letters in keyboard rows (Q W E R T Y…), not A to Z.
        static int LetterKey(char c) { return new Dictionary<char, int> {
            { 'Q', 78 }, { 'W', 79 }, { 'E', 80 }, { 'R', 81 }, { 'T', 82 }, { 'Y', 83 }, { 'U', 84 }, { 'I', 85 }, { 'O', 86 }, { 'P', 87 },
            { 'A', 92 }, { 'S', 93 }, { 'D', 94 }, { 'F', 95 }, { 'G', 96 }, { 'H', 97 }, { 'J', 98 }, { 'K', 99 }, { 'L', 100 },
            { 'Z', 105 }, { 'X', 106 }, { 'C', 107 }, { 'V', 108 }, { 'B', 109 }, { 'N', 110 }, { 'M', 111 } }[c]; }

        // "Ctrl + Shift + F5", "D-pad up", "Volume up"; null if the value is none of the picker's.
        public static string BackText(int v)
        {
            if (v < 0) return null;
            int key = v & 0xFF, mods = v >> 8;
            foreach (PickPage p in BackPages)
                foreach (PickGroup g in p.Groups)
                {
                    int i = Array.IndexOf(g.Values, key);
                    if (i < 0 || (mods != 0 && p.Mods == null)) continue;
                    string name = g.Labels[i];
                    if (p.Name == "Gamepad") name = g.Name == "D-pad" ? "D-pad " + name.ToLowerInvariant() : name == "L3" ? "L3 (left stick)" : name == "R3" ? "R3 (right stick)" : name;
                    else if (p.Name == "Media") name = g.Name == "Volume" ? "Volume " + name.ToLowerInvariant() : name;
                    else if (p.Name == "Mouse") name = g.Name == "Wheel" ? "Wheel " + name.ToLowerInvariant() : g.Name == "Side buttons" ? "Mouse " + name.ToLowerInvariant() : name + " click";
                    else if (g.Name == "Number pad") name = name == "Num" ? "Num Lock" : "Num " + name;
                    else if (g.Name == "Modifier keys" && !name.StartsWith("R ")) name = "Left " + name;
                    string s = "";
                    if (p.Mods != null)
                        for (int m = 0; m < p.Mods.Length; m++) if ((mods & p.ModBits[m]) != 0) s += p.Mods[m] + " + ";
                    return s + name;
                }
            return null;
        }

        Row BackRow(string id, string label, int which)
        {
            Func<int> get = delegate { return which == 1 ? core.BackM1 : core.BackM2; };
            return new Row
            {
                Type = RowType.Choice, Id = id, Label = label,
                PickTitle = label + " acts as",
                PickPages = BackPages,
                PickGet = get,
                PickSet = delegate(int v) { if (v != get()) core.SetBack(which, v); },
                Value = delegate { return BackText(get()) ?? "Set in PredatorSense"; },
            };
        }

        // Stick light brightness stops: fine at the dim end, where Acer's own lowest (25) is still bright.
        static readonly int[] LightLevels = { 0, 1, 2, 3, 4, 5, 6, 8, 10, 12, 15, 20, 25, 30, 40, 50, 65, 80, 100 };

        static readonly int[] HueStops = { 0xFF0000, 0xFFFF00, 0x00FF00, 0x00FFFF, 0x0000FF, 0xFF00FF, 0xFF0000 };
        int lightHue = 30, lightSat = 31; // the sliders' own values: a colour read back gives the same positions,
                                          // and the hue is kept while the colour is white (or an effect is on)

        void LightHsv(out int h, out int s)
        {
            int rgb = core.LightColor;
            if (rgb < 0 || FromHsv(lightHue, lightSat) == rgb) { h = lightHue; s = lightSat; return; }
            ToHsv(rgb, out h, out s);
            if (s == 0) h = lightHue; // white has no hue: keep the last one
            lightHue = h; lightSat = s;
        }

        void SetLightHsv(int h, int s)
        {
            lightHue = Clamp(h, 0, 359); lightSat = Clamp(s, 0, 100);
            SetLightColor(FromHsv(lightHue, lightSat));
        }

        // A colour pick also turns the lights back on.
        void SetLightColor(int rgb)
        {
            core.SetLight(core.LightBrightness > 0 ? core.LightBrightness : core.LightOnBrightness, rgb);
        }

        // Full-value HSV (the controller's own brightness does the dimming): hue 0-359, saturation 0-100.
        static int FromHsv(int h, int s)
        {
            double hh = (h % 360) / 60.0, sat = s / 100.0;
            int sector = (int)Math.Floor(hh);
            double f = hh - sector;
            int max = 255, min = (int)Math.Round(255 * (1 - sat));
            int down = (int)Math.Round(255 * (1 - sat * f)), up = (int)Math.Round(255 * (1 - sat * (1 - f)));
            int r, g, b;
            switch (sector)
            {
                case 0: r = max; g = up; b = min; break;
                case 1: r = down; g = max; b = min; break;
                case 2: r = min; g = max; b = up; break;
                case 3: r = min; g = down; b = max; break;
                case 4: r = up; g = min; b = max; break;
                default: r = max; g = min; b = down; break;
            }
            return (r << 16) | (g << 8) | b;
        }

        static void ToHsv(int rgb, out int h, out int s)
        {
            int r = (rgb >> 16) & 255, g = (rgb >> 8) & 255, b = rgb & 255;
            int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
            s = max == 0 ? 0 : (int)Math.Round(100.0 * d / max);
            double hue = 0;
            if (d > 0)
            {
                if (max == r) hue = 60.0 * (((g - b) / (double)d) % 6);
                else if (max == g) hue = 60.0 * ((b - r) / (double)d + 2);
                else hue = 60.0 * ((r - g) / (double)d + 4);
            }
            h = ((int)Math.Round(hue) % 360 + 360) % 360;
        }

        static int LightIndex(int brightness)
        {
            int best = 0;
            for (int i = 1; i < LightLevels.Length; i++)
                if (Math.Abs(LightLevels[i] - brightness) < Math.Abs(LightLevels[best] - brightness)) best = i;
            return best;
        }

        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }
    }
}
