using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TDPal
{
    // In-game FPS readout (design: "In-game FPS counter"): a number on a small dark plate, 12 px from the top-left.
    // Plate 24 high, radius 6, #080A0C at 78 % alpha; number Bold 16 right-aligned in a fixed 28 px box; "FPS" Bold 10.
    // Green #5BE37D, red #FF7A7A below 30 (back to green at 32), grey "–" when the window in front draws no frames,
    // "n/a" when frames cannot be counted (hidden after 5 s). Drawn with per-pixel alpha so the text stays opaque.
    // Click-through, never takes focus. Like the panel, it shows over borderless/windowed games, not exclusive fullscreen.
    internal sealed class FpsOverlay : Form
    {
        static readonly Color Green = Color.FromArgb(0x5B, 0xE3, 0x7D), Red = Color.FromArgb(0xFF, 0x7A, 0x7A),
            Grey = Color.FromArgb(0xC9, 0xD2, 0xDB), GreyNa = Color.FromArgb(0xAE, 0xB8, 0xC2), Plate = Color.FromArgb(199, 8, 10, 12);

        readonly FpsCounter counter = new FpsCounter();
        readonly Timer timer = new Timer();
        readonly float s;
        readonly Font numFont, unitFont, naFont;
        string number = "–";
        Color color = Grey;
        bool low, na, hidden;
        int naSince;

        public FpsOverlay()
        {
            using (Graphics g = CreateGraphics()) s = g.DpiX / 96f;
            numFont = new Font("Segoe UI", 16 * s, FontStyle.Bold, GraphicsUnit.Pixel);
            unitFont = new Font("Segoe UI", 10 * s, FontStyle.Bold, GraphicsUnit.Pixel);
            naFont = new Font("Segoe UI Semibold", 12 * s, FontStyle.Regular, GraphicsUnit.Pixel);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Size = new Size((int)Math.Ceiling(84 * s), (int)Math.Ceiling(24 * s)); // the plate is narrower; the rest stays transparent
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

        public void SetEnabled(bool on)
        {
            if (on && !Visible)
            {
                counter.Start();
                Rectangle b = Screen.PrimaryScreen.Bounds;
                Location = new Point(b.Left + (int)(12 * s), b.Top + (int)(12 * s));
                na = !counter.Running; naSince = Environment.TickCount; hidden = false;
                number = "–"; color = Grey; low = false;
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
                if (fps < 0) { number = "–"; color = Grey; low = false; }
                else
                {
                    low = fps < 30 || (low && fps < 32);
                    number = Math.Round(fps).ToString("0");
                    color = low ? Red : Green;
                }
            }
            TopMost = true; // stay above a game that was brought to the front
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
                    if (!hidden)
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        var sf = (StringFormat)StringFormat.GenericTypographic.Clone();
                        sf.FormatFlags |= StringFormatFlags.NoWrap;
                        Color c = na ? GreyNa : color;
                        string num = na ? "n/a" : number;
                        Font nf = na ? naFont : numFont;
                        float unitW = g.MeasureString("F", unitFont, PointF.Empty, sf).Width + g.MeasureString("P", unitFont, PointF.Empty, sf).Width
                            + g.MeasureString("S", unitFont, PointF.Empty, sf).Width + 2 * 0.6f * s;
                        float plateW = (8 + 28 + 4) * s + unitW + 8 * s;
                        using (GraphicsPath p = RoundRect(new RectangleF(0, 0, plateW, Height), 6 * s))
                        using (var b = new SolidBrush(Plate)) g.FillPath(b, p);
                        using (var b = new SolidBrush(c))
                        {
                            // number: right-aligned in a fixed 28 px box; unit on the same baseline
                            SizeF ns = g.MeasureString(num, nf, PointF.Empty, sf);
                            float baseline = Height / 2f + nf.GetHeight(g) * 0.28f;
                            float nAscent = Ascent(nf), uAscent = Ascent(unitFont);
                            g.DrawString(num, nf, b, (8 + 28) * s - ns.Width, baseline - nAscent, sf);
                            float x = (8 + 28 + 4) * s;
                            foreach (char ch in "FPS")
                            {
                                g.DrawString(ch.ToString(), unitFont, b, x, baseline - uAscent, sf);
                                x += g.MeasureString(ch.ToString(), unitFont, PointF.Empty, sf).Width + 0.6f * s;
                            }
                        }
                    }
                }
                SetBitmap(bmp);
            }
        }

        static float Ascent(Font f)
        {
            FontFamily ff = f.FontFamily;
            return f.Size * ff.GetCellAscent(f.Style) / ff.GetEmHeight(f.Style);
        }

        static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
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
            if (disposing) { timer.Stop(); counter.Dispose(); numFont.Dispose(); unitFont.Dispose(); naFont.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
