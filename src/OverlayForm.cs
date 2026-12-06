using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TDPal
{
    // The quick-settings panel. 440 x 576 logical px, docked 12 px
    // from the right edge. Status header, LB/RB tabs, a scrolling list of rows from PanelModel, and a footer that
    // names what the controller buttons do on the focused row. Everything is drawn in logical px under a scale
    // transform, so the design's token values are used as they are.
    // Controller (XInput): up/down move, left/right change, A = the row's action, B closes, LB/RB switch tabs.
    // The tab strip is also a focus stop above the first row (left/right switch tabs there), because LB/RB send
    // nothing while PadCapture holds the controller.
    // Touch/mouse: tap tabs and rows, drag sliders, drag the list to scroll, tap outside to close.
    internal sealed class OverlayForm : Form
    {
        // ---- design tokens ----
        static readonly Color Surface = Hex(0x0F1215), SurfaceInset = Hex(0x171B20), Control = Hex(0x232A31),
            Track = Hex(0x323B45), ControlStrong = Hex(0x3A444E), Line = Hex(0x2C343C), LineStrong = Hex(0x56626E),
            Text1 = Hex(0xF2F5F7), Selected = Hex(0xE8ECF0), FillC = Hex(0xC9D2DB), Text2 = Hex(0xAEB8C2),
            Text3 = Hex(0x8A96A3), TextDis = Hex(0x5F6B77), Accent = Hex(0x8DB4FF), FocusFill = Hex(0x1C2742),
            Ok = Hex(0x5BE37D), WarnC = Hex(0xFFB84D), WarnBg = Hex(0x3A2C10), WarnOn = Hex(0xFFC870),
            Err = Hex(0xFF7A7A), ErrBg = Hex(0x431C1F), ErrOn = Hex(0xFF9C9C), OnAccent = Hex(0x0F1215);
        const float W = 440, EdgeGap = 12;

        static Color Hex(int rgb) { return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

        readonly AppCore core;
        readonly PanelModel model;
        readonly Timer padTimer = new Timer();
        float s; // pixels per layout unit, from the screen's size (Native.ScreenScale), see PlaceOnScreen
        internal Rectangle forcedWorkArea; // for test pictures: the work area as at another display scale (the taskbar's height follows it)
        float H = 576;

        readonly Font f15sb, f14, f14sb, f13, f13sb, f12, f12sb, f11, f11b, f10b, fIcon, fIconSmall;
        readonly Dictionary<string, int> pillCursor = new Dictionary<string, int>(); // chosen button of a Buttons row, by row id
        static readonly StringFormat Typo = MakeTypo();

        List<Tab> tabs = new List<Tab>();
        string tabName = "Quick";
        readonly Dictionary<string, string> focusByTab = new Dictionary<string, string>();
        bool tabFocus;                // focus is on the tab strip instead of a row
        bool chipFocus;               // focus is on the profile chip (only while it is a choice)
        bool chipSelector;            // the chip was drawn as the Default / own settings choice
        RectangleF chipLeft, chipRight;
        readonly PadCapture capture;
        readonly PadWatcher pads;     // other controllers: the combination that opens the panel, and the XInput slots in use
        bool openedByOtherPad;        // opened with that combination, see SyncCapture
        IntPtr gameWindow;            // foreground window the panel took over from, to hand focus back
        float bodyTop, bodyBottom, tabsTop, scrollY, contentH;
        readonly List<KeyValuePair<RectangleF, string>> tabHits = new List<KeyValuePair<RectangleF, string>>();

        // input state
        ushort prevButtons;
        bool ignoreFirstPoll;
        int vertHold, horzHold;
        int adjustUntil;              // "adjusting" look (big thumb, value plate) until this tick
        bool prevMouseDown;
        Row dragRow;                  // slider being dragged by touch/mouse
        bool dragDecided, dragScroll;
        PointF dragStart;
        float dragStartScroll;

        public OverlayForm(AppCore core)
        {
            this.core = core;
            model = new PanelModel(core);
            Rectangle screen, work;
            Native.PrimaryScreen(out screen, out work);
            s = Native.ScreenScale(screen);

            f15sb = Px("Segoe UI Semibold", 15, FontStyle.Regular);
            f14 = Px("Segoe UI", 14, FontStyle.Regular);
            f14sb = Px("Segoe UI Semibold", 14, FontStyle.Regular);
            f13 = Px("Segoe UI", 13, FontStyle.Regular);
            f13sb = Px("Segoe UI Semibold", 13, FontStyle.Regular);
            f12 = Px("Segoe UI", 12, FontStyle.Regular);
            f12sb = Px("Segoe UI Semibold", 12, FontStyle.Regular);
            f11 = Px("Segoe UI", 11, FontStyle.Regular);
            f11b = Px("Segoe UI", 11, FontStyle.Bold);
            f10b = Px("Segoe UI", 10, FontStyle.Bold);
            string iconFamily = IconFamily();
            fIcon = Px(iconFamily, 18, FontStyle.Regular);
            fIconSmall = Px(iconFamily, 16, FontStyle.Regular);

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque, true); // own back buffer, see OnPaint
            BackColor = Surface;
            Opacity = 0.97;
            Text = "TDPal";

            capture = new PadCapture(core, this);
            pads = new PadWatcher();
            pads.Combo = core.OpenComboInForce;
            pads.ComboHeld += OtherPadCombo;
            core.OtherPadConnected = delegate { return pads.AnyOther; };
            core.Changed += delegate { if (IsHandleCreated) BeginInvoke((MethodInvoker)delegate { pads.Combo = core.OpenComboInForce; }); };
            padTimer.Interval = 33;
            padTimer.Tick += PadTick;
            wakeTimer.Interval = 700;
            wakeTimer.Tick += WakeTick;
            core.Changed += delegate { if (IsHandleCreated) BeginInvoke((MethodInvoker)Rebuild); };
            Rebuild();
        }

        static Font Px(string family, float size, FontStyle style) { return new Font(family, size, style, GraphicsUnit.Pixel); }

        // Windows 11 has Segoe Fluent Icons; Windows 10 has the older Segoe MDL2 Assets with the same code points.
        static string IconFamily()
        {
            foreach (FontFamily ff in FontFamily.Families) if (ff.Name == "Segoe Fluent Icons") return ff.Name;
            return "Segoe MDL2 Assets";
        }

        static StringFormat MakeTypo()
        {
            var f = (StringFormat)StringFormat.GenericTypographic.Clone();
            f.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
            return f;
        }

        // A tap never gives the panel focus: many games minimize (or pause) when they lose focus. Input comes from
        // XInput polling and from touch/mouse, which do not need focus. Only with "Presses while this panel is open" on Take focus
        // does the panel take the foreground itself while it is open (SyncCapture), and hand it back on close.
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80 | 0x8 | 0x08000000; // WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message m)
        {
            const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3;
            if (traceInput) TraceInput(ref m);
            if (m.Msg == 0x00FF) capture.OnRawInput(m.LParam); // WM_INPUT
            if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
            // The display scale changed (Settings, while TDPal runs): Windows suggests a new rectangle, but the panel
            // places itself. The scale, resolution or taskbar changing moves the work area too. A closed panel is
            // placed again when it opens.
            if (m.Msg == Native.WM_DPICHANGED || m.Msg == Native.WM_DISPLAYCHANGE || m.Msg == Native.WM_SETTINGCHANGE)
            {
                if (Visible) BeginInvoke((MethodInvoker)delegate { if (Visible) { PlaceOnScreen(); Invalidate(); } });
                if (m.Msg == Native.WM_DPICHANGED) { m.Result = IntPtr.Zero; return; }
            }
            if (m.Msg == 0x024B) { m.Result = (IntPtr)3; return; } // WM_POINTERACTIVATE: PA_NOACTIVATE
            if ((m.Msg >= 0x0245 && m.Msg <= 0x0247 || m.Msg == 0x024C) && TouchPointer(ref m)) return;
            if (m.Msg == 0x0218 && (long)m.WParam == 0x8013 && m.LParam != IntPtr.Zero) // WM_POWERBROADCAST, PBT_POWERSETTINGCHANGE
            {
                // POWERBROADCAST_SETTING: GUID, DWORD length, data
                if ((Guid)Marshal.PtrToStructure(m.LParam, typeof(Guid)) == Native.ConsoleDisplayState)
                {
                    bool off = Marshal.ReadInt32(m.LParam, 20) == 0;
                    if (off != screenOff) AppLog.Write(off ? "screen off" : "screen on");
                    screenOff = off;
                    pads.ScreenOff = off;
                    core.SetScreenOff(off);
                    if (!off && wakePending) { wakePending = false; wakeTimer.Start(); }
                }
            }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.RegisterPowerSettingNotification(Handle, ref Native.ConsoleDisplayState, 0); // reports the current state at once
        }

        // ================= Predator button with the screen off =================

        // The button is read straight from the controller, so presses arrive while the screen is off too. Then the
        // press only turns the screen on, like the power button; the panel stays closed. The display burst alone
        // lasts ~25 s, so once the screen is on a one-pixel mouse move (and back) follows: Windows takes that as
        // the user being there and applies its normal screen timeout from then on.
        bool screenOff, wakePending;
        readonly Timer wakeTimer = new Timer();

        public void PredatorPressed()
        {
            if (!screenOff) { Toggle(); return; }
            if (!core.WakeOnButton) return;
            int status = Native.DisplayBurst();
            AppLog.Write("Predator button with the screen off: waking the screen" + (status != 0 ? " failed, status 0x" + status.ToString("X8") : ""));
            wakePending = status == 0;
        }

        // Shortly after the screen came on (input is still being ignored at that very moment).
        void WakeTick(object sender, EventArgs e)
        {
            wakeTimer.Stop();
            var input = new Native.INPUT[2];
            input[0].mi.dx = 1; input[0].mi.dwFlags = 1;  // MOUSEEVENTF_MOVE, relative
            input[1].mi.dx = -1; input[1].mi.dwFlags = 1;
            Native.SendInput(2, input, Marshal.SizeOf(typeof(Native.INPUT)));
        }

        // Diagnostics for touch problems: with trace_input=1 in settings.ini, the window messages that start, end or
        // interrupt a touch / mouse drag are written to the log.
        readonly bool traceInput = Settings.ReadBool("trace_input", false);
        int traceMoves;

        void TraceInput(ref Message m)
        {
            string name;
            switch (m.Msg)
            {
                case 0x0200: if (((long)m.WParam & 1) != 0) traceMoves++; return; // WM_MOUSEMOVE with the button down
                case 0x0201: name = "LBUTTONDOWN"; traceMoves = 0; break;
                case 0x0202: name = "LBUTTONUP after " + traceMoves + " moves"; break;
                case 0x0204: name = "RBUTTONDOWN"; break;
                case 0x0205: name = "RBUTTONUP"; break;
                case 0x0215: name = "CAPTURECHANGED after " + traceMoves + " moves"; break;
                case 0x001F: name = "CANCELMODE"; break;
                case 0x0119: name = "GESTURE id " + (long)m.WParam; break;
                case 0x011A: name = "GESTURENOTIFY"; break;
                case 0x0240: name = "TOUCH"; break;
                case 0x0246: name = "POINTERDOWN"; break;
                case 0x0247: name = "POINTERUP"; break;
                case 0x024C: name = "POINTERCAPTURECHANGED"; break;
                case 0x007E: name = "DISPLAYCHANGE"; break;
                case 0x001A: name = "SETTINGCHANGE"; break;
                case 0x0006: name = "ACTIVATE " + ((long)m.WParam & 0xFFFF); break;
                case 0x0008: name = "KILLFOCUS"; break;
                case 0x02A3: name = "MOUSELEAVE"; break;
                default: return;
            }
            long lp = (long)m.LParam;
            bool hasPoint = m.Msg >= 0x0201 && m.Msg <= 0x0205;
            AppLog.Write("input " + name + (hasPoint ? " at " + (short)(lp & 0xFFFF) + "," + (short)((lp >> 16) & 0xFFFF) : "") +
                (dragRow != null ? " (dragging " + dragRow.Id + ")" : ""));
        }

        // ================= show / hide =================

        // When a tap outside last closed the panel. (Was an int TickCount starting at int.MinValue: the subtraction
        // overflowed to a negative number, so the panel never opened.)
        DateTime outsideHideAt = DateTime.MinValue;

        // The tray icon's own click comes after the press that already closed the panel as a tap outside it.
        public void Toggle()
        {
            if (Visible) HidePanel();
            else if ((DateTime.UtcNow - outsideHideAt).TotalMilliseconds > 400) ShowPanel();
        }

        public void ShowPanel()
        {
            core.RefreshPredatorSenseState();
            core.RefreshVibration(); // pick up changes made in PredatorSense
            core.RefreshChargeLimit(); core.RefreshStartup();
            core.RefreshDisplayMode();
            core.RefreshBrightness();
            core.TrackGame(); // the profile chip is about the app in front right now
            pads.Rescan(); // which controllers the panel reads (~3 ms)
            tabFocus = false; chipFocus = false;
            Rebuild();
            PlaceOnScreen();
            Show();
            TopMost = true;
            ignoreFirstPoll = true; // ignore buttons already held (e.g. the press that opened the panel)
            prevMouseDown = true;
            padTimer.Start();
            SyncCapture();
            core.SetPanelOpen(true);
        }

        public void HidePanel()
        {
            padTimer.Stop();
            dragRow = null; pickId = null;
            touchId = -1; fingerDown = false; tapId = null;
            closeOnRelease = false;
            ReleaseCapture();
            openedByOtherPad = false;
            Hide();
            core.SetPanelOpen(false);
        }

        // "Presses while this panel is open" (AppCore.GameInput). Focus: the panel is the foreground window while it is open
        // (exclusive-fullscreen games minimize). Block: PadCapture holds the controller instead and the game keeps
        // the foreground, so it stays on screen.
        void SyncCapture()
        {
            int mode = Visible ? core.GameInput : AppCore.InputShared;
            // The built-in controller's Desktop mode does nothing about another controller: take the foreground instead.
            if (mode == AppCore.InputBlock && openedByOtherPad) mode = AppCore.InputFocus;
            bool wantCapture = mode == AppCore.InputBlock && core.PadOk;
            if (!wantCapture) { captureTried = false; capture.Stop(); }
            else if (!captureTried) // once per opening: if the controller refuses, the panel stays on XInput
            {
                captureTried = true;
                capture.Start();
            }
            if (mode != AppCore.InputFocus) GiveFocusBack();
            else if (!focusTaken)
            {
                focusTaken = true;
                IntPtr fg = Native.GetForegroundWindow();
                if (fg != Handle) gameWindow = fg;
                if (!Native.ForceForeground(Handle)) AppLog.Write("panel could not take the foreground");
            }
        }

        bool captureTried, focusTaken, closeOnRelease;

        void ReleaseCapture()
        {
            captureTried = false;
            capture.Stop();
            GiveFocusBack();
        }

        // Hands the foreground back while the panel still has it (only the foreground process may do that).
        void GiveFocusBack()
        {
            if (focusTaken && gameWindow != IntPtr.Zero && Native.GetForegroundWindow() == Handle) Native.SetForegroundWindow(gameWindow);
            gameWindow = IntPtr.Zero;
            focusTaken = false;
        }

        void PlaceOnScreen()
        {
            Rectangle screen, wa;
            Native.PrimaryScreen(out screen, out wa);
            if (!forcedWorkArea.IsEmpty) wa = forcedWorkArea;
            float scale = Native.ScreenScale(screen);
            bool rescaled = scale != s;
            if (rescaled) { AppLog.Write("panel scale " + s + " -> " + scale + " (screen " + screen.Width + "x" + screen.Height + ")"); s = scale; }
            float maxH = wa.Height / s - 2 * EdgeGap;
            float h = Math.Min(576, maxH);
            var size = new Size((int)Math.Round(W * s), (int)Math.Round(h * s));
            if (size != Size || Region == null || rescaled)
            {
                Size = size;
                H = h;
                Region old = Region;
                using (GraphicsPath p = Round(new RectangleF(0, 0, Width, Height), 16 * s)) Region = new Region(p);
                if (old != null) old.Dispose();
                LayoutRows();
            }
            Location = new Point(wa.Right - Width - (int)(EdgeGap * s), wa.Top + Math.Max((int)(EdgeGap * s), (wa.Height - Height) / 2));
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; HidePanel(); return; }
            base.OnFormClosing(e);
        }

        // ================= model / layout =================

        Tab CurrentTab
        {
            get
            {
                foreach (Tab t in tabs) if (t.Name == tabName) return t;
                return tabs[0];
            }
        }

        // The row the controller acts on; none while focus is on the tab strip.
        Row FocusedRow { get { return tabFocus || chipFocus ? null : RememberedRow; } }

        // The current tab's focus row, kept while focus is on the tab strip.
        Row RememberedRow
        {
            get
            {
                Tab t = CurrentTab;
                string id;
                if (!focusByTab.TryGetValue(t.Name, out id)) return null;
                foreach (Row r in t.Rows) if (r.Id == id) return r;
                return null;
            }
        }

        void Rebuild()
        {
            if (chipFocus && core.FrontApp == null) { chipFocus = false; tabFocus = true; } // no app in front any more
            Row before = tabs.Count > 0 ? RememberedRow : null; // no tabs yet on the first build
            int beforeIndex = before == null ? -1 : CurrentTab.Rows.IndexOf(before);
            core.Sound.RefreshIfDirty(); // a headset was plugged in or the default output changed
            tabs = model.Build();
            if (CurrentTab.Name != tabName) tabName = CurrentTab.Name; // e.g. the Rumble tab went away
            if (dragRow != null)
            {
                // Every change rebuilds the rows, so a drag has to move on to the new object for the same setting.
                string dragId = dragRow.Id;
                dragRow = CurrentTab.Rows.Find(x => x.Id == dragId && x.Type == RowType.Slider);
            }
            LayoutRows();
            // keep focus on the same row; if it vanished or got disabled, take the next usable row below, else above
            Row f = RememberedRow;
            if (f == null || !f.Focusable) FocusNear(beforeIndex);
            if (Visible) SyncCapture(); // "Presses while this panel is open" changed, or the controller appeared
            Invalidate();
        }

        void FocusNear(int index)
        {
            List<Row> rows = CurrentTab.Rows;
            Row pick = null;
            for (int i = Math.Max(0, index); i < rows.Count && pick == null; i++) if (rows[i].Focusable) pick = rows[i];
            for (int i = Math.Min(rows.Count - 1, index); i >= 0 && pick == null; i--) if (rows[i].Focusable) pick = rows[i];
            if (pick != null) focusByTab[CurrentTab.Name] = pick.Id; else focusByTab.Remove(CurrentTab.Name);
            EnsureVisible();
        }

        List<string> Banners(out List<Level> levels)
        {
            var text = new List<string>(); levels = new List<Level>();
            if (!core.EcOk) { text.Add("EC not found · power and fan controls are off"); levels.Add(Level.Error); }
            if (core.LastError != null && text.Count < 2) { text.Add("Error · " + core.LastError); levels.Add(Level.Error); }
            if (core.FanGuardActive && text.Count < 2) { text.Add("Fan guard on · fans forced to Auto because it's hot"); levels.Add(Level.Warn); }
            return text;
        }

        void LayoutRows()
        {
            List<Level> lv;
            int banners = Banners(out lv).Count;
            tabsTop = 8 + 40 + 48 + banners * 28 + 4;
            bodyTop = tabsTop + 40 + 1 + 4;
            bodyBottom = H - 28 - 4;
            float y = 0;
            using (var bmp = new Bitmap(1, 1))
            using (Graphics g = Prepare(Graphics.FromImage(bmp)))
            {
                if (s > 0) g.ScaleTransform(s, s); // measure as the panel draws, so a note wraps at the same word
                foreach (Row r in CurrentTab.Rows)
                {
                    r.Y = y;
                    r.H = r.NaturalHeight;
                    if (r.Type == RowType.Note)
                    {
                        r.H = Math.Max(24, NoteText(g, r.Label, null, 0, 0, 424 - 24 - 18) + 8);
                    }
                    y += r.H;
                }
            }
            contentH = y;
            ClampScroll();
        }

        void ClampScroll()
        {
            float view = bodyBottom - bodyTop;
            scrollY = Math.Max(0, Math.Min(scrollY, Math.Max(0, contentH - view)));
        }

        // Scroll by whole rows so the focused row and one neighbour are visible.
        void EnsureVisible()
        {
            Row f = FocusedRow;
            if (f == null) { ClampScroll(); return; }
            List<Row> rows = CurrentTab.Rows;
            int i = rows.IndexOf(f);
            float view = bodyBottom - bodyTop;
            float top = i > 0 ? rows[i - 1].Y : 0;
            float bottom = i < rows.Count - 1 ? rows[i + 1].Y + rows[i + 1].H : f.Y + f.H;
            if (top < scrollY) scrollY = top;
            else if (bottom > scrollY + view) scrollY = bottom - view;
            ClampScroll();
        }

        // ================= actions =================

        void MoveFocus(int dir)
        {
            List<Row> rows = CurrentTab.Rows;
            var usable = new List<Row>();
            foreach (Row r in rows) if (r.Focusable) usable.Add(r);
            // The loop is: tab strip, rows top to bottom, tab strip again. While the profile chip is a choice (an app
            // is in front) it sits above the tab strip: up from the tabs reaches it, up again goes on to the last row.
            if (chipFocus)
            {
                chipFocus = false;
                if (dir > 0 || usable.Count == 0) tabFocus = true;
                else focusByTab[CurrentTab.Name] = usable[usable.Count - 1].Id;
            }
            else if (tabFocus && dir < 0 && chipSelector) { tabFocus = false; chipFocus = true; scrollY = 0; }
            else if (tabFocus)
            {
                if (usable.Count == 0) return;
                tabFocus = false;
                focusByTab[CurrentTab.Name] = usable[dir > 0 ? 0 : usable.Count - 1].Id;
            }
            else
            {
                Row f = RememberedRow;
                int i = (f == null ? -1 : usable.IndexOf(f)) + dir;
                if (f == null || i < 0 || i >= usable.Count) { tabFocus = true; scrollY = 0; }
                else focusByTab[CurrentTab.Name] = usable[i].Id;
            }
            EnsureVisible();
            Invalidate();
        }

        void SwitchTab(int dir)
        {
            pickId = null;
            int i = tabs.IndexOf(CurrentTab);
            i = (i + dir + tabs.Count) % tabs.Count;
            tabName = tabs[i].Name;
            scrollY = 0;
            LayoutRows();
            Row f = RememberedRow;
            if (f == null || !f.Focusable) FocusNear(0); else EnsureVisible();
            Invalidate();
        }

        // Left / right: switches tabs on the tab strip, changes the value on a row.
        void Horizontal(int dir)
        {
            if (chipFocus) core.SetOwnSettings(dir > 0);
            else if (tabFocus) SwitchTab(dir);
            else Adjust(FocusedRow, dir);
        }

        static int SliderPositions(Row r) { return r.OffEnd ? r.Max + r.Step : r.Max; }

        int SliderValue(Row r)
        {
            int v = r.Get();
            return r.OffEnd && v == 0 ? r.Max + r.Step : v;
        }

        void Adjust(Row r, int dir)
        {
            if (r == null || !r.IsEnabled || r.Locked) return;
            switch (r.Type)
            {
                case RowType.Slider:
                {
                    int v;
                    if (r.PadStep > 0) // to the next multiple of PadStep: 59 -> 60 -> 65
                    {
                        int cur = SliderValue(r), ps = r.PadStep;
                        v = dir > 0 ? (cur / ps + 1) * ps : ((cur + ps - 1) / ps - 1) * ps;
                    }
                    else v = SliderValue(r) + dir * r.Step;
                    int lo = r.Floor != null ? Math.Max(r.Min, r.Floor()) : r.Min;
                    v = Math.Max(lo, Math.Min(SliderPositions(r), v));
                    r.Set(v);
                    adjustUntil = Environment.TickCount + 400;
                    break;
                }
                case RowType.Segment:
                {
                    int i = r.Selected() + dir; // stops at both ends
                    if (i >= 0 && i < r.Options.Length) r.Select(i);
                    break;
                }
                case RowType.Toggle:
                    if (r.Busy == null || !r.Busy()) r.SetOn(dir > 0);
                    break;
                case RowType.Buttons:
                {
                    int i = PillIndex(r);
                    for (int j = i + dir; j >= 0 && j < r.Pills.Length; j += dir) // stops at both ends, skips disabled ones
                        if (r.Pills[j].IsEnabled) { pillCursor[r.Id] = j; break; }
                    break;
                }
            }
            Invalidate();
        }

        // The chosen button of a Buttons row: the last one picked, else the first one that works.
        int PillIndex(Row r)
        {
            int i;
            if (pillCursor.TryGetValue(r.Id, out i) && i >= 0 && i < r.Pills.Length && r.Pills[i].IsEnabled) return i;
            for (i = 0; i < r.Pills.Length; i++) if (r.Pills[i].IsEnabled) return i;
            return 0;
        }

        void PressPill(Row r, int i)
        {
            Pill p = r.Pills[i];
            if (!p.IsEnabled) return;
            pillCursor[r.Id] = i;
            if (p.ClosesPanel) HidePanel(); // first, so the game is in front again for what the press opens
            p.Press();
            Invalidate();
        }

        // A: on the profile chip it flips the choice, on a row it is that row's action.
        void PressAFocused()
        {
            if (chipFocus) core.SetOwnSettings(!core.FrontAppOwn); else PressA(FocusedRow);
        }

        void PressA(Row r)
        {
            if (r == null || !r.IsEnabled) return;
            if (r.Type == RowType.Toggle)
            {
                if (r.Busy == null || !r.Busy()) r.SetOn(!r.On());
            }
            else if (r.Type == RowType.Buttons) { PressPill(r, PillIndex(r)); return; }
            else if (r.Type == RowType.Choice) OpenPicker(r);
            else if (r.A != null) r.A();
            Invalidate();
        }

        string ANameFor(Row r)
        {
            if (r == null || !r.IsEnabled) return null;
            if (r.Type == RowType.Toggle) return r.Busy != null && r.Busy() ? null : "Toggle";
            if (r.Type == RowType.Buttons) { Pill p = r.Pills[PillIndex(r)]; return p.IsEnabled && p.AName != null ? p.AName() : null; }
            if (r.Type == RowType.Action) return r.Button;
            if (r.Type == RowType.Choice) return "Change";
            return r.AName != null ? r.AName() : null;
        }

        // ================= choice picker (a Choice row's pages of options, over the tabs and the list) =================
        // A title with a close button, a strip of the row's PickPages (LB / RB), then the page's list, which scrolls:
        // the "Hold with" switches, then each group, either a heading over its options or one row that opens to them.

        enum PickKind { Tab, Heading, Mod, Fold, Option }

        sealed class PickItem
        {
            public PickKind Kind;
            public RectangleF R;   // tabs: panel coordinates; the rest: list coordinates (0 = top of the list)
            public int Group, Index;
        }

        string pickId;        // the open picker's row, null while closed
        int pickPage;         // its tab
        int pickOpen = -1;    // the open folding group on that page
        int pickMods;         // the "Hold with" switches that are on (the page's ModBits)
        int pickCursor;       // the item the controller is on (index into PickItems)
        float pickScroll, pickScrollStart, pickContentH;
        bool pickDragging;

        // Resolved again each time: every change rebuilds the rows.
        Row PickRow { get { return pickId == null ? null : CurrentTab.Rows.Find(x => x.Id == pickId && x.Type == RowType.Choice); } }

        RectangleF PickSheet { get { return new RectangleF(8, tabsTop, 424, bodyBottom - tabsTop); } }
        RectangleF PickClose { get { RectangleF sh = PickSheet; return new RectangleF(sh.Right - 12 - 36, sh.Y + 2, 36, 36); } }
        float PickListTop(Row r) { return PickSheet.Y + 40 + (r.PickPages.Count > 1 ? 38 : 0) + 4; }
        float PickViewH(Row r) { return PickSheet.Bottom - PickListTop(r); }

        void OpenPicker(Row r)
        {
            pickId = r.Id;
            pickPage = 0; pickOpen = -1; pickMods = 0; pickScroll = 0; pickDragging = false;
            int v = r.PickGet(), page, group, index;
            if (FindPickValue(r, v, out page, out group, out index))
            {
                pickPage = page;
                PickPage p = r.PickPages[page];
                if (p.Groups[group].Folds) pickOpen = group;
                if (p.Mods != null) pickMods = v >> 8;
                List<PickItem> items = PickItems(r);
                pickCursor = items.FindIndex(x => x.Kind == PickKind.Option && x.Group == group && x.Index == index);
            }
            else pickCursor = -1;
            if (pickCursor < 0) pickCursor = FirstListItem(PickItems(r));
            PickEnsureVisible(r);
            dragRow = null;
            Invalidate();
        }

        void ClosePicker() { pickId = null; pickDragging = false; Invalidate(); }

        // The page, group and option of a value; false if it is none of them.
        static bool FindPickValue(Row r, int v, out int page, out int group, out int index)
        {
            page = group = index = -1;
            if (v < 0) return false;
            for (int p = 0; p < r.PickPages.Count; p++)
            {
                PickPage pg = r.PickPages[p];
                if ((v >> 8) != 0 && pg.Mods == null) continue;
                for (int gi = 0; gi < pg.Groups.Count; gi++)
                {
                    int i = Array.IndexOf(pg.Groups[gi].Values, v & 0xFF);
                    if (i >= 0) { page = p; group = gi; index = i; return true; }
                }
            }
            return false;
        }

        static int FirstListItem(List<PickItem> items)
        {
            int i = items.FindIndex(x => x.Kind != PickKind.Tab && x.Kind != PickKind.Heading);
            return Math.Max(0, i);
        }

        List<PickItem> PickItems(Row r)
        {
            var items = new List<PickItem>();
            RectangleF sh = PickSheet;
            int pages = r.PickPages.Count;
            if (pages > 1)
            {
                float x0 = sh.X + 12 + 30, w = (sh.Width - 24 - 60) / pages;
                for (int i = 0; i < pages; i++) items.Add(new PickItem { Kind = PickKind.Tab, R = new RectangleF(x0 + i * w, sh.Y + 42, w, 34), Index = i });
            }
            PickPage page = r.PickPages[Math.Min(pickPage, pages - 1)];
            float left = sh.X + 12, full = sh.Width - 24, gap = 5, cellH = 34, y = 4;
            if (page.Mods != null)
            {
                items.Add(new PickItem { Kind = PickKind.Heading, R = new RectangleF(left, y, full, 22), Group = -1 });
                y += 22;
                float w = (full - gap * (page.Mods.Length - 1)) / page.Mods.Length;
                for (int m = 0; m < page.Mods.Length; m++) items.Add(new PickItem { Kind = PickKind.Mod, R = new RectangleF(left + m * (w + gap), y, w, cellH), Index = m });
                y += cellH + 12;
            }
            for (int gi = 0; gi < page.Groups.Count; gi++)
            {
                PickGroup g = page.Groups[gi];
                if (g.Folds)
                {
                    items.Add(new PickItem { Kind = PickKind.Fold, R = new RectangleF(left, y, full, 36), Group = gi });
                    y += 36 + 4;
                    if (gi != pickOpen) continue;
                    y += 2;
                }
                else if (!string.IsNullOrEmpty(g.Name))
                {
                    items.Add(new PickItem { Kind = PickKind.Heading, R = new RectangleF(left, y, full, 22), Group = gi });
                    y += 22;
                }
                else y += 6;
                int cols = page.Columns, n = g.Values.Length;
                // A group shorter than a line shares the width; a longer one keeps the grid, its last line left-aligned.
                float cw = n < cols ? (full - gap * (n - 1)) / n : (full - gap * (cols - 1)) / cols;
                int perLine = n < cols ? n : cols;
                for (int i = 0; i < n; i++)
                    items.Add(new PickItem { Kind = PickKind.Option, R = new RectangleF(left + (i % perLine) * (cw + gap), y + (i / perLine) * (cellH + gap), cw, cellH), Group = gi, Index = i });
                y += ((n + perLine - 1) / perLine) * (cellH + gap) + (g.Folds ? 8 : 6);
            }
            pickContentH = y + 4;
            return items;
        }

        // An item's rectangle in panel coordinates.
        RectangleF PickScreen(Row r, PickItem it)
        {
            if (it.Kind == PickKind.Tab) return it.R;
            return new RectangleF(it.R.X, it.R.Y + PickListTop(r) - pickScroll, it.R.Width, it.R.Height);
        }

        void PickClampScroll(Row r) { pickScroll = Math.Max(0, Math.Min(pickScroll, pickContentH - PickViewH(r))); }

        void PickEnsureVisible(Row r)
        {
            List<PickItem> items = PickItems(r);
            if (pickCursor < 0 || pickCursor >= items.Count) return;
            PickItem it = items[pickCursor];
            if (it.Kind == PickKind.Tab) return;
            float view = PickViewH(r), top = it.R.Y, bottom = it.R.Bottom;
            if (it.Kind == PickKind.Mod) top = 0;                                    // with its heading
            int k = pickCursor - 1;
            if (it.Kind == PickKind.Option && k >= 0 && items[k].Kind == PickKind.Heading) top = items[k].R.Y;
            if (top - 4 < pickScroll) pickScroll = top - 4;
            else if (bottom + 6 > pickScroll + view) pickScroll = bottom + 6 - view;
            PickClampScroll(r);
        }

        void SetPickPage(Row r, int page, bool cursorOnTab)
        {
            int n = r.PickPages.Count;
            pickPage = (page % n + n) % n;
            pickOpen = -1; pickScroll = 0;
            List<PickItem> items = PickItems(r);
            pickCursor = cursorOnTab ? items.FindIndex(x => x.Kind == PickKind.Tab && x.Index == pickPage) : FirstListItem(items);
            Invalidate();
        }

        void PickActivate(Row r, int i)
        {
            List<PickItem> items = PickItems(r);
            if (i < 0 || i >= items.Count) return;
            PickItem it = items[i];
            PickPage page = r.PickPages[pickPage];
            switch (it.Kind)
            {
                case PickKind.Tab: SetPickPage(r, it.Index, true); return;
                case PickKind.Mod: pickMods ^= page.ModBits[it.Index]; pickCursor = i; break;
                case PickKind.Fold:
                {
                    pickOpen = pickOpen == it.Group ? -1 : it.Group;
                    items = PickItems(r);
                    if (pickOpen >= 0) // show the opened options, then the group's own row
                    {
                        pickCursor = items.FindLastIndex(x => x.Kind == PickKind.Option && x.Group == pickOpen);
                        PickEnsureVisible(r);
                    }
                    pickCursor = items.FindIndex(x => x.Kind == PickKind.Fold && x.Group == it.Group);
                    PickEnsureVisible(r);
                    break;
                }
                case PickKind.Option:
                {
                    int v = page.Groups[it.Group].Values[it.Index];
                    if (page.Mods != null) v |= pickMods << 8;
                    ClosePicker();
                    r.PickSet(v);
                    return;
                }
            }
            Invalidate();
        }

        // To the nearest item in that direction: up/down to the closest line, then the closest item on it;
        // left/right along the same line only. On the tab strip left/right switches the page.
        void PickMove(int dx, int dy)
        {
            Row r = PickRow;
            if (r == null) return;
            List<PickItem> items = PickItems(r);
            if (pickCursor < 0 || pickCursor >= items.Count) { pickCursor = FirstListItem(items); Invalidate(); return; }
            PickItem cur = items[pickCursor];
            if (cur.Kind == PickKind.Tab && dx != 0) { SetPickPage(r, pickPage + dx, true); return; }
            RectangleF a = PickScreen(r, cur);
            int best = -1;
            float bestScore = float.MaxValue;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Kind == PickKind.Heading || i == pickCursor) continue;
                if (items[i].Kind == PickKind.Tab && items[i].Index != pickPage) continue; // up reaches the current tab
                RectangleF c = PickScreen(r, items[i]);
                float ddx = (c.X + c.Width / 2) - (a.X + a.Width / 2), ddy = c.Y - a.Y, score;
                if (dy != 0) { if (Math.Abs(ddy) < 1 || Math.Sign(ddy) != dy) continue; score = Math.Abs(ddy) * 1000 + Math.Abs(ddx); }
                else { if (Math.Abs(ddy) >= 1 || Math.Abs(ddx) < 1 || Math.Sign(ddx) != dx) continue; score = Math.Abs(ddx); }
                if (score < bestScore) { bestScore = score; best = i; }
            }
            if (best >= 0) { pickCursor = best; PickEnsureVisible(r); Invalidate(); }
        }

        void PickTapAt(PointF p)
        {
            Row r = PickRow;
            if (r == null) return;
            if (PickClose.Contains(p)) { ClosePicker(); return; }
            float listTop = PickListTop(r);
            List<PickItem> items = PickItems(r);
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Kind == PickKind.Heading) continue;
                if (items[i].Kind != PickKind.Tab && (p.Y < listTop || p.Y > PickSheet.Bottom)) continue; // scrolled out of view
                if (PickScreen(r, items[i]).Contains(p)) { PickActivate(r, i); return; }
            }
        }

        void PickPad(ushort b, ushort pressed)
        {
            Row r = PickRow;
            if ((pressed & Native.XI_LB) != 0) SetPickPage(r, pickPage - 1, false);
            if ((pressed & Native.XI_RB) != 0) SetPickPage(r, pickPage + 1, false);
            int vdir = (b & Native.XI_UP) != 0 ? -1 : (b & Native.XI_DOWN) != 0 ? 1 : 0;
            if (vdir == 0) vertHold = 0;
            else if (vertHold++ == 0 || (vertHold > 12 && (vertHold - 12) % 4 == 0)) PickMove(0, vdir);
            int hdir = (b & Native.XI_LEFT) != 0 ? -1 : (b & Native.XI_RIGHT) != 0 ? 1 : 0;
            if (hdir == 0) horzHold = 0;
            else if (horzHold++ == 0 || (horzHold > 12 && (horzHold - 12) % 4 == 0)) PickMove(hdir, 0);
            if ((pressed & Native.XI_A) != 0) PickActivate(r, pickCursor);
            else if ((pressed & Native.XI_B) != 0) ClosePicker(); // only the picker: B's release doesn't close the panel
        }

        // The footer's A for the item under the cursor.
        string PickAName(Row r)
        {
            List<PickItem> items = PickItems(r);
            if (pickCursor < 0 || pickCursor >= items.Count) return null;
            switch (items[pickCursor].Kind)
            {
                case PickKind.Tab: return null;
                case PickKind.Mod: return "Switch";
                case PickKind.Fold: return items[pickCursor].Group == pickOpen ? "Fold" : "Open";
                default: return "Choose";
            }
        }

        // Covers the tab strip and the list (the panel's outline and the footer stay).
        void PaintPicker(Graphics g, Row r)
        {
            RectangleF sh = PickSheet;
            using (var br = new SolidBrush(Surface)) g.FillRectangle(br, 1, sh.Y, W - 2, sh.Height);
            List<PickItem> items = PickItems(r);
            PickClampScroll(r);
            PickPage page = r.PickPages[pickPage];

            // title: "M1 (right) acts as" and the current setting in the accent colour
            string title = (r.PickTitle ?? r.Label) + " ", val = r.Value();
            float tx = sh.X + 12, tw = TextW(g, title, f14sb), room = sh.Width - 24 - 44;
            Txt(g, title, f14sb, Text1, new RectangleF(tx, sh.Y + 2, Math.Min(tw + 2, room), 36), StringAlignment.Near);
            if (tw < room) Txt(g, Fit(g, val, f14sb, room - tw), f14sb, Accent, new RectangleF(tx + tw, sh.Y + 2, room - tw, 36), StringAlignment.Near);
            RectangleF x = PickClose;
            Fill(g, Control, x, 8);
            Txt(g, "", fIconSmall, Text2, x, StringAlignment.Center);
            using (var pen = new Pen(Line, 1)) g.DrawLine(pen, sh.X + 12, sh.Y + 40.5f, sh.Right - 12, sh.Y + 40.5f);

            // the page strip
            if (r.PickPages.Count > 1)
            {
                float mid = sh.Y + 42 + 17;
                KeyCap(g, "LB", sh.X + 12, mid);
                KeyCap(g, "RB", sh.Right - 12 - 22, mid);
                for (int i = 0; i < items.Count && items[i].Kind == PickKind.Tab; i++)
                {
                    PickItem it = items[i];
                    bool on = it.Index == pickPage, cur = i == pickCursor;
                    if (cur)
                    {
                        Fill(g, FocusFill, it.R, 8);
                        Stroke(g, Accent, new RectangleF(it.R.X + 1, it.R.Y + 1, it.R.Width - 2, it.R.Height - 2), 7, 2);
                    }
                    Txt(g, r.PickPages[it.Index].Name, on ? f13sb : f13, on ? Text1 : Text2, it.R, StringAlignment.Center);
                    if (on && !cur) Fill(g, Accent, new RectangleF(it.R.X + 10, it.R.Bottom - 3, it.R.Width - 20, 3), 1.5f);
                }
            }

            // the list, clipped to its area
            float listTop = PickListTop(r), view = PickViewH(r);
            GraphicsState st = g.Save();
            g.IntersectClip(new RectangleF(1, listTop, W - 2, view));
            int v = r.PickGet();
            for (int i = 0; i < items.Count; i++)
            {
                PickItem it = items[i];
                if (it.Kind == PickKind.Tab) continue;
                RectangleF c = PickScreen(r, it);
                if (c.Bottom < listTop - 2 || c.Y > listTop + view + 2) continue;
                bool cur = i == pickCursor;
                switch (it.Kind)
                {
                    case PickKind.Heading:
                        Tracked(g, (it.Group < 0 ? "Hold with" : page.Groups[it.Group].Name).ToUpperInvariant(), f11b, Text2, c.X, c.Y + 11, .7f);
                        break;
                    case PickKind.Mod:
                        PaintPickCell(g, c, page.Mods[it.Index], cur, (pickMods & page.ModBits[it.Index]) != 0);
                        break;
                    case PickKind.Fold:
                    {
                        PickGroup grp = page.Groups[it.Group];
                        bool open = it.Group == pickOpen;
                        Fill(g, cur || open ? FocusFill : SurfaceInset, c, 8);
                        if (cur) Stroke(g, Accent, new RectangleF(c.X + 1, c.Y + 1, c.Width - 2, c.Height - 2), 7, 2);
                        Txt(g, grp.Name, f13sb, Text1, new RectangleF(c.X + 12, c.Y, 180, c.Height), StringAlignment.Near);
                        if (grp.Summary != null) Txt(g, grp.Summary, f11, Text2, new RectangleF(c.Right - 36 - 200, c.Y, 200, c.Height), StringAlignment.Far);
                        Txt(g, open ? "" : "", fIconSmall, open ? Accent : Text2, new RectangleF(c.Right - 32, c.Y, 24, c.Height), StringAlignment.Center);
                        break;
                    }
                    case PickKind.Option:
                    {
                        int ov = page.Groups[it.Group].Values[it.Index];
                        bool chosen = v >= 0 && (page.Mods != null ? (v & 0xFF) == ov : v == ov);
                        PaintPickCell(g, c, page.Groups[it.Group].Labels[it.Index], cur, chosen);
                        break;
                    }
                }
            }
            g.Restore(st);
            if (pickContentH > view + 0.5f)
            {
                float th = Math.Max(24, view * view / pickContentH);
                float ty = listTop + (view - th) * (pickScroll / (pickContentH - view));
                Fill(g, LineStrong, new RectangleF(W - 5, ty, 3, th), 1.5f);
            }
        }

        // An option or a switch: the controller's cursor fills it, the current choice (or a switch that is on) is outlined.
        void PaintPickCell(Graphics g, RectangleF c, string text, bool cur, bool chosen)
        {
            if (cur) Fill(g, Accent, c, 8);
            else if (chosen)
            {
                Fill(g, FocusFill, c, 8);
                Stroke(g, Accent, new RectangleF(c.X + .75f, c.Y + .75f, c.Width - 1.5f, c.Height - 1.5f), 8, 1.5f);
            }
            else
            {
                Fill(g, Control, c, 8);
                Stroke(g, ControlStrong, new RectangleF(c.X + .5f, c.Y + .5f, c.Width - 1, c.Height - 1), 8, 1);
            }
            Txt(g, text, cur || chosen ? f13sb : f13, cur ? OnAccent : chosen ? Accent : Text1, c, StringAlignment.Center);
        }

        // ================= painting =================

        static GraphicsPath Round(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        static void Fill(Graphics g, Color c, RectangleF r, float radius)
        {
            using (var b = new SolidBrush(c))
            using (GraphicsPath p = Round(r, radius)) g.FillPath(b, p);
        }

        // Colours (0xRRGGBB) spread evenly from left to right, e.g. a hue track.
        static void FillGradient(Graphics g, int[] stops, RectangleF r, float radius)
        {
            using (var b = new LinearGradientBrush(new RectangleF(r.X - 1, r.Y, r.Width + 2, r.Height), Color.Black, Color.White, LinearGradientMode.Horizontal))
            using (GraphicsPath p = Round(r, radius))
            {
                var blend = new ColorBlend(stops.Length);
                for (int i = 0; i < stops.Length; i++) { blend.Colors[i] = Hex(stops[i]); blend.Positions[i] = i / (float)(stops.Length - 1); }
                b.InterpolationColors = blend;
                g.FillPath(b, p);
            }
        }

        static void Stroke(Graphics g, Color c, RectangleF r, float radius, float width)
        {
            using (var pen = new Pen(c, width))
            using (GraphicsPath p = Round(r, radius)) g.DrawPath(pen, p);
        }

        static float TextW(Graphics g, string t, Font f) { return string.IsNullOrEmpty(t) ? 0 : g.MeasureString(t, f, PointF.Empty, Typo).Width; }

        // Draws one line of text; h = horizontal alignment inside r, vertically centred.
        static void Txt(Graphics g, string t, Font f, Color c, RectangleF r, StringAlignment h)
        {
            if (string.IsNullOrEmpty(t)) return;
            using (var b = new SolidBrush(c))
            using (var sf = (StringFormat)Typo.Clone())
            {
                sf.Alignment = h; sf.LineAlignment = StringAlignment.Center; sf.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString(t, f, b, r, sf);
            }
        }

        // Letter-spaced text (section headers, word mark). Returns the drawn width.
        static float Tracked(Graphics g, string t, Font f, Color c, float x, float yMid, float tracking)
        {
            float start = x, h = f.GetHeight(g);
            using (var b = new SolidBrush(c))
                foreach (char ch in t)
                {
                    string cs = ch.ToString();
                    g.DrawString(cs, f, b, x, yMid - h / 2, Typo);
                    x += TextW(g, cs, f) + tracking;
                }
            return x - start - tracking;
        }

        // The text, shortened with an ellipsis until it is at most w wide.
        static string Fit(Graphics g, string t, Font f, float w)
        {
            if (TextW(g, t, f) <= w) return t;
            int n = t.Length;
            while (n > 1 && TextW(g, t.Substring(0, n) + "…", f) > w) n--;
            return t.Substring(0, n) + "…";
        }

        static float TrackedW(Graphics g, string t, Font f, float tracking)
        {
            float w = 0;
            foreach (char ch in t) w += TextW(g, ch.ToString(), f) + tracking;
            return Math.Max(0, w - tracking);
        }

        float KeyCap(Graphics g, string key, float x, float yMid)
        {
            float w = Math.Max(22, TextW(g, key, f10b) + 8);
            var r = new RectangleF(x, yMid - 9, w, 18);
            Stroke(g, LineStrong, new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1), 5, 1);
            Txt(g, key, f10b, FillC, r, StringAlignment.Center);
            return w;
        }

        // A note: words wrap at width w, and {A} in the text is drawn as that button's key cap, a smaller version of the
        // ones in the footer, so a button never reads as a word. Draws only with a brush; returns the height.
        float NoteText(Graphics g, string text, Brush brush, float x, float y, float w)
        {
            const float lineH = 16, capH = 14;
            float space = TextW(g, " ", f12), cx = 0, cy = 0;
            foreach (string word in text.Split(' '))
            {
                var parts = new List<KeyValuePair<bool, string>>(); // true = a key cap
                for (int i = 0; i < word.Length; )
                {
                    int open = word.IndexOf('{', i), close = open < 0 ? -1 : word.IndexOf('}', open);
                    if (close < 0) { parts.Add(new KeyValuePair<bool, string>(false, word.Substring(i))); break; }
                    if (open > i) parts.Add(new KeyValuePair<bool, string>(false, word.Substring(i, open - i)));
                    parts.Add(new KeyValuePair<bool, string>(true, word.Substring(open + 1, close - open - 1)));
                    i = close + 1;
                }
                float ww = 0;
                foreach (var p in parts) ww += p.Key ? Math.Max(16, TextW(g, p.Value, f10b) + 8) + 2 : TextW(g, p.Value, f12);
                if (cx > 0 && cx + ww > w) { cx = 0; cy += lineH; }
                foreach (var p in parts)
                {
                    float pw = p.Key ? Math.Max(16, TextW(g, p.Value, f10b) + 8) : TextW(g, p.Value, f12);
                    if (brush != null && p.Key)
                    {
                        var cap = new RectangleF(x + cx + 1, y + cy + (lineH - capH) / 2 + 1, pw, capH);
                        Stroke(g, LineStrong, new RectangleF(cap.X + .5f, cap.Y + .5f, cap.Width - 1, cap.Height - 1), 4, 1);
                        Txt(g, p.Value, f10b, FillC, cap, StringAlignment.Center);
                    }
                    else if (brush != null) g.DrawString(p.Value, f12, brush, x + cx, y + cy, Typo);
                    cx += pw + (p.Key ? 2 : 0);
                }
                cx += space;
            }
            return cy + lineH;
        }

        // The panel is drawn into its own back buffer: a DIB that GDI+ renders into directly, copied to the window
        // with BitBlt. (WinForms' double buffering made a new window-sized bitmap for every repaint and drew through
        // a device context, which cost three times the drawing itself.) The buffer is kept between repaints, so a
        // scroll step redraws and copies only the list.
        IntPtr bufDc, bufBitmap, bufOld;
        Bitmap bufImage;
        bool frameDirty = true, bodyDirty;

        void EnsureBuffer()
        {
            Size size = ClientSize;
            if (bufImage != null && bufImage.Size == size) return;
            FreeBuffer();
            var info = new Native.BITMAPINFOHEADER();
            info.biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
            info.biWidth = size.Width; info.biHeight = -size.Height; // top-down
            info.biPlanes = 1; info.biBitCount = 32;
            IntPtr bits;
            bufDc = Native.CreateCompatibleDC(IntPtr.Zero);
            bufBitmap = Native.CreateDIBSection(bufDc, ref info, 0, out bits, IntPtr.Zero, 0);
            if (bufBitmap == IntPtr.Zero) { Native.DeleteDC(bufDc); bufDc = IntPtr.Zero; return; }
            bufOld = Native.SelectObject(bufDc, bufBitmap);
            bufImage = new Bitmap(size.Width, size.Height, size.Width * 4, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, bits);
            frameDirty = true;
        }

        void FreeBuffer()
        {
            if (bufImage != null) { bufImage.Dispose(); bufImage = null; }
            if (bufDc != IntPtr.Zero)
            {
                Native.SelectObject(bufDc, bufOld);
                Native.DeleteObject(bufBitmap);
                Native.DeleteDC(bufDc);
                bufDc = bufBitmap = bufOld = IntPtr.Zero;
            }
        }

        // The list's area in window pixels, snapped inwards to whole pixels so that redrawing it alone never
        // touches the lines above and below it.
        Rectangle BodyPixels()
        {
            int top = (int)Math.Ceiling((bodyTop - 4) * s), bottom = (int)Math.Floor((bodyBottom + 4) * s);
            return new Rectangle(0, top, ClientSize.Width, Math.Max(0, bottom - top));
        }

        // Every Invalidate() in this class means something on the panel changed, and everything is drawn again.
        // Only ScrollTo asks for less: the list alone.
        bool scrolling;

        protected override void OnInvalidated(InvalidateEventArgs e)
        {
            if (scrolling) bodyDirty = true; else frameDirty = true;
            base.OnInvalidated(e);
        }

        void ScrollTo(float y)
        {
            float old = scrollY;
            scrollY = y;
            ClampScroll();
            if (scrollY == old) return;
            scrolling = true;
            try { Invalidate(BodyPixels()); }
            finally { scrolling = false; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            EnsureBuffer();
            if (bufImage == null) { PaintFrame(Prepare(e.Graphics)); return; } // no buffer: draw straight to the window
            if (frameDirty || bodyDirty)
            {
                using (Graphics g = Prepare(Graphics.FromImage(bufImage)))
                {
                    if (frameDirty) PaintFrame(g); else PaintBody(g);
                }
                frameDirty = bodyDirty = false;
            }
            Rectangle c = e.ClipRectangle;
            IntPtr dc = e.Graphics.GetHdc();
            try { Native.BitBlt(dc, c.X, c.Y, c.Width, c.Height, bufDc, c.X, c.Y, Native.SRCCOPY); }
            finally { e.Graphics.ReleaseHdc(dc); }
        }

        Graphics Prepare(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            return g;
        }

        void PaintFrame(Graphics g)
        {
            GraphicsState st = g.Save();
            g.ScaleTransform(s, s);
            g.Clear(Surface);
            Stroke(g, Line, new RectangleF(.5f, .5f, W - 1, H - 1), 16, 1);
            PaintHeader(g);
            PaintTabs(g);
            PaintFooter(g, FocusedRow);
            g.Restore(st);
            PaintBody(g);
            Row pick = PickRow;
            if (pick != null)
            {
                st = g.Save();
                g.ScaleTransform(s, s);
                PaintPicker(g, pick);
                g.Restore(st);
            }
        }

        // The scrolling list and its scroll bar, clipped to BodyPixels.
        void PaintBody(Graphics g)
        {
            GraphicsState st = g.Save();
            g.SetClip(BodyPixels());
            g.ScaleTransform(s, s);
            g.Clear(Surface);
            Stroke(g, Line, new RectangleF(.5f, .5f, W - 1, H - 1), 16, 1); // the panel's outline runs down both sides
            Row focused = FocusedRow;
            foreach (Row r in CurrentTab.Rows)
            {
                float y = bodyTop + r.Y - scrollY;
                if (y + r.H < bodyTop - 4 || y > bodyBottom + 4) continue;
                PaintRow(g, r, new RectangleF(8, y, 424, r.H), r == focused);
            }
            float view = bodyBottom - bodyTop;
            if (contentH > view + 0.5f)
            {
                float th = Math.Max(24, view * view / contentH);
                float ty = bodyTop + (view - th) * (scrollY / (contentH - view));
                Fill(g, LineStrong, new RectangleF(W - 5, ty, 3, th), 1.5f);
            }
            g.Restore(st);
        }

        void PaintHeader(Graphics g)
        {
            // battery (drawn first: the profile chip gets the room this leaves)
            float right = W - 8 - 6, batLeft;
            if (core.BatteryKnown)
            {
                int pct = core.BatteryPercent;
                BatteryIcon(g, right - 26, 8 + 11, pct, core.OnAc);
                string big = pct >= 0 ? pct + "%" : "–";
                string left = core.TimeLeft();
                string small = (core.RemainingMwh / 1000.0).ToString("0.0") + " Wh · " +
                    (core.OnAc ? (core.ChargeMw > 0 ? "charging " + (core.ChargeMw / 1000.0).ToString("0.0") + " W" : "on charger")
                        : left != null ? left + " left" : "measuring");
                float tx = right - 26 - 8;
                Txt(g, big, f15sb, Text1, new RectangleF(tx - 200, 8 + 1, 200, 18), StringAlignment.Far);
                Txt(g, small, f11, Text2, new RectangleF(tx - 220, 8 + 19, 220, 13), StringAlignment.Far);
                batLeft = tx - Math.Max(TextW(g, big, f15sb), TextW(g, small, f11));
            }
            else
            {
                Txt(g, "Battery: no data", f11, Text2, new RectangleF(right - 200, 8, 200, 36), StringAlignment.Far);
                batLeft = right - TextW(g, "Battery: no data", f11);
            }
            float chipMax = Math.Max(150, batLeft - 8 - 8); // the widest the chip may be

            // Profile chip. With an app in front it is the choice of whose settings that app uses: Default (or the
            // game still running behind it) on the left, its own on the right. Long names are cut to what the battery line leaves.
            chipSelector = core.FrontApp != null;
            if (!chipSelector)
            {
                string name = Fit(g, core.ProfileName, f14sb, chipMax - 36 - 10);
                float chipW = 8 + 18 + 8 + Math.Max(TextW(g, "Profile", f11), TextW(g, name, f14sb)) + 10;
                var chip = new RectangleF(8, 8, chipW, 36);
                Fill(g, Hex(0x1A1F24), chip, 10);
                Stroke(g, ControlStrong, new RectangleF(chip.X + .5f, chip.Y + .5f, chip.Width - 1, chip.Height - 1), 10, 1);
                GameIcon(g, chip.X + 10, chip.Y + 9, model.GameActive ? Accent : Text2);
                Txt(g, "Profile", f11, Text2, new RectangleF(chip.X + 36, chip.Y + 4, chip.Width - 40, 13), StringAlignment.Near);
                Txt(g, name, f14sb, model.GameActive ? Accent : Text1, new RectangleF(chip.X + 36, chip.Y + 17, chip.Width - 40, 17), StringAlignment.Near);
            }
            else
            {
                bool own = core.FrontAppOwn;
                bool otherGame = !own && core.ActiveGame != null; // another game with own settings is still running
                string leftName = Fit(g, otherGame ? core.ActiveGame : "Default", f13sb, 70);
                float lw = TextW(g, leftName, f13sb) + 16;
                string rightName = Fit(g, core.FrontApp, f13sb, chipMax - 36 - 4 - 2 - lw - 16);
                float rw = TextW(g, rightName, f13sb) + 16;
                var chip = new RectangleF(8, 8, 36 + lw + 2 + rw + 4, 36);
                Fill(g, chipFocus ? FocusFill : Control, chip, 10);
                if (chipFocus) Stroke(g, Accent, new RectangleF(chip.X + 1, chip.Y + 1, chip.Width - 2, chip.Height - 2), 9, 2);
                else Stroke(g, ControlStrong, new RectangleF(chip.X + .5f, chip.Y + .5f, chip.Width - 1, chip.Height - 1), 10, 1);
                GameIcon(g, chip.X + 10, chip.Y + 9, model.GameActive ? Accent : Text2);
                chipLeft = new RectangleF(chip.X + 36, chip.Y + 4, lw, 28);
                chipRight = new RectangleF(chipLeft.Right + 2, chip.Y + 4, rw, 28);
                // white: Default; blue: a game's own settings, like the labels and tab dots
                Fill(g, own || otherGame ? Accent : Selected, own ? chipRight : chipLeft, 6);
                Txt(g, leftName, f13sb, own ? Text2 : OnAccent, chipLeft, StringAlignment.Center);
                Txt(g, rightName, f13sb, own ? OnAccent : Text2, chipRight, StringAlignment.Center);
            }

            // status block
            var block = new RectangleF(8, 48, 424, 48);
            Fill(g, SurfaceInset, block, 10);
            // the two power readings sit side by side: SoC, whole device, then temperature and fans
            float[] fr = { .8f, 1.1f, .8f, 1.3f };
            const int cpuCell = 2;
            float x = block.X;
            bool hot = core.FanGuardActive;
            // Device draw comes from the battery's discharge rate, so there is no reading on the charger: the cell
            // keeps its title and says why in grey; the charge rate is in the battery line above.
            const int devCell = 1;
            bool devOnCharger = core.BatteryKnown && core.OnAc;
            string devValue = !core.BatteryKnown || core.OnAc || double.IsNaN(core.DeviceWatts) ? null : core.DeviceWatts.ToString("0.0");
            string[] labels = { "SoC", "Device draw", "CPU", "Fans 1 / 2" };
            string[] values =
            {
                double.IsNaN(core.SocWatts) ? null : core.SocWatts.ToString("0"),
                devValue,
                double.IsNaN(core.CpuTempC) ? null : core.CpuTempC.ToString("0"),
                core.Fan1Rpm < 0 && core.Fan2Rpm < 0 ? null : (core.Fan1Rpm < 0 ? "–" : core.Fan1Rpm.ToString()) + " / " + (core.Fan2Rpm < 0 ? "–" : core.Fan2Rpm.ToString()),
            };
            string[] units = { "W", "W", "°C", "rpm" };
            for (int i = 0; i < 4; i++)
            {
                float w = 424 * fr[i] / 4f;
                if (i > 0) using (var pen = new Pen(Line, 1)) g.DrawLine(pen, x + .5f, block.Y, x + .5f, block.Bottom);
                Txt(g, labels[i], f11, Text2, new RectangleF(x + 10, block.Y + 7, w - 12, 13), StringAlignment.Near);
                float vy = block.Y + 7 + 13;
                if (i == devCell && devOnCharger) Txt(g, "on charger", f13, Text3, new RectangleF(x + 10, vy, w - 12, 20), StringAlignment.Near);
                else if (values[i] == null) Txt(g, "–", f15sb, Text3, new RectangleF(x + 10, vy, w - 12, 20), StringAlignment.Near);
                else
                {
                    Color vc = i == cpuCell && hot ? WarnC : Text1;
                    Txt(g, values[i], f15sb, vc, new RectangleF(x + 10, vy, w - 12, 20), StringAlignment.Near);
                    float vw = TextW(g, values[i], f15sb);
                    Txt(g, units[i], f11, i == cpuCell && hot ? WarnC : Text2, new RectangleF(x + 10 + vw + 3, vy + 2, 40, 20), StringAlignment.Near);
                }
                x += w;
            }

            // warning / error lines
            List<Level> lv;
            List<string> banners = Banners(out lv);
            float by = 96;
            for (int i = 0; i < banners.Count; i++)
            {
                by += 4;
                bool err = lv[i] == Level.Error;
                var r = new RectangleF(8, by, 424, 24);
                Fill(g, err ? ErrBg : WarnBg, r, 8);
                Color c = err ? ErrOn : WarnOn;
                if (err) ErrorIcon(g, r.X + 10, r.Y + 6, c); else WarnIcon(g, r.X + 10, r.Y + 6, c);
                Txt(g, banners[i], banners[i].StartsWith("Error ·") ? f12 : f12sb, c, new RectangleF(r.X + 28, r.Y, r.Width - 36, r.Height), StringAlignment.Near);
                by += 24;
            }
        }

        void PaintTabs(Graphics g)
        {
            tabHits.Clear();
            float y = tabsTop, h = 40;
            using (var pen = new Pen(Line, 1)) g.DrawLine(pen, 0, y + h + .5f, W, y + h + .5f);
            // LB / RB send nothing while the controller is captured, so their key caps are left out then
            bool caps = !capture.Running;
            float lbW = Math.Max(22, TextW(g, "LB", f10b) + 8);
            float rbW = Math.Max(22, TextW(g, "RB", f10b) + 8);
            if (caps) { KeyCap(g, "LB", 10, y + h / 2); KeyCap(g, "RB", W - 10 - rbW, y + h / 2); }
            float x0 = 10 + lbW + 2, x1 = W - 10 - rbW - 2;
            float tw = (x1 - x0 - 2 * (tabs.Count - 1)) / tabs.Count;
            for (int i = 0; i < tabs.Count; i++)
            {
                Tab t = tabs[i];
                bool on = t == CurrentTab;
                var r = new RectangleF(x0 + i * (tw + 2), y, tw, h);
                tabHits.Add(new KeyValuePair<RectangleF, string>(r, t.Name));
                if (on && tabFocus)
                {
                    var fr = new RectangleF(r.X, y + 4, r.Width, h - 8);
                    Fill(g, FocusFill, fr, 10);
                    Stroke(g, Accent, new RectangleF(fr.X + 1, fr.Y + 1, fr.Width - 2, fr.Height - 2), 9, 2);
                }
                float nameW = TextW(g, t.Name, f13sb);
                float dot = t.PerGame ? 10 : 0;
                float sx = r.X + (r.Width - nameW - dot) / 2;
                if (t.PerGame)
                    using (var b = new SolidBrush(model.GameActive ? Accent : LineStrong)) g.FillEllipse(b, sx, y + h / 2 - 2.5f, 5, 5); // grey: Default, blue: a game's own settings
                Txt(g, t.Name, f13sb, on ? Text1 : Text2, new RectangleF(sx + dot, y, nameW + 2, h), StringAlignment.Near);
                if (on && !tabFocus) Fill(g, Accent, new RectangleF(r.X + 6, y + h - 2, r.Width - 12, 3), 1.5f);
            }
        }

        static readonly string Version = Application.ProductVersion;

        void PaintFooter(Graphics g, Row focused)
        {
            float y = H - 28;
            using (var pen = new Pen(Line, 1)) g.DrawLine(pen, 0, y + .5f, W, y + .5f);
            float mid = y + 14;
            var hints = new List<KeyValuePair<string, string>>();
            if (focused != null || tabFocus || chipFocus) hints.Add(new KeyValuePair<string, string>("↕", "Move"));
            if (tabFocus) hints.Add(new KeyValuePair<string, string>("↔", "Tab"));
            if (chipFocus) { hints.Add(new KeyValuePair<string, string>("↔", "Change")); hints.Add(new KeyValuePair<string, string>("A", "Switch")); }
            if (focused != null && focused.HasValue && focused.IsEnabled && !focused.Locked) hints.Add(new KeyValuePair<string, string>("↔", "Change"));
            if (focused != null && focused.Type == RowType.Buttons && Array.FindAll(focused.Pills, p => p.IsEnabled).Length > 1) hints.Add(new KeyValuePair<string, string>("↔", "Choose"));
            string a = ANameFor(focused);
            if (a != null) hints.Add(new KeyValuePair<string, string>("A", a));
            hints.Add(new KeyValuePair<string, string>("B", "Close"));
            Row pick = PickRow;
            if (pick != null)
            {
                hints.Clear();
                hints.Add(new KeyValuePair<string, string>("↕↔", "Move"));
                if (pick.PickPages.Count > 1) hints.Add(new KeyValuePair<string, string>("LB RB", "Tab"));
                string pa = PickAName(pick);
                if (pa != null) hints.Add(new KeyValuePair<string, string>("A", pa));
                hints.Add(new KeyValuePair<string, string>("B", "Back"));
            }
            float x = W - 12;
            for (int i = hints.Count - 1; i >= 0; i--)
            {
                float tw = TextW(g, hints[i].Value, f11);
                float kw = Math.Max(22, TextW(g, hints[i].Key, f10b) + 8);
                x -= tw;
                Txt(g, hints[i].Value, f11, Text2, new RectangleF(x, y, tw + 2, 28), StringAlignment.Near);
                x -= 5 + kw;
                KeyCap(g, hints[i].Key, x, mid);
                x -= 12;
            }
            float nx = 12 + Tracked(g, "TDPAL", f11b, Text2, 12, mid, .9f) + 6;
            if (nx + TextW(g, Version, f11) <= x) Txt(g, Version, f11, Text3, new RectangleF(nx, y, x - nx + 2, 28), StringAlignment.Near); // dropped when the hints need the room
        }

        void PaintRow(Graphics g, Row r, RectangleF b, bool focused)
        {
            bool dis = !r.IsEnabled;
            bool warn = r.IsWarn;
            if (focused && r.Focusable && r.Type != RowType.Buttons) // a Buttons row shows focus on its chosen pill
            {
                Fill(g, FocusFill, b, 10);
                Stroke(g, Accent, new RectangleF(b.X + 1, b.Y + 1, b.Width - 2, b.Height - 2), 9, 2);
            }
            Color label = dis ? TextDis : Text1;
            Color sub = dis ? TextDis : Text2;
            float inner = 12;
            switch (r.Type)
            {
                case RowType.Section:
                {
                    float mid = b.Bottom - 5 - 7;
                    Tracked(g, r.Label.ToUpperInvariant(), f11b, Text2, b.X + inner, mid, .7f);
                    string scope = r.Scope != null ? r.Scope() : null;
                    if (scope != null)
                    {
                        Level lv = r.ScopeLevel != null ? r.ScopeLevel() : Level.Normal;
                        Color c = lv == Level.Warn ? WarnC : lv == Level.Error ? Err : lv == Level.Accent ? Accent : Text2;
                        float tw = TextW(g, scope, f11);
                        float tx = b.Right - inner - tw;
                        Txt(g, scope, Px11Semibold, c, new RectangleF(tx - 2, mid - 8, tw + 4, 16), StringAlignment.Far);
                        if (lv == Level.Warn) WarnIcon(g, tx - 18, mid - 6, c);
                        else if (lv == Level.Error) ErrorIcon(g, tx - 18, mid - 6, c);
                    }
                    break;
                }
                case RowType.Divider:
                {
                    float ly = (float)Math.Floor(b.Y + b.Height / 2) + .5f;
                    using (var pen = new Pen(Line, 1)) g.DrawLine(pen, b.X + inner, ly, b.Right - inner, ly);
                    break;
                }
                case RowType.Note:
                {
                    Level lv = r.ValueLevel != null ? r.ValueLevel() : Level.Normal;
                    Color c = lv == Level.Warn ? WarnC : lv == Level.Error ? Err : Text2;
                    InfoIcon(g, b.X + inner, b.Y + 6, c);
                    using (var br = new SolidBrush(c)) NoteText(g, r.Label, br, b.X + inner + 18, b.Y + 4, b.Width - 2 * inner - 18);
                    break;
                }
                case RowType.Info:
                {
                    Txt(g, r.Label, f13, Text2, new RectangleF(b.X + inner, b.Y, 260, b.Height), StringAlignment.Near);
                    Level lv = r.ValueLevel();
                    Color c = lv == Level.Ok ? Ok : lv == Level.Warn ? WarnC : lv == Level.Error ? Err : Text1;
                    Txt(g, r.Value(), f13sb, c, new RectangleF(b.Right - inner - 150, b.Y, 150, b.Height), StringAlignment.Far);
                    break;
                }
                case RowType.Toggle:
                {
                    var sw = new RectangleF(b.Right - inner - 44, b.Y + (b.Height - 24) / 2, 44, 24);
                    bool busy = r.Busy != null && r.Busy();
                    bool on = r.On();
                    string state = busy ? (r.BusyText != null ? r.BusyText() : "Working…") : (r.Sub != null ? r.Sub() : null) ?? (on ? "On" : "Off");
                    Color sc = busy ? Accent : (r.Sub != null && r.Sub() != null) ? Err : (on && focused ? Text1 : sub);
                    float stW = TextW(g, state, f12);
                    float lw = sw.X - 12 - stW - 8 - (b.X + inner);
                    if (r.Hint != null) // label over a grey description, as on the prominent sliders
                    {
                        Txt(g, r.Label, f14, label, new RectangleF(b.X + inner, b.Y + b.Height / 2 - 18, lw, 18), StringAlignment.Near);
                        Txt(g, r.Hint, f12, sub, new RectangleF(b.X + inner, b.Y + b.Height / 2 + 1, lw, 16), StringAlignment.Near);
                    }
                    else Txt(g, r.Label, f14, label, new RectangleF(b.X + inner, b.Y, lw, b.Height), StringAlignment.Near);
                    Txt(g, state, f12, sc, new RectangleF(sw.X - 8 - stW - 2, b.Y, stW + 4, b.Height), StringAlignment.Far);
                    PaintSwitch(g, sw, on, busy, dis);
                    break;
                }
                case RowType.Action:
                {
                    float bw = TextW(g, r.Button, f13sb) + 28;
                    var btn = new RectangleF(b.Right - inner - bw, b.Y + (b.Height - 32) / 2, bw, 32);
                    Txt(g, r.Label, f14, label, new RectangleF(b.X + inner, b.Y, btn.X - 12 - b.X - inner, b.Height), StringAlignment.Near);
                    Fill(g, focused ? Accent : Control, btn, 8);
                    if (!focused) Stroke(g, ControlStrong, new RectangleF(btn.X + .5f, btn.Y + .5f, btn.Width - 1, btn.Height - 1), 8, 1);
                    Txt(g, r.Button, f13sb, focused ? OnAccent : dis ? TextDis : Text1, btn, StringAlignment.Center);
                    break;
                }
                case RowType.Choice: // the value in a box with a down chevron; A opens the grid
                {
                    string val = r.Value();
                    float bw = Math.Min(240, TextW(g, val, f13sb) + 14 + 30);
                    var btn = new RectangleF(b.Right - inner - bw, b.Y + (b.Height - 32) / 2, bw, 32);
                    Txt(g, r.Label, f14, label, new RectangleF(b.X + inner, b.Y, btn.X - 12 - b.X - inner, b.Height), StringAlignment.Near);
                    Fill(g, Control, btn, 8);
                    Stroke(g, ControlStrong, new RectangleF(btn.X + .5f, btn.Y + .5f, btn.Width - 1, btn.Height - 1), 8, 1);
                    Txt(g, Fit(g, val, f13sb, btn.Width - 14 - 30), f13sb, dis ? TextDis : Text1, new RectangleF(btn.X + 14, btn.Y, btn.Width - 14 - 28, btn.Height), StringAlignment.Near);
                    Txt(g, "", fIconSmall, dis ? TextDis : Text2, new RectangleF(btn.Right - 28, btn.Y, 20, btn.Height), StringAlignment.Center);
                    break;
                }
                case RowType.Segment:
                {
                    RectangleF bar;
                    if (r.Stacked)
                    {
                        float top = b.Y + (b.Height - (17 + 7 + 32)) / 2;
                        string hint = r.Sub != null ? r.Sub() : null;
                        Txt(g, r.Label, f14, label, new RectangleF(b.X + inner, top, hint != null ? 200 : b.Width - 2 * inner, 17), StringAlignment.Near);
                        if (hint != null) Txt(g, hint, f12, sub, new RectangleF(b.Right - inner - 260, top, 260, 17), StringAlignment.Far);
                        bar = new RectangleF(b.X + inner, top + 17 + 7, b.Width - 2 * inner, 32);
                    }
                    else
                    {
                        Txt(g, r.Label, f14, label, new RectangleF(b.X + inner, b.Y, 128, b.Height), StringAlignment.Near);
                        float x = b.X + inner + 128 + 12;
                        bar = new RectangleF(x, b.Y + (b.Height - 32) / 2, b.Right - inner - x, 32);
                    }
                    PaintSegments(g, r, bar, focused, dis, warn);
                    break;
                }
                case RowType.Slider:
                    PaintSlider(g, r, b, focused, dis, warn);
                    break;
                case RowType.Buttons:
                    PaintPills(g, r, b, focused);
                    break;
            }
        }

        // Buttons row: equal pills across the row (no row highlight of its own: the chosen pill carries the focus).
        RectangleF PillRect(Row r, RectangleF b, int i)
        {
            float inner = 12, gap = 8, n = r.Pills.Length;
            float w = (b.Width - 2 * inner - gap * (n - 1)) / n;
            return new RectangleF(b.X + inner + i * (w + gap), b.Y + (b.Height - 40) / 2, w, 40);
        }

        void PaintPills(Graphics g, Row r, RectangleF b, bool focused)
        {
            int cur = PillIndex(r);
            for (int i = 0; i < r.Pills.Length; i++)
            {
                Pill p = r.Pills[i];
                RectangleF pr = PillRect(r, b, i);
                bool en = p.IsEnabled, alert = en && p.Alert != null && p.Alert();
                bool chosen = focused && i == cur && en;
                Color bg = alert ? ErrBg : Control;
                Color fg = !en ? Text3 : alert ? ErrOn : Text1;
                if (chosen) { bg = alert ? Err : Accent; fg = OnAccent; }
                Fill(g, bg, pr, 10);
                if (!chosen && en) Stroke(g, alert ? Err : Line, new RectangleF(pr.X + .5f, pr.Y + .5f, pr.Width - 1, pr.Height - 1), 10, 1);
                // icon and text centred together; the text is cut to fit
                string text = p.Text();
                float iw = 18, sp = 7;
                float maxT = pr.Width - 20 - iw - sp;
                if (TextW(g, text, f13sb) > maxT)
                    while (text.Length > 2 && TextW(g, text + "…", f13sb) > maxT) text = text.Substring(0, text.Length - 1);
                if (text != p.Text()) text += "…";
                float tw = TextW(g, text, f13sb);
                float x = pr.X + (pr.Width - (iw + sp + tw)) / 2;
                Txt(g, p.Icon().ToString(), fIconSmall, fg, new RectangleF(x - 1, pr.Y, iw + 2, pr.Height), StringAlignment.Center);
                Txt(g, text, f13sb, fg, new RectangleF(x + iw + sp - 1, pr.Y, tw + 4, pr.Height), StringAlignment.Near);
            }
        }

        Font px11sb;
        Font Px11Semibold { get { return px11sb ?? (px11sb = Px("Segoe UI Semibold", 11, FontStyle.Regular)); } }

        void PaintSegments(Graphics g, Row r, RectangleF bar, bool focused, bool dis, bool warn)
        {
            Fill(g, Control, bar, 8);
            if (warn) Stroke(g, WarnC, new RectangleF(bar.X + .5f, bar.Y + .5f, bar.Width - 1, bar.Height - 1), 8, 1);
            int n = r.Options.Length, sel = r.Selected();
            float w = (bar.Width - 4 - 2 * (n - 1)) / n;
            for (int i = 0; i < n; i++)
            {
                var seg = new RectangleF(bar.X + 2 + i * (w + 2), bar.Y + 2, w, 28);
                bool on = i == sel;
                if (on)
                {
                    Color fill = dis ? ControlStrong : warn ? WarnC : focused ? Accent : Selected;
                    Fill(g, fill, seg, 6);
                }
                Color tc = on ? (dis ? Text3 : OnAccent) : (dis ? TextDis : Text2);
                Txt(g, r.Options[i], f13sb, tc, seg, StringAlignment.Center);
            }
        }

        void PaintSwitch(Graphics g, RectangleF sw, bool on, bool busy, bool dis)
        {
            Color bg = dis ? Control : busy ? ControlStrong : on ? Accent : ControlStrong;
            Fill(g, bg, sw, 12);
            if (busy)
            {
                float a = (Environment.TickCount / 100 % 12) * 30f;
                using (var pen = new Pen(Accent, 2)) g.DrawArc(pen, sw.X + 13, sw.Y + 3, 18, 18, a, 270);
                return;
            }
            float kx = on ? sw.X + 23 : sw.X + 3;
            using (var b = new SolidBrush(on && !dis ? OnAccent : FillC)) g.FillEllipse(b, kx, sw.Y + 3, 18, 18);
        }

        void PaintSlider(Graphics g, Row r, RectangleF b, bool focused, bool dis, bool warn)
        {
            float inner = 12;
            bool adjusting = focused && (dragRow == r || Environment.TickCount - adjustUntil < 0);
            bool muted = r.Muted != null && r.Muted();
            // icon (optional) and label (prominent: label over sub)
            var lr = new RectangleF(b.X + inner, b.Y, 128, b.Height);
            if (r.Icon != null)
            {
                Color ic = dis ? TextDis : muted ? Text3 : focused ? Accent : Text2;
                Txt(g, r.Icon().ToString(), fIcon, ic, new RectangleF(lr.X - 1, b.Y, 22, b.Height), StringAlignment.Center);
                lr = new RectangleF(lr.X + 30, b.Y, 128 - 30, b.Height);
            }
            if (r.Prominent && r.Sub != null)
            {
                Txt(g, r.Label, f14, dis ? TextDis : Text1, new RectangleF(lr.X, b.Y + b.Height / 2 - 18, lr.Width, 18), StringAlignment.Near);
                Txt(g, r.Sub(), f12, dis ? TextDis : Text2, new RectangleF(lr.X, b.Y + b.Height / 2 + 1, lr.Width, 16), StringAlignment.Near);
            }
            else Txt(g, r.Label, f14, dis ? TextDis : Text1, lr, StringAlignment.Near);

            string err = r.ErrorText != null ? r.ErrorText() : null;
            float valW = err != null ? 84 : 56;
            var val = new RectangleF(b.Right - inner - valW, b.Y + b.Height / 2 - 12, valW, 24);
            float tx0 = b.X + inner + 128 + 12, tx1 = val.X - 12;
            int[] grad = r.Gradient != null && !dis ? r.Gradient() : null;
            float th = grad != null ? 12 : r.Prominent ? 8 : 6;
            var trk = new RectangleF(tx0, b.Y + b.Height / 2 - th / 2, tx1 - tx0, th);
            if (grad != null) FillGradient(g, grad, trk, th / 2);
            else Fill(g, Track, trk, th / 2);
            if (err != null)
            {
                Txt(g, err, f12, Err, val, StringAlignment.Far);
                return;
            }

            int positions = SliderPositions(r);
            int v = SliderValue(r);
            float frac = positions > r.Min ? (v - r.Min) / (float)(positions - r.Min) : 0;
            frac = Math.Max(0, Math.Min(1, frac));
            bool off = r.OffEnd && r.Get() == 0;
            Color fill = dis || muted ? LineStrong : warn ? WarnC : focused ? Accent : FillC;
            if (!off && frac > 0 && grad == null) Fill(g, fill, new RectangleF(trk.X, trk.Y, trk.Width * frac, th), th / 2);
            if (r.Floor != null)
            {
                float ff = (r.Floor() - r.Min) / (float)Math.Max(1, positions - r.Min);
                Fill(g, Text3, new RectangleF(trk.X + trk.Width * ff - 1, trk.Y + th / 2 - 7, 2, 14), 1);
            }
            if (r.OffEnd)
            {
                float cx = trk.Right, cy = trk.Y + th / 2;
                using (var bb = new SolidBrush(Surface)) g.FillEllipse(bb, cx - 5, cy - 5, 10, 10);
                using (var pen = new Pen(Text3, 2)) g.DrawEllipse(pen, cx - 4, cy - 4, 8, 8);
            }
            float tcx = trk.X + trk.Width * frac, tcy = trk.Y + th / 2;
            float knob = adjusting ? 24 : 18;
            if (adjusting) using (var halo = new SolidBrush(Color.FromArgb(89, Accent))) g.FillEllipse(halo, tcx - knob / 2 - 5, tcy - knob / 2 - 5, knob + 10, knob + 10);
            using (var bb = new SolidBrush(dis ? LineStrong : Text1)) g.FillEllipse(bb, tcx - knob / 2, tcy - knob / 2, knob, knob);
            if (grad != null) // a dark ring: the knob stays visible on the light end of a colour track
                using (var pen = new Pen(Color.FromArgb(150, 0, 0, 0), 1.5f)) g.DrawEllipse(pen, tcx - knob / 2, tcy - knob / 2, knob, knob);

            string text = off ? "Off" : muted ? "Muted" : r.Format != null ? r.Format(v) : v + r.Unit;
            if (adjusting && !muted)
            {
                Fill(g, Accent, val, 6);
                Txt(g, text, f14sb, OnAccent, val, StringAlignment.Center);
            }
            else Txt(g, text, f14sb, dis ? TextDis : muted ? Text2 : warn ? WarnC : Text1, val, StringAlignment.Far);
        }

        // ---- icons (logical px) ----
        static void GameIcon(Graphics g, float x, float y, Color c)
        {
            using (var pen = new Pen(c, 1.5f))
            {
                using (GraphicsPath p = Round(new RectangleF(x + 1.5f, y + 5, 15, 9), 4)) g.DrawPath(pen, p);
                g.DrawLine(pen, x + 5, y + 9.5f, x + 8, y + 9.5f);
                g.DrawLine(pen, x + 6.5f, y + 8, x + 6.5f, y + 11);
            }
            using (var b = new SolidBrush(c)) g.FillEllipse(b, x + 11.2f, y + 8.7f, 1.6f, 1.6f);
        }

        void BatteryIcon(Graphics g, float x, float y, int pct, bool charging)
        {
            Stroke(g, Text2, new RectangleF(x + .75f, y + .75f, 21.5f, 12.5f), 3, 1.5f);
            Fill(g, Text2, new RectangleF(x + 23.5f, y + 4.5f, 2, 5), 1);
            if (charging)
            {
                PointF[] bolt = { new PointF(x + 12.5f, y + 2.5f), new PointF(x + 8.5f, y + 7.5f), new PointF(x + 11.5f, y + 7.5f),
                                  new PointF(x + 10.5f, y + 11.5f), new PointF(x + 14.5f, y + 6.5f), new PointF(x + 11.5f, y + 6.5f) };
                using (var b = new SolidBrush(Text1)) g.FillPolygon(b, bolt);
            }
            else if (pct > 0)
            {
                Color c = pct <= 15 ? Err : Text1;
                Fill(g, c, new RectangleF(x + 3, y + 3, Math.Max(2, 16 * pct / 100f), 8), 1.5f);
            }
        }

        static void WarnIcon(Graphics g, float x, float y, Color c)
        {
            using (var pen = new Pen(c, 1.4f))
            {
                g.DrawPolygon(pen, new[] { new PointF(x + 6, y + 1.5f), new PointF(x + 11, y + 10.5f), new PointF(x + 1, y + 10.5f) });
                g.DrawLine(pen, x + 6, y + 5, x + 6, y + 7.6f);
                g.DrawLine(pen, x + 6, y + 9, x + 6, y + 9.3f);
            }
        }

        static void ErrorIcon(Graphics g, float x, float y, Color c)
        {
            using (var pen = new Pen(c, 1.4f))
            {
                g.DrawEllipse(pen, x + 1, y + 1, 10, 10);
                g.DrawLine(pen, x + 6, y + 3.2f, x + 6, y + 6.6f);
                g.DrawLine(pen, x + 6, y + 8.4f, x + 6, y + 8.7f);
            }
        }

        static void InfoIcon(Graphics g, float x, float y, Color c)
        {
            using (var pen = new Pen(c, 1.3f))
            {
                g.DrawEllipse(pen, x + 1, y + 1, 10, 10);
                g.DrawLine(pen, x + 6, y + 5.5f, x + 6, y + 8.5f);
                g.DrawLine(pen, x + 6, y + 3.4f, x + 6, y + 3.8f);
            }
        }

        // ================= input: keyboard (only if the panel ever has focus) =================

        bool loggedKeyPath;

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (capture.Running && !loggedKeyPath && keyData >= Keys.Left && keyData <= Keys.Down)
            {
                loggedKeyPath = true; // PadCapture's hook normally swallows these first
                AppLog.Write("controller capture: arrow keys arrive as key messages");
            }
            if (PickRow != null)
                switch (keyData)
                {
                    case Keys.Up: PickMove(0, -1); return true;
                    case Keys.Down: PickMove(0, 1); return true;
                    case Keys.Left: PickMove(-1, 0); return true;
                    case Keys.Right: PickMove(1, 0); return true;
                    case Keys.Enter:
                    case Keys.Space: PickActivate(PickRow, pickCursor); return true;
                    case Keys.Escape: ClosePicker(); return true;
                    case Keys.PageUp: SetPickPage(PickRow, pickPage - 1, false); return true;
                    case Keys.PageDown: SetPickPage(PickRow, pickPage + 1, false); return true;
                }
            switch (keyData)
            {
                case Keys.Up: MoveFocus(-1); return true;
                case Keys.Down: MoveFocus(1); return true;
                case Keys.Left: Horizontal(-1); return true;
                case Keys.Right: Horizontal(1); return true;
                case Keys.PageUp: SwitchTab(-1); return true;
                case Keys.PageDown: SwitchTab(1); return true;
                case Keys.Enter:
                case Keys.Space: PressAFocused(); return true;
                case Keys.Escape: HidePanel(); return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ================= input: touch / mouse =================

        PointF Logical(Point p) { return new PointF(p.X / s, p.Y / s); }

        Row RowAt(PointF p)
        {
            if (p.Y < bodyTop || p.Y > bodyBottom || p.X < 8 || p.X > 432) return null;
            float cy = p.Y - bodyTop + scrollY;
            foreach (Row r in CurrentTab.Rows) if (cy >= r.Y && cy < r.Y + r.H) return r;
            return null;
        }

        RectangleF TrackRect(Row r)
        {
            float valW = 56, inner = 12;
            float x0 = 8 + inner + 128 + 12, x1 = 432 - inner - valW - 12;
            return new RectangleF(x0, 0, x1 - x0, 0);
        }

        void SliderFromX(Row r, float x)
        {
            RectangleF t = TrackRect(r);
            int positions = SliderPositions(r);
            float frac = Math.Max(0, Math.Min(1, (x - t.X) / Math.Max(1, t.Width)));
            int v = r.Min + (int)Math.Round(frac * (positions - r.Min) / r.Step) * r.Step;
            int lo = r.Floor != null ? Math.Max(r.Min, r.Floor()) : r.Min;
            r.Set(Math.Max(lo, Math.Min(positions, v)));
        }

        RectangleF SegmentBar(Row r)
        {
            if (r.Stacked)
            {
                float top = r.Y + (r.H - 56) / 2 + 24;
                return new RectangleF(8 + 12, top, 424 - 24, 32);
            }
            float x = 8 + 12 + 128 + 12;
            return new RectangleF(x, r.Y, 432 - 12 - x, r.H);
        }

        // Touch is read from pointer messages, which arrive the moment the finger lands and for every move. Left to
        // Windows, a touch becomes mouse messages only once Windows has ruled out press-and-hold and its own pan
        // gesture: a drag that starts slowly then moves nothing for a noticeable moment. A handled pointer message
        // produces no mouse message, so nothing arrives twice. One finger at a time; a real mouse uses OnMouse*.
        int touchId = -1;

        bool TouchPointer(ref Message m)
        {
            const int WM_POINTERUPDATE = 0x0245, WM_POINTERDOWN = 0x0246, WM_POINTERUP = 0x0247; // 0x024C = WM_POINTERCAPTURECHANGED
            int id = (int)((long)m.WParam & 0xFFFF), type;
            if (!Native.GetPointerType((uint)id, out type) || type != 2 /* PT_TOUCH */) return false;
            long lp = (long)m.LParam;
            PointF p = Logical(PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF))));
            if (m.Msg == WM_POINTERDOWN) { if (touchId < 0) { touchId = id; PressAt(p, true); } }
            else if (id != touchId) { }
            else if (m.Msg == WM_POINTERUPDATE) DragTo(p);
            else { touchId = -1; if (m.Msg != WM_POINTERUP) tapId = null; Release(); } // a touch taken away is not a tap
            m.Result = IntPtr.Zero;
            return true;
        }

        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); PressAt(Logical(e.Location), false); }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if ((e.Button & MouseButtons.Left) != 0) DragTo(Logical(e.Location)); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Release(); }

        // A mouse press acts at once. A finger acts when it lifts without having dragged (a tap), so that a scroll or
        // a slider drag can start on any row without pressing it.
        bool fingerDown; // a press on the list (mouse or finger) is under way
        string tapId;

        void PressAt(PointF p, bool touch)
        {
            fingerDown = false; tapId = null;
            if (PickRow != null) // a mouse picks at once, a finger when it lifts
            {
                dragRow = null; dragDecided = false; dragScroll = false;
                fingerDown = true; dragStart = p; pickScrollStart = pickScroll; pickDragging = false;
                if (!touch) { fingerDown = false; PickTapAt(p); }
                return;
            }
            if (chipSelector && (chipLeft.Contains(p) || chipRight.Contains(p))) { core.SetOwnSettings(chipRight.Contains(p)); return; }
            foreach (var t in tabHits)
                if (t.Key.Contains(p))
                {
                    int i = tabs.FindIndex(x => x.Name == t.Value), cur = tabs.IndexOf(CurrentTab);
                    if (i >= 0 && i != cur) SwitchTab(i - cur);
                    return;
                }
            Row r = RowAt(p);
            fingerDown = true;
            dragStart = p; dragStartScroll = scrollY; dragDecided = false; dragScroll = false; dragRow = null;
            if (r == null || !r.Focusable) return;
            if (!touch) { Activate(r, p); return; }
            tapId = r.Id;
            if (r.Type == RowType.Slider) dragRow = r;
        }

        void Activate(Row r, PointF p)
        {
            tabFocus = false; chipFocus = false;
            focusByTab[CurrentTab.Name] = r.Id;
            if (r.Type == RowType.Slider && r.IconTap != null && p.X < 8 + 12 + 30)
            {
                dragRow = null; // a tap on the icon (volume: mute) is not a drag
                r.IconTap();
            }
            else if (r.Type == RowType.Slider)
            {
                dragRow = r;
                RectangleF t = TrackRect(r);
                if (p.X >= t.X - 12 && p.X <= t.Right + 12 && !r.Locked) { SliderFromX(r, p.X); dragDecided = true; } // tap on the track jumps
            }
            else if (r.Type == RowType.Segment && !r.Locked)
            {
                RectangleF bar = SegmentBar(r);
                float cy = p.Y - bodyTop + scrollY;
                if (p.X >= bar.X && p.X <= bar.Right && (!r.Stacked || cy >= bar.Y - 12))
                {
                    int n = r.Options.Length;
                    int idx = (int)((p.X - bar.X) / (bar.Width / n));
                    r.Select(Math.Max(0, Math.Min(n - 1, idx)));
                }
            }
            else if (r.Type == RowType.Buttons)
            {
                var b = new RectangleF(8, r.Y, 424, r.H);
                float cy = p.Y - bodyTop + scrollY;
                for (int i = 0; i < r.Pills.Length; i++)
                    if (PillRect(r, b, i).Contains(p.X, cy)) { PressPill(r, i); return; }
            }
            else PressA(r);
            Invalidate();
        }

        void DragTo(PointF p)
        {
            if (!fingerDown) return;
            Row pick = PickRow;
            if (pick != null) // a drag scrolls the list and is not a tap
            {
                if (!pickDragging && (Math.Abs(p.X - dragStart.X) > 8 || Math.Abs(p.Y - dragStart.Y) > 8)) pickDragging = true;
                if (pickDragging) { pickScroll = pickScrollStart - (p.Y - dragStart.Y); PickClampScroll(pick); Invalidate(); }
                return;
            }
            float dx = p.X - dragStart.X, dy = p.Y - dragStart.Y;
            if (!dragDecided && (Math.Abs(dx) > 8 || Math.Abs(dy) > 8))
            {
                dragDecided = true;
                tapId = null;
                dragScroll = Math.Abs(dy) > Math.Abs(dx) || dragRow == null;
                if (dragScroll) dragRow = null;
                else { tabFocus = false; chipFocus = false; focusByTab[CurrentTab.Name] = dragRow.Id; }
            }
            if (dragScroll) ScrollTo(dragStartScroll - dy);
            else if (dragRow != null && dragDecided && !dragRow.Locked)
            {
                SliderFromX(dragRow, p.X);
                Invalidate();
            }
        }

        void Release()
        {
            if (PickRow != null)
            {
                if (fingerDown && !pickDragging) PickTapAt(dragStart);
                fingerDown = false; tapId = null; pickDragging = false;
                Invalidate();
                return;
            }
            if (fingerDown && tapId != null && !dragDecided)
            {
                Row r = RowAt(dragStart);
                if (r != null && r.Focusable && r.Id == tapId) Activate(r, dragStart);
            }
            fingerDown = false; tapId = null;
            if (dragRow != null) adjustUntil = Environment.TickCount + 400;
            dragRow = null;
            dragScroll = false;
            Invalidate();
        }

        // ================= input: controller =================

        void PadTick(object sender, EventArgs e)
        {
            // tap or click outside the panel closes it
            bool mouseDown = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0;
            if (mouseDown && !prevMouseDown && !Bounds.Contains(Cursor.Position))
            {
                prevMouseDown = mouseDown;
                outsideHideAt = DateTime.UtcNow;
                HidePanel();
                return;
            }
            prevMouseDown = mouseDown;

            // While PadCapture holds the controller, XInput is frozen at its last report: only the capture counts.
            ushort b = capture.Running ? (ushort)(capture.Poll() | ReadPad(!capture.Active)) : ReadPad(true);
            if (ignoreFirstPoll) { prevButtons = b; ignoreFirstPoll = false; return; }
            ushort pressed = (ushort)(b & ~prevButtons);
            prevButtons = b;
            if (PickRow != null) { PickPad(b, pressed); return; }
            pickId = null; // its row went away

            if ((pressed & Native.XI_LB) != 0) SwitchTab(-1);
            if ((pressed & Native.XI_RB) != 0) SwitchTab(1);

            // up/down: repeat after 400 ms, then every 120 ms
            int vdir = (b & Native.XI_UP) != 0 ? -1 : (b & Native.XI_DOWN) != 0 ? 1 : 0;
            if (vdir == 0) vertHold = 0;
            else if (vertHold++ == 0 || (vertHold > 12 && (vertHold - 12) % 4 == 0)) MoveFocus(vdir);

            // left/right: sliders repeat after 400 ms every 80 ms, every ~40 ms after 1.5 s; others don't repeat
            int hdir = (b & Native.XI_LEFT) != 0 ? -1 : (b & Native.XI_RIGHT) != 0 ? 1 : 0;
            Row f = FocusedRow;
            if (hdir == 0) horzHold = 0;
            else
            {
                int n = horzHold++;
                bool fire = n == 0 || (f != null && f.Type == RowType.Slider && n > 12 && (n > 45 || n % 2 == 0));
                if (fire) Horizontal(hdir);
                if (f != null && f.Type == RowType.Slider) adjustUntil = Environment.TickCount + 400;
            }

            if ((pressed & Native.XI_A) != 0) PressAFocused();
            // B closes when it is let go: the game gets the foreground back with no button held
            if ((pressed & Native.XI_B) != 0) closeOnRelease = true;
            if (closeOnRelease && (b & Native.XI_B) == 0) { HidePanel(); return; }

            // animations: busy spinner, adjusting thumb settling back
            if (Environment.TickCount - adjustUntil < 100 || AnyBusy()) Invalidate();
        }

        bool AnyBusy()
        {
            foreach (Row r in CurrentTab.Rows) if (r.Busy != null && r.Busy()) return true;
            return false;
        }

        // Every connected controller counts (the built-in one and others), but only the slots PadWatcher knows to be
        // in use are read: an empty slot costs ~0.2 ms a read. builtin false: the built-in controller is in Desktop
        // mode (PadCapture) and its XInput state is frozen.
        ushort ReadPad(bool builtin)
        {
            ushort all = 0;
            for (int user = 0; user < 4; user++)
            {
                if (!pads.IsConnected(user) || (!builtin && pads.IsBuiltin(user))) continue;
                Native.XINPUT_STATE st;
                if (Native.XInputGetState(user, out st) != 0) { pads.Lost(user); continue; }
                ushort b = st.Gamepad.wButtons;
                if (st.Gamepad.sThumbLY > 16384) b |= Native.XI_UP;      // past 50 %
                if (st.Gamepad.sThumbLY < -16384) b |= Native.XI_DOWN;
                if (st.Gamepad.sThumbLX < -16384) b |= Native.XI_LEFT;
                if (st.Gamepad.sThumbLX > 16384) b |= Native.XI_RIGHT;
                all |= b;
            }
            return all;
        }

        // The combination held on another controller (PadWatcher): opens the panel, or closes it.
        void OtherPadCombo(int user)
        {
            if (screenOff) return;
            if (Visible) { HidePanel(); return; }
            AppLog.Write("panel opened from the controller in XInput slot " + user);
            openedByOtherPad = true;
            ShowPanel();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                capture.Dispose(); // puts the controller back in XInput mode before the app exits
                pads.Dispose();
                padTimer.Dispose();
                wakeTimer.Dispose();
                foreach (Font f in new[] { f15sb, f14, f14sb, f13, f13sb, f12, f12sb, f11, f11b, f10b, fIcon, fIconSmall, px11sb }) if (f != null) f.Dispose();
            }
            FreeBuffer();
            base.Dispose(disposing);
        }
    }
}
