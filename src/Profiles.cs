using System;
using System.Collections.Generic;
using System.IO;

namespace TDPal
{
    internal sealed class Profile
    {
        public int Mode = 2;      // 0 Balanced, 1 Turbo, 2 Quiet, 3 Manual
        public int Pl1 = 15;      // watts (Manual only)
        public int Pl2 = 20;      // watts (Manual only)
        public int FanMode = Fans.Auto;
        public int Fan1 = 30;     // percent (Custom only)
        public int Fan2 = 30;
        public int FpsCap = 0;    // Intel driver frame limit (global); 0 = off
        public bool CpuBoost = true; // false: no turbo frequencies (power plan, see CpuBoost)
        public bool Own = true;      // a game's file only: false = switched off, the game uses Default (its values are kept)

        public Profile Clone() { return (Profile)MemberwiseClone(); }
    }

    // One small key=value file per profile in %LOCALAPPDATA%\TDPal\profiles.
    internal static class ProfileStore
    {
        public static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TDPal");
        public static readonly string Dir = Path.Combine(Root, "profiles");

        static string FileFor(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return Path.Combine(Dir, name.ToLowerInvariant() + ".ini");
        }

        public static bool Exists(string name) { return File.Exists(FileFor(name)); }

        public static Profile Load(string name)
        {
            var p = new Profile();
            string f = FileFor(name);
            if (!File.Exists(f)) return p;
            Dictionary<string, int> v = ReadInts(f);
            int x;
            if (v.TryGetValue("mode", out x)) p.Mode = x;
            if (v.TryGetValue("pl1", out x)) p.Pl1 = x;
            if (v.TryGetValue("pl2", out x)) p.Pl2 = x;
            if (v.TryGetValue("fanmode", out x)) p.FanMode = x;
            if (v.TryGetValue("fan1", out x)) p.Fan1 = x;
            if (v.TryGetValue("fan2", out x)) p.Fan2 = x;
            if (v.TryGetValue("fps", out x)) p.FpsCap = x;
            if (v.TryGetValue("boost", out x)) p.CpuBoost = x != 0;
            if (v.TryGetValue("own", out x)) p.Own = x != 0;
            return p;
        }

        public static void Save(string name, Profile p)
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllLines(FileFor(name), new[]
            {
                "mode=" + p.Mode, "pl1=" + p.Pl1, "pl2=" + p.Pl2,
                "fanmode=" + p.FanMode, "fan1=" + p.Fan1, "fan2=" + p.Fan2, "fps=" + p.FpsCap,
                "boost=" + (p.CpuBoost ? 1 : 0), "own=" + (p.Own ? 1 : 0)
            });
        }

        public static void Delete(string name)
        {
            string f = FileFor(name);
            if (File.Exists(f)) File.Delete(f);
        }

        internal static Dictionary<string, int> ReadInts(string file)
        {
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadAllLines(file))
            {
                int eq = line.IndexOf('=');
                int val;
                if (eq > 0 && int.TryParse(line.Substring(eq + 1).Trim(), out val)) d[line.Substring(0, eq).Trim()] = val;
            }
            return d;
        }
    }

    // %LOCALAPPDATA%\TDPal\tdpal.log: hardware writes and outside changes, one line each. Kept under ~256 KB.
    internal static class AppLog
    {
        static readonly object gate = new object();
        static readonly string File_ = Path.Combine(ProfileStore.Root, "tdpal.log");

        public static void Write(string line)
        {
            try
            {
                lock (gate)
                {
                    Directory.CreateDirectory(ProfileStore.Root);
                    var fi = new FileInfo(File_);
                    if (fi.Exists && fi.Length > 256 * 1024) { File.Copy(File_, File_ + ".old", true); File.Delete(File_); }
                    File.AppendAllText(File_, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.f") + "  " + line + Environment.NewLine);
                }
            }
            catch { }
        }
    }

    internal static class Settings
    {
        static readonly string File_ = Path.Combine(ProfileStore.Root, "settings.ini");

        public static int ReadInt(string key, int fallback)
        {
            try
            {
                if (!File.Exists(File_)) return fallback;
                int v;
                return ProfileStore.ReadInts(File_).TryGetValue(key, out v) ? v : fallback;
            }
            catch { return fallback; }
        }

        public static Dictionary<string, int> ReadAll()
        {
            try { if (File.Exists(File_)) return ProfileStore.ReadInts(File_); }
            catch { }
            return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }

        static readonly object writeGate = new object(); // writes come from the UI thread and from worker threads

        public static void WriteInt(string key, int value)
        {
            lock (writeGate)
            {
                Directory.CreateDirectory(ProfileStore.Root);
                var d = File.Exists(File_) ? ProfileStore.ReadInts(File_) : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                d[key] = value;
                var lines = new List<string>();
                foreach (KeyValuePair<string, int> kv in d) lines.Add(kv.Key + "=" + kv.Value);
                File.WriteAllLines(File_, lines.ToArray());
            }
        }

        public static bool ReadBool(string key, bool fallback)
        {
            try
            {
                if (!File.Exists(File_)) return fallback;
                int v;
                return ProfileStore.ReadInts(File_).TryGetValue(key, out v) ? v != 0 : fallback;
            }
            catch { return fallback; }
        }

        public static void WriteBool(string key, bool value) { WriteInt(key, value ? 1 : 0); }
    }
}
