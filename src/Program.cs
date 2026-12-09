using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TDPal
{
    internal static class Program
    {
        // Set by "TDPal.exe --exit" (the installer, before upgrading or uninstalling) to make the running
        // instance exit normally, so fans and the FPS cap are put back.
        internal const string ExitEventName = @"Global\TDPal.Exit";

        // Command line (all used by the installer; the exe always runs as administrator):
        //   --exit            ask a running TDPal to exit and wait for it (exit code 1 if it is still running after 20 s)
        //   --cleanup         --exit, then remove the logon task, turn Acer's service back on if TDPal turned it off,
        //                     and reset fans and the FPS cap (for uninstall)
        //   --startup on|off  create or remove the "Start with Windows" logon task
        //   --check-device    exit code 0 on an Acer Predator Atlas 8, 1 otherwise
        [STAThread]
        static int Main(string[] args)
        {
            string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            switch (cmd)
            {
                case "--exit": return Commands.ExitRunning() ? 0 : 1;
                case "--cleanup": return Commands.Cleanup();
                case "--startup": return Commands.SetStartup(args.Length > 1 ? args[1] : "");
                case "--check-device": return Device.IsSupported() ? 0 : 1;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // Errors on the UI thread are logged and the app keeps running; anything else is logged before the process ends.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { AppLog.Write("error: " + e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { AppLog.Write("fatal: " + e.ExceptionObject); };
            if (!Device.IsSupported())
            {
                MessageBox.Show("TDPal is made only for the Acer Predator Atlas 8, and this PC is a " + Device.Describe() + ".\n\n" +
                    "It writes to that device's embedded controller and fan settings, so it does not start on other PCs.",
                    "TDPal", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 2;
            }

            bool created;
            using (var mutex = new Mutex(true, @"Global\TDPal", out created))
            {
                if (!created) return 0; // already running
                bool firstStart = !Directory.Exists(ProfileStore.Root); // nothing saved or logged yet
                using (var exitSignal = new EventWaitHandle(false, EventResetMode.ManualReset, ExitEventName))
                using (var core = new AppCore())
                using (var tray = new TrayApp(core, firstStart))
                {
                    RegisteredWaitHandle wait = ThreadPool.RegisterWaitForSingleObject(exitSignal,
                        delegate { AppLog.Write("exit requested by --exit"); tray.ExitFromOutside(); }, null, -1, true);
                    Application.Run();
                    wait.Unregister(null);
                }
            }
            return 0;
        }
    }

    internal static class Commands
    {
        public static bool ExitRunning()
        {
            int self = Process.GetCurrentProcess().Id;
            var others = new System.Collections.Generic.List<Process>();
            foreach (Process p in Process.GetProcessesByName("TDPal")) { if (p.Id != self) others.Add(p); }
            if (others.Count == 0) return true;
            EventWaitHandle ev;
            if (EventWaitHandle.TryOpenExisting(Program.ExitEventName, out ev)) using (ev) ev.Set();
            bool allExited = true;
            foreach (Process p in others)
            {
                try { if (!p.WaitForExit(20000)) allExited = false; } catch { }
            }
            return allExited;
        }

        public static int Cleanup()
        {
            int code = 0;
            if (!ExitRunning())
            {
                // Still running after 20 s: stop it; the reset below covers what its own exit would have done.
                int self = Process.GetCurrentProcess().Id;
                foreach (Process p in Process.GetProcessesByName("TDPal"))
                {
                    if (p.Id == self) continue;
                    try { p.Kill(); p.WaitForExit(5000); } catch { code = 1; }
                }
            }
            try { Startup.Set(false); } catch { code = 1; }
            try { if (AcerService.TurnedOffByTdpal && AcerService.IsDisabled()) AcerService.SetEnabled(true); } catch { code = 1; }
            try { if (AcerService.TaskTurnedOffByTdpal) AcerService.SetLaunchTask(true); } catch { code = 1; }
            try { if (AcerService.LightTurnedOffByTdpal) AcerService.SetLightService(true); } catch { code = 1; }
            try { AppCore.RestoreHardwareDefaults(); } catch { code = 1; }
            try { using (var pad = new PadVibration()) PadCapture.Recover(pad); } catch { code = 1; } // only after a kill with the panel open
            AppLog.Write("cleanup " + (code == 0 ? "done" : "finished with errors"));
            return code;
        }

        public static int SetStartup(string value)
        {
            bool on;
            if (value == "on") on = true;
            else if (value == "off") on = false;
            else return 2;
            try
            {
                Startup.Set(on);
                return 0;
            }
            catch (Exception ex) { AppLog.Write("--startup " + value + " failed: " + ex.Message); return 1; }
        }
    }

    // TDPal talks to this model's EC and fan interface only. The check uses the SMBIOS strings
    // (tested unit: Manufacturer "Acer", Model "Predator PA08-I51", SystemFamily "Predator Atlas 8").
    internal static class Device
    {
        static string manufacturer, model, family;

        static void Read()
        {
            if (manufacturer != null) return;
            manufacturer = model = family = "";
            try
            {
                using (var s = new System.Management.ManagementObjectSearcher("SELECT Manufacturer, Model, SystemFamily FROM Win32_ComputerSystem"))
                    foreach (System.Management.ManagementBaseObject o in s.Get())
                    {
                        manufacturer = Convert.ToString(o["Manufacturer"]) ?? "";
                        model = Convert.ToString(o["Model"]) ?? "";
                        family = Convert.ToString(o["SystemFamily"]) ?? "";
                    }
            }
            catch { }
        }

        public static bool IsSupported()
        {
            Read();
            return manufacturer.IndexOf("acer", StringComparison.OrdinalIgnoreCase) >= 0 &&
                (family.IndexOf("atlas 8", StringComparison.OrdinalIgnoreCase) >= 0 || model.IndexOf("PA08", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public static string Describe()
        {
            Read();
            string s = (manufacturer + " " + model).Trim();
            return s.Length > 0 ? s : "PC of unknown model";
        }
    }

    internal sealed class TrayApp : IDisposable
    {
        readonly AppCore core;
        readonly OverlayForm overlay;
        readonly FpsOverlay fpsOverlay;
        readonly NotifyIcon icon;
        readonly ButtonWatcher button = new ButtonWatcher();
        readonly ToolStripMenuItem takeoverItem, startupItem;

        public TrayApp(AppCore core, bool firstStart)
        {
            this.core = core;
            overlay = new OverlayForm(core);
            IntPtr forceHandle = overlay.Handle; // create the window handle so BeginInvoke works before first show
            fpsOverlay = new FpsOverlay();
            fpsOverlay.SetEnabled(core.ShowFpsCounter);
            core.Changed += delegate { overlay.BeginInvoke((MethodInvoker)delegate { fpsOverlay.SetEnabled(core.ShowFpsCounter); }); };

            var menu = new ContextMenuStrip();
            menu.Items.Add("Show panel", null, delegate { overlay.ShowPanel(); });
            takeoverItem = new ToolStripMenuItem("Disable PredatorSense", null, delegate { ToggleTakeover(); });
            startupItem = new ToolStripMenuItem("Start with Windows", null, delegate { ToggleStartup(); });
            menu.Items.Add(takeoverItem);
            menu.Items.Add(startupItem);
            menu.Items.Add("Open settings folder", null, delegate
            {
                Directory.CreateDirectory(ProfileStore.Root);
                Process.Start("explorer.exe", ProfileStore.Root);
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit (fans back to Auto)", null, delegate { Application.Exit(); });
            menu.Opening += delegate { SyncMenu(); };

            icon = new NotifyIcon();
            icon.Icon = MakeIcon();
            icon.Text = "TDPal " + Application.ProductVersion;
            icon.ContextMenuStrip = menu;
            icon.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) overlay.Toggle(); };
            icon.Visible = true;

            button.PredatorPressed += delegate { overlay.BeginInvoke((MethodInvoker)overlay.PredatorPressed); };
            button.Start();
            ThreadPool.QueueUserWorkItem(delegate { AcerService.Enforce(); }); // runs schtasks.exe

            string warn = null;
            if (!core.EcOk) warn = "Acer EC device not found: TDP and mode control are unavailable.";
            else if (!core.FansOk) warn = "Fan control unavailable (run as administrator).";
            else if (!button.Started) warn = "Predator button not found; use the tray icon to open the panel.";
            // A notification at start only when something is wrong, or to say how to open the panel the very first time.
            if (warn != null) icon.ShowBalloonTip(4000, "TDPal", warn, ToolTipIcon.Warning);
            else if (firstStart) icon.ShowBalloonTip(4000, "TDPal", "Running. Press the Predator button or click the tray icon.", ToolTipIcon.Info);
        }

        // Called from a thread-pool thread when "--exit" signals; leaves the message loop so everything is disposed normally.
        public void ExitFromOutside() { overlay.BeginInvoke((MethodInvoker)Application.Exit); }

        void SyncMenu()
        {
            core.RefreshPredatorSenseState();
            takeoverItem.Checked = !core.PredatorSenseOn;
            takeoverItem.Enabled = !core.PredatorSenseSwitching;
            startupItem.Checked = Startup.IsEnabled();
        }

        void ToggleTakeover()
        {
            core.RefreshPredatorSenseState();
            core.SetPredatorSenseOn(!core.PredatorSenseOn);
        }

        void ToggleStartup()
        {
            core.SetStartWithWindows(!Startup.IsEnabled());
        }

        static Icon MakeIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var b = new SolidBrush(Color.FromArgb(220, 40, 40))) g.FillEllipse(b, 1, 1, 30, 30);
                    using (var f = new Font("Segoe UI", 15f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString("T", f, Brushes.White, new RectangleF(0, 0, 32, 32), sf);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        public void Dispose()
        {
            button.Dispose();
            icon.Visible = false;
            icon.Dispose();
            fpsOverlay.Dispose(); // also stops the ETW session
            overlay.Dispose();
        }
    }

    // "Disable PredatorSense" turns off three things of Acer's, and turning it off again (or uninstalling) turns them
    // back on:
    // - the central service (AASHHSvc), whose AcerAgentService/AcerHardwareService open PredatorSense on the
    //   Predator button;
    // - the scheduled task that starts the PredatorSense app at every sign-in; on start the app writes its own saved
    //   stick lighting to the controller (with or without the central service);
    // - the lighting service (AcerLightingServiceHH), which starts a bundled OpenRGB and sets the stick lights to
    //   Acer's default whenever it starts, so at every boot.
    // TDP (I2C EC), fans (WMI), stick lights and the Predator button (HID) depend on none of them.
    internal static class AcerService
    {
        const string Name = "AASHHSvc";
        const string LightName = "AcerLightingServiceHH";
        const string LaunchTask = @"\PredatorHandheldLauncher";

        // The switch: on while the central service is disabled.
        public static bool IsDisabled() { return StartType(Name) == 4; }

        // -1 when the service is not installed.
        static int StartType(string name)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name))
                    return k == null ? -1 : Convert.ToInt32(k.GetValue("Start", 2));
            }
            catch { return -1; }
        }

        // True while each is off because of TDPal's switch, so uninstalling turns it back on only in that case (not
        // when it was turned off some other way).
        public static bool TurnedOffByTdpal { get { return Settings.ReadBool("acer_service_off_by_tdpal", false); } }
        public static bool TaskTurnedOffByTdpal { get { return Settings.ReadBool("acer_task_off_by_tdpal", false); } }
        public static bool LightTurnedOffByTdpal { get { return Settings.ReadBool("acer_light_off_by_tdpal", false); } }

        // At start: while the switch is on (turned on in TDPal and not off since), turn off again whatever is back on.
        // Other tools and Acer's updates can turn these back on, some by writing the registry directly; and older
        // versions of TDPal turned off fewer of them. Costs one schtasks.exe run when nothing changed.
        public static void Enforce()
        {
            if (!TurnedOffByTdpal) return;
            var back = new System.Collections.Generic.List<string>();
            if (!IsDisabled()) back.Add("Acer's central service");
            if (TaskEnabled()) back.Add("PredatorSense's sign-in task");
            int light = StartType(LightName);
            if (light != -1 && light != 4) back.Add("Acer's lighting service");
            if (back.Count == 0) return;
            AppLog.Write("Disable PredatorSense: back on, turning off again: " + string.Join(", ", back.ToArray()));
            try { SetEnabled(false); }
            catch (Exception ex) { AppLog.Write("Disable PredatorSense: " + ex.Message); }
        }

        // False also when the task does not exist. Reads the task's XML, which is the same in every Windows language:
        // <Enabled>false</Enabled> in its <Settings> when disabled, nothing when enabled.
        static bool TaskEnabled()
        {
            string xml;
            if (Shell.Run("schtasks.exe", "/Query /TN " + LaunchTask + " /XML", out xml) != 0) return false;
            int a = xml.IndexOf("<Settings>", StringComparison.Ordinal), b = xml.IndexOf("</Settings>", StringComparison.Ordinal);
            if (a < 0 || b < a) return false;
            return xml.IndexOf("<Enabled>false</Enabled>", a, b - a, StringComparison.Ordinal) < 0;
        }

        // Enables or disables the task, if Acer's software has it.
        public static void SetLaunchTask(bool enabled)
        {
            if (Shell.Run("schtasks.exe", "/Query /TN " + LaunchTask) != 0)
            {
                Settings.WriteBool("acer_task_off_by_tdpal", false);
                return;
            }
            int code = Shell.Run("schtasks.exe", "/Change /TN " + LaunchTask + (enabled ? " /ENABLE" : " /DISABLE"));
            if (code != 0) throw new InvalidOperationException("schtasks.exe exit code " + code);
            Settings.WriteBool("acer_task_off_by_tdpal", !enabled);
            AppLog.Write("PredatorSense sign-in task " + (enabled ? "enabled" : "disabled"));
        }

        // Enables or disables the lighting service, if Acer's software has it.
        public static void SetLightService(bool enabled)
        {
            if (StartType(LightName) == -1)
            {
                Settings.WriteBool("acer_light_off_by_tdpal", false);
                return;
            }
            SetService(LightName, enabled);
            Settings.WriteBool("acer_light_off_by_tdpal", !enabled);
            if (!enabled) // its OpenRGB, if it outlived the service; not one the user runs from elsewhere
                foreach (Process p in Process.GetProcessesByName("OpenRGB"))
                {
                    try { if (p.MainModule.FileName.IndexOf(@"\DriverStore\", StringComparison.OrdinalIgnoreCase) >= 0) p.Kill(); }
                    catch { }
                }
            AppLog.Write("Acer lighting service " + (enabled ? "enabled" : "disabled"));
        }

        public static void SetEnabled(bool enabled)
        {
            if (enabled) { SetLaunchTask(true); SetLightService(true); }
            SetService(Name, enabled);
            Settings.WriteBool("acer_service_off_by_tdpal", !enabled);
            if (!enabled)
            {
                foreach (string child in new[] { "AcerAgentService", "AcerHardwareService" })
                    foreach (Process p in Process.GetProcessesByName(child)) { try { p.Kill(); } catch { } }
                SetLaunchTask(false);
                SetLightService(false);
            }
        }

        // Start type automatic and running, or disabled and stopped.
        static void SetService(string name, bool enabled)
        {
            int code = Shell.Run("sc.exe", "config " + name + " start= " + (enabled ? "auto" : "disabled"));
            if (code != 0) throw new InvalidOperationException("sc.exe exit code " + code);
            using (var sc = new ServiceController(name))
            {
                if (enabled && sc.Status != ServiceControllerStatus.Running)
                {
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                }
                else if (!enabled && sc.Status != ServiceControllerStatus.Stopped)
                {
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                }
            }
        }
    }

    // "Start with Windows": a logon task with highest privileges that also runs on battery.
    internal static class Startup
    {
        const string TaskName = "TDPal";

        public static bool IsEnabled() { return Shell.Run("schtasks.exe", "/Query /TN " + TaskName) == 0; }

        public static void Set(bool on)
        {
            if (!on) { Shell.Run("schtasks.exe", "/Delete /TN " + TaskName + " /F"); return; }
            string exe = Application.ExecutablePath.Replace("'", "''");
            string ps =
                "$a = New-ScheduledTaskAction -Execute '" + exe + "'; " +
                "$t = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME; " +
                "$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit 0; " +
                "$p = New-ScheduledTaskPrincipal -UserId $env:USERNAME -RunLevel Highest -LogonType Interactive; " +
                "Register-ScheduledTask -TaskName '" + TaskName + "' -Action $a -Trigger $t -Settings $s -Principal $p -Force | Out-Null";
            int code = Shell.Run("powershell.exe", "-NoProfile -NonInteractive -Command \"" + ps.Replace("\"", "\\\"") + "\"");
            if (code != 0) throw new InvalidOperationException("Register-ScheduledTask exit code " + code);
        }
    }

    internal static class Shell
    {
        public static int Run(string file, string args) { string output; return Run(file, args, out output); }

        public static int Run(string file, string args, out string output)
        {
            var psi = new ProcessStartInfo(file, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process p = Process.Start(psi))
            {
                p.ErrorDataReceived += delegate { }; // read stderr alongside, so neither pipe can fill up and block
                p.BeginErrorReadLine();
                output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(30000);
                return p.HasExited ? p.ExitCode : -1;
            }
        }
    }
}
