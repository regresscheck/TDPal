using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TDPal
{
    // In-game FPS readout: just a small number in the top-left corner. Bold 13, off-white with a dark
    // outline so it reads on any picture; no plate, no unit, no colours. Nothing is drawn when the window in front
    // draws no frames; "n/a" for 5 s when frames cannot be counted. Drawn with per-pixel alpha.
    // Click-through, never takes focus. Like the panel, it shows over borderless/windowed games, not exclusive fullscreen.
    internal sealed class FpsOverlay : Form
    {
        static readonly Color Ink = Color.FromArgb(0xF2, 0xF5, 0xF7), Outline = Color.FromArgb(215, 0, 0, 0);

        readonly FpsCounter counter = new FpsCounter();
        readonly Timer timer = new Timer();
        float s; // pixels per layout unit, from the screen's size (Native.ScreenScale), see Place
        string number = "";
        bool na, hidden;
        int naSince;

        public FpsOverlay()
        {
            Rectangle screen, work;
            Native.PrimaryScreen(out screen, out work);
            s = Native.ScreenScale(screen);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Size = SizeFor(s);
            Text = "TDPal FPS";
            timer.Interval = 500;
            timer.Tick += delegate { Tick(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_TRANSPARENT (click-through) | WS_EX_LAYERED | WS_EX_NOACTIVATE
                cp.ExStyle |= 0x80 | 0x8 | 0x20 | 0x80000 | 0x08000000;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        public string Error { get { return counter.Error; } }

        static Size SizeFor(float scale) { return new Size((int)Math.Ceiling(40 * scale), (int)Math.Ceiling(20 * scale)); } // three digits and the outline

        // Size and corner for the primary screen as it is now.
        void Place()
        {
            Rectangle b, work;
            Native.PrimaryScreen(out b, out work);
            s = Native.ScreenScale(b);
            var bounds = new Rectangle(b.Left + (int)(3 * s), b.Top + (int)(3 * s), SizeFor(s).Width, SizeFor(s).Height);
            if (Bounds != bounds) Bounds = bounds;
        }

        public void SetEnabled(bool on)
        {
            if (on && !Visible)
            {
                counter.Start();
                Place();
                na = !counter.Running; naSince = Environment.TickCount; hidden = false;
                number = "";
                Show();
                Render();
                timer.Start();
            }
            else if (!on && Visible)
            {
                timer.Stop();
                Hide();
                counter.Stop();
            }
        }

        static readonly uint ownPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        uint lastPid;

        void Tick()
        {
            if (!counter.Running)
            {
                if (!na) { na = true; naSince = Environment.TickCount; }
                hidden = Environment.TickCount - naSince > 5000;
            }
            else
            {
                na = false; hidden = false;
                IntPtr h = Native.GetForegroundWindow();
                uint pid = 0;
                if (h != IntPtr.Zero) Native.GetWindowThreadProcessId(h, out pid);
                // the panel can be the foreground window while it is open: keep counting the game behind it
                if (pid == ownPid) pid = lastPid; else lastPid = pid;
                double fps = pid != 0 ? counter.Fps((int)pid) : -1;
                number = fps < 0 ? "" : Math.Round(fps).ToString("0");
            }
            Place(); // the resolution may have changed
            Native.KeepOnTop(Handle); // stay above a game that was brought to the front
            Render();
        }

        void Render()
        {
            if (!IsHandleCreated) return;
            using (var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    string text = na ? "n/a" : number;
                    if (!hidden && text.Length > 0)
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        // the digits as an outline shape: a dark stroke under an off-white fill
                        using (var path = new GraphicsPath())
                        using (var family = new FontFamily("Segoe UI"))
                        using (var pen = new Pen(Outline, 3 * s) { LineJoin = LineJoin.Round })
                        using (var fill = new SolidBrush(Ink))
                        {
                            path.AddString(text, family, (int)FontStyle.Bold, 13 * s, new PointF(1.5f * s, -3 * s), StringFormat.GenericTypographic);
                            g.DrawPath(pen, path);
                            g.FillPath(fill, path);
                        }
                    }
                }
                SetBitmap(bmp);
            }
        }

        // ---- per-pixel alpha (UpdateLayeredWindow) ----
        [StructLayout(LayoutKind.Sequential)] struct PT { public int X, Y; public PT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] struct SZ { public int CX, CY; public SZ(int x, int y) { CX = x; CY = y; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref PT pptDst, ref SZ psize, IntPtr hdcSrc, ref PT pptSrc, int crKey, ref BLEND pblend, int dwFlags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);

        void SetBitmap(Bitmap bmp)
        {
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hbmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hbmp = bmp.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(mem, hbmp);
                var size = new SZ(bmp.Width, bmp.Height);
                var src = new PT(0, 0);
                var dst = new PT(Left, Top);
                var blend = new BLEND { Op = 0, Flags = 0, Alpha = 255, Format = 1 }; // AC_SRC_OVER, AC_SRC_ALPHA
                UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2); // ULW_ALPHA
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screen);
                if (hbmp != IntPtr.Zero) { SelectObject(mem, old); DeleteObject(hbmp); }
                DeleteDC(mem);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { timer.Stop(); counter.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
