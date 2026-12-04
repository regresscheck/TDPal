using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace TDPal
{
    // Shows or hides Windows' touch keyboard, the one on the taskbar's keyboard button. It types into whatever has
    // focus (the game). ITipInvocation is the interface that button uses; it needs TabTip.exe running, which is
    // started first if it is not. If that fails, the classic On-Screen Keyboard (osk.exe) opens instead.
    internal static class TouchKeyboard
    {
        [ComImport, Guid("4CE576FA-83DC-4F88-951C-9D0782B4E376")] class UIHostNoLaunch { }

        [ComImport, Guid("37C994E7-432B-4834-A2F7-DCE1F13B834B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ITipInvocation { void Toggle(IntPtr hwnd); }

        [DllImport("user32.dll")] static extern IntPtr GetDesktopWindow();

        static string TabTipPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), @"microsoft shared\ink\TabTip.exe"); }
        }

        // Runs on a worker thread (starting TabTip can take a moment). Returns how it went, for the log.
        public static string Toggle()
        {
            try
            {
                if (Process.GetProcessesByName("TabTip").Length == 0 && File.Exists(TabTipPath))
                {
                    using (Process.Start(new ProcessStartInfo(TabTipPath) { UseShellExecute = true })) { }
                    Thread.Sleep(400);
                }
                for (int i = 0; ; i++)
                {
                    try
                    {
                        var tip = (ITipInvocation)new UIHostNoLaunch();
                        tip.Toggle(GetDesktopWindow());
                        Marshal.ReleaseComObject(tip);
                        return "touch keyboard toggled";
                    }
                    catch
                    {
                        if (i >= 5) throw;
                        Thread.Sleep(200); // TabTip may still be starting
                    }
                }
            }
            catch (Exception e)
            {
                try
                {
                    using (Process.Start(new ProcessStartInfo("osk.exe") { UseShellExecute = true })) { }
                    return "touch keyboard failed (" + e.Message + "), opened On-Screen Keyboard";
                }
                catch (Exception e2) { return "keyboard failed (" + e.Message + "; osk: " + e2.Message + ")"; }
            }
        }
    }
}
