using System;
using Microsoft.Win32;

namespace NetBond
{
    /// <summary>
    /// Points the per-user Windows (WinINET) proxy at NetBond and restores the previous settings exactly.
    /// The original values are saved under HKCU\Software\NetBond\ProxyBackup so a crash can be repaired
    /// with "NetBondCli unproxy".
    /// </summary>
    static class SystemProxy
    {
        public static string InetKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        public static string StateKey = @"Software\NetBond";
        public static bool Notify = true;

        static readonly string[] Names = { "ProxyEnable", "ProxyServer", "ProxyOverride", "AutoConfigURL" };
        const string Override = "<local>;localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;" +
                                "172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;169.254.*";

        static string BackupPath { get { return StateKey + @"\ProxyBackup"; } }

        public static bool HasBackup()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(BackupPath)) return k != null;
        }

        static void CopyValue(RegistryKey from, RegistryKey to, string name)
        {
            object v = from.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (v == null) return;
            to.SetValue(name, v, from.GetValueKind(name));
        }

        public static void Enable(int port)
        {
            string server = "127.0.0.1:" + port;
            using (RegistryKey inet = Registry.CurrentUser.CreateSubKey(InetKey))
            {
                if (!HasBackup())
                {
                    using (RegistryKey bk = Registry.CurrentUser.CreateSubKey(BackupPath))
                        foreach (string n in Names) CopyValue(inet, bk, n);
                }
                inet.SetValue("ProxyServer", server, RegistryValueKind.String);
                inet.SetValue("ProxyOverride", Override, RegistryValueKind.String);
                inet.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                inet.DeleteValue("AutoConfigURL", false); // a PAC script would take precedence over a manual proxy
            }
            if (Notify) Interop.NotifyProxyChanged();
            Log.Info("Windows system proxy set to " + server + " (previous settings backed up).");
        }

        public static void Disable()
        {
            using (RegistryKey inet = Registry.CurrentUser.CreateSubKey(InetKey))
            {
                using (RegistryKey bk = Registry.CurrentUser.OpenSubKey(BackupPath))
                {
                    if (bk != null)
                    {
                        foreach (string n in Names)
                        {
                            if (bk.GetValue(n, null, RegistryValueOptions.DoNotExpandEnvironmentNames) != null) CopyValue(bk, inet, n);
                            else inet.DeleteValue(n, false);
                        }
                    }
                    else if (IsOurs(inet))
                    {
                        inet.SetValue("ProxyEnable", 0, RegistryValueKind.DWord); // no backup to restore: just switch it off
                    }
                }
            }
            try { Registry.CurrentUser.DeleteSubKeyTree(BackupPath, false); } catch { }
            if (Notify) Interop.NotifyProxyChanged();
            Log.Info("Windows system proxy restored to its previous settings.");
        }

        static bool IsOurs(RegistryKey inet)
        {
            string s = inet.GetValue("ProxyServer") as string;
            return s != null && s.StartsWith("127.0.0.1:", StringComparison.Ordinal);
        }

        /// <summary>After a crash the proxy may still point at a dead NetBond; undo that.</summary>
        public static void RecoverStale()
        {
            try
            {
                if (!HasBackup()) return;
                using (RegistryKey inet = Registry.CurrentUser.OpenSubKey(InetKey))
                {
                    if (inet != null && IsOurs(inet)) { Log.Warn("Found a leftover NetBond proxy setting from a previous run; restoring."); Disable(); }
                    else Registry.CurrentUser.DeleteSubKeyTree(BackupPath, false);
                }
            }
            catch (Exception ex) { Log.Warn("proxy recovery failed: " + ex.Message); }
        }

        // The user's on/off preference for the tray toggle (persisted across runs).
        public static bool? GetBoolPref(string name)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(StateKey))
                {
                    if (k == null) return null;
                    object v = k.GetValue(name);
                    if (v is int) return (int)v != 0;
                }
            }
            catch { }
            return null;
        }

        public static void SetBoolPref(string name, bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(StateKey))
                    k.SetValue(name, on ? 1 : 0, RegistryValueKind.DWord);
            }
            catch { }
        }

        public static bool? GetPreference() { return GetBoolPref("SystemProxy"); }
        public static void SetPreference(bool on) { SetBoolPref("SystemProxy", on); }
    }

    static class Autostart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "NetBond";

        static string Command
        {
            get { return "\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\" tray"; }
        }

        public static bool IsEnabled()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(ValueName) != null;
            }
            catch { return false; }
        }

        public static void Set(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(ValueName, Command, RegistryValueKind.String);
                else k.DeleteValue(ValueName, false);
            }
        }
    }
}
