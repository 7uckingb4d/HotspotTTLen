using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace HotspotTTL
{
    /// Current hop limit of a network interface (IPv4 or IPv6 side)
    sealed class Iface
    {
        public int Index;
        public string Family;   // "IPv4" | "IPv6"
        public int HopLimit;
        public string Alias;
    }

    /// Snapshot of the system's TTL / hop limit values
    sealed class Snapshot
    {
        public int? V4;
        public int? V6;
        public List<Iface> Ifaces = new List<Iface>();

        public bool IsOn => V4 == Ttl.Spoofed && V6 == Ttl.Spoofed;
        public bool AllIfacesOn => Ifaces.All(i => i.HopLimit == Ttl.Spoofed);

        /// Line format: "G IPv4 128" and "I 12 IPv6 64 Wi-Fi"
        public static Snapshot Parse(string text)
        {
            var s = new Snapshot();
            foreach (var raw in text.Split('\n'))
            {
                var p = raw.Trim().Split(new[] { ' ' }, 5);
                if (p.Length >= 3 && p[0] == "G" && int.TryParse(p[2], out var g))
                {
                    if (p[1] == "IPv4") s.V4 = g;
                    if (p[1] == "IPv6") s.V6 = g;
                }
                else if (p.Length >= 4 && p[0] == "I" && int.TryParse(p[1], out var idx) && int.TryParse(p[3], out var hop))
                {
                    s.Ifaces.Add(new Iface { Index = idx, Family = p[2], HopLimit = hop, Alias = p.Length > 4 ? p[4] : "" });
                }
            }
            return s;
        }

        public string Serialize()
        {
            var sb = new StringBuilder();
            if (V4 != null) sb.Append("G IPv4 ").Append(V4).Append('\n');
            if (V6 != null) sb.Append("G IPv6 ").Append(V6).Append('\n');
            foreach (var i in Ifaces) sb.Append($"I {i.Index} {i.Family} {i.HopLimit} {i.Alias}\n");
            return sb.ToString();
        }
    }

    /// The part that changes TTL on Windows.
    ///
    /// On Windows all applications (Edge, Chrome, Store...) use the kernel's TCP/IP stack; unlike on macOS
    /// there is no separate user-space stack that builds its own packets. So two settings are enough:
    ///  ① the global default hop limit (IPv4 and IPv6)
    ///  ② each interface's "current hop limit". On IPv6 the phone's Router Advertisement can reset this
    ///    to 64 and override the global setting; while the mode is on, it is rewritten when the network changes.
    /// Changes are made with netsh "store=active": they are not persistent and reset on reboot.
    static class Ttl
    {
        public const int Spoofed = 65;
        const int WindowsDefault = 128;

        static string BackupPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotspotTTL", "backup.txt");

        // Property names (DefaultHopLimit, CurrentHopLimit) are independent of the Windows language; netsh output is localized.
        const string ReadScript = @"
$ErrorActionPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
'G IPv4 ' + (Get-NetIPv4Protocol).DefaultHopLimit
'G IPv6 ' + (Get-NetIPv6Protocol).DefaultHopLimit
Get-NetIPInterface -ConnectionState Connected |
  Where-Object { $_.InterfaceAlias -notlike 'Loopback*' } |
  ForEach-Object { 'I ' + $_.ifIndex + ' ' + $_.AddressFamily + ' ' + $_.CurrentHopLimit + ' ' + $_.InterfaceAlias }
";

        public static Snapshot Read() => Snapshot.Parse(PowerShell(ReadScript));

        /// Is it on? If a backup file exists but the values were reset after a reboot, deletes the backup.
        public static Snapshot ReadAndCleanup()
        {
            var s = Read();
            if (!s.IsOn && File.Exists(BackupPath)) File.Delete(BackupPath);
            return s;
        }

        public static string Enable()
        {
            var cur = Read();
            if (cur.V4 == null) return "Could not read TTL values (is the PowerShell NetTCPIP module missing?)";

            // Save the original values from the first activation so they can be restored when turning off
            if (!File.Exists(BackupPath) && !cur.IsOn)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(BackupPath));
                File.WriteAllText(BackupPath, cur.Serialize());
            }

            var cmds = new List<string>
            {
                $"interface ipv4 set global defaultcurhoplimit={Spoofed} store=active",
                $"interface ipv6 set global defaultcurhoplimit={Spoofed} store=active",
            };
            cmds.AddRange(cur.Ifaces.Select(i => SetIface(i, Spoofed)));
            return Netsh(cmds);
        }

        /// While the mode is on, fixes interfaces that aren't 65 after a network change (new Wi-Fi, IPv6 RA).
        public static string Reapply()
        {
            if (!File.Exists(BackupPath)) return null;
            var cur = Read();
            if (!cur.IsOn) return null;
            var cmds = cur.Ifaces.Where(i => i.HopLimit != Spoofed).Select(i => SetIface(i, Spoofed)).ToList();
            return cmds.Count == 0 ? null : Netsh(cmds);
        }

        public static string Disable()
        {
            var backup = File.Exists(BackupPath) ? Snapshot.Parse(File.ReadAllText(BackupPath)) : new Snapshot();
            int v4 = Sane(backup.V4), v6 = Sane(backup.V6);
            var cur = Read();

            var cmds = new List<string>
            {
                $"interface ipv4 set global defaultcurhoplimit={v4} store=active",
                $"interface ipv6 set global defaultcurhoplimit={v6} store=active",
            };
            foreach (var i in cur.Ifaces)
            {
                // The old value of interfaces connected while the mode was on is unknown: fall back to the global value
                var old = backup.Ifaces.FirstOrDefault(b => b.Index == i.Index && b.Family == i.Family);
                // 0 = interface uses the global value (Windows default)
                cmds.Add(SetIface(i, old != null && old.HopLimit != Spoofed ? old.HopLimit : 0));
            }
            var err = Netsh(cmds);
            if (err == null && File.Exists(BackupPath)) File.Delete(BackupPath);
            return err;
        }

        static int Sane(int? v) => v == null || v == Spoofed || v <= 0 ? WindowsDefault : v.Value;

        static string SetIface(Iface i, int value) =>
            $"interface {i.Family.ToLowerInvariant()} set interface interface={i.Index} currenthoplimit={value} store=active";

        /// Runs the netsh commands in order and returns the first error, if any.
        static string Netsh(IEnumerable<string> commands)
        {
            string firstError = null;
            foreach (var c in commands)
            {
                var (code, output) = Run("netsh.exe", c, Oem);
                if (code != 0 && firstError == null)
                    firstError = $"netsh {c}\n{output.Trim()}";
            }
            return firstError;
        }

        public static string PowerShell(string script)
        {
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            return Run("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded).output;
        }

        // netsh and other console tools write using the OEM code page (e.g. 857 on Turkish Windows, 437 on US English)
        static readonly Encoding Oem = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);

        public static (int code, string output) Run(string file, string args, Encoding encoding = null)
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = encoding ?? Encoding.UTF8,
                StandardErrorEncoding = encoding ?? Encoding.UTF8,
            };
            try
            {
                using (var p = Process.Start(psi))
                {
                    var err = p.StandardError.ReadToEndAsync();
                    var output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit();
                    return (p.ExitCode, output + err.Result);
                }
            }
            catch (Exception e)
            {
                return (-1, e.Message);
            }
        }
    }
}
