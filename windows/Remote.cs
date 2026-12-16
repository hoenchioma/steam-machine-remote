// Talking to the SteamOS machine: is it awake, Wake-on-LAN, and SSH for sleep
// and detection. Same logic as the Decky plugin's main.py. C# 5 / .NET 4.8.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SteamMachineRemote
{
    internal enum State { Unconfigured, Checking, Awake, Asleep }

    internal sealed class Status
    {
        public State State = State.Checking;
        public string Via;            // "home" / "vpn" while awake
        public string Host;           // the address that answered
        public bool AtHome;           // this PC is on the machine's home network
        public bool CanWake;          // AtHome and the MAC is known
        public string WakeReason;     // why not: "away" / "no_mac"
    }

    internal sealed class Result
    {
        public bool Ok;
        public bool Already;
        public int Seconds;
        public string Reason;
        public Dictionary<string, string> Info;
        public static Result Fail(string reason) { return new Result { Ok = false, Reason = reason }; }
    }

    internal static class Remote
    {
        const int SshPort = 22;      // also used to check whether it's awake
        const int WakeResend = 5;    // seconds between Wake-on-LAN packets while waiting

        // Run on the machine over SSH. Kept in sync with main.py (the Decky plugin).
        // The sleep rule only works if no later sudo rule overrides it (sudo uses the
        // last match, and SteamOS's "%wheel ALL=(ALL) ALL" lives in sudoers.d/wheel), so
        // check the rules in order: the NOPASSWD suspend entry must come after any
        // "... ALL" entry.
        const string SleepRuleCheck = @"sudo -n -l 2>/dev/null | awk '/NOPASSWD: *\/usr\/bin\/systemctl suspend *$/ {ok=1; next} /\) ALL *$/ {ok=0} END {exit !ok}'";
        // Sleep runs in the foreground (SteamOS kills an SSH session's background jobs
        // when it disconnects). `systemctl suspend` returns as soon as the suspend is
        // queued; Sleep() then waits for the machine to stop answering.
        const string SleepCmd = SleepRuleCheck + @" || { echo 'sleep rule missing or overridden: see the README' >&2; exit 3; }; sudo -n systemctl suspend";
        // Detect: name, MAC and IPv4 of the default-route interface, the first VPN
        // address (Tailscale, then ZeroTier/WireGuard/tun/tap/Nebula interfaces),
        // whether that interface is Wi-Fi, and whether the sleep rule is in place.
        const string DetectCmd =
            @"i=$(ip -4 route show default | sed -n 's/.* dev \([^ ]*\).*/\1/p' | head -n1); " +
            @"echo name=$(cat /proc/sys/kernel/hostname); " +
            @"echo iface=$i; " +
            @"echo mac=$(cat /sys/class/net/$i/address); " +
            @"echo home_ip=$(ip -4 -o addr show dev $i | sed -n 's/.* inet \([0-9.]*\).*/\1/p' | head -n1); " +
            @"for d in tailscale0 $(ls /sys/class/net | grep -E '^(zt|wg|tun|tap|nebula)'); do a=$(ip -4 -o addr show dev $d 2>/dev/null | sed -n 's/.* inet \([0-9.]*\).*/\1/p' | head -n1); if [ ${#a} -gt 0 ]; then echo vpn_iface=$d; echo vpn_ip=$a; break; fi; done; " +
            @"if [ -d /sys/class/net/$i/wireless ]; then echo wired=no; else echo wired=yes; fi; " +
            @"if " + SleepRuleCheck + @"; then echo sleep_ready=yes; else echo sleep_ready=no; fi";

        /// <summary>What to run once on the machine (Konsole, Desktop Mode) to allow remote sleep.</summary>
        public const string SleepRuleSetup =
            @"echo 'deck ALL=(root) NOPASSWD: /usr/bin/systemctl suspend' | sudo EDITOR=tee visudo -f /etc/sudoers.d/zz-steam-machine-remote";

        // ---------- addresses ----------

        static IPAddress Resolve4(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return null;
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip)) return ip.AddressFamily == AddressFamily.InterNetwork ? ip : null;
            try
            {
                var t = Dns.GetHostAddressesAsync(host);
                if (!t.Wait(2000)) return null;   // don't let a .local name stall us
                return t.Result.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            }
            catch { return null; }
        }

        static uint ToUInt(IPAddress ip)
        {
            var b = ip.GetAddressBytes();
            return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        }

        sealed class Net
        {
            public uint Address, Mask;
            public bool Contains(IPAddress ip) { return (ToUInt(ip) & Mask) == (Address & Mask); }
            public IPAddress Broadcast
            {
                get
                {
                    uint b = (Address & Mask) | ~Mask;
                    return new IPAddress(new[] { (byte)(b >> 24), (byte)(b >> 16), (byte)(b >> 8), (byte)b });
                }
            }
        }

        // IPv4 networks this PC is directly on (not loopback, not single-address VPN links like Tailscale's /32).
        static List<Net> LocalNetworks()
        {
            var nets = new List<Net>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.IPv4Mask == null) continue;
                        uint mask = ToUInt(u.IPv4Mask);
                        if (mask == 0xFFFFFFFF || mask == 0) continue;
                        nets.Add(new Net { Address = ToUInt(u.Address), Mask = mask });
                    }
                }
            }
            catch { }
            return nets;
        }

        /// <summary>The machine's home IP, and whether this PC is on that network right now.</summary>
        static IPAddress HomeIp(Config c, out bool atHome)
        {
            var ip = Resolve4(c.HomeAddress);
            atHome = ip != null && LocalNetworks().Any(n => n.Contains(ip));
            return ip;
        }

        static bool Reachable(string host, int timeoutMs)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            using (var tcp = new TcpClient())
            {
                try
                {
                    var t = tcp.ConnectAsync(host, SshPort);
                    if (!t.Wait(timeoutMs)) return false;
                    return true;
                }
                catch (AggregateException ex)
                {
                    var se = ex.InnerException as SocketException;
                    return se != null && se.SocketErrorCode == SocketError.ConnectionRefused;   // up, port closed
                }
                catch { return false; }
            }
        }

        /// <summary>Where it answers now ("home" first, then "vpn"), or null.</summary>
        static string FindRoute(Config c, out string host)
        {
            bool home;
            var homeIp = HomeIp(c, out home);
            var checks = new List<KeyValuePair<string, string>>();
            if (home) checks.Add(new KeyValuePair<string, string>("home", homeIp.ToString()));
            if (!string.IsNullOrWhiteSpace(c.VpnAddress)) checks.Add(new KeyValuePair<string, string>("vpn", c.VpnAddress.Trim()));
            var tasks = checks.Select(kv => Task.Run(() => Reachable(kv.Value, 900))).ToArray();
            for (int i = 0; i < checks.Count; i++)
            {
                if (tasks[i].Result) { host = checks[i].Value; return checks[i].Key; }
            }
            host = null;
            return null;
        }

        public static Status GetStatus(Config c)
        {
            var s = new Status();
            if (!c.Configured) { s.State = State.Unconfigured; return s; }
            HomeIp(c, out s.AtHome);
            s.Via = FindRoute(c, out s.Host);
            s.State = s.Via != null ? State.Awake : State.Asleep;
            if (!s.AtHome) s.WakeReason = "away";
            else if (string.IsNullOrWhiteSpace(c.Mac)) s.WakeReason = "no_mac";
            else s.CanWake = true;
            return s;
        }

        // ---------- wake ----------

        static byte[] MagicPacket(string mac)
        {
            var hex = new string((mac ?? "").Where(Uri.IsHexDigit).ToArray());
            if (hex.Length != 12) throw new FormatException("bad MAC address");
            var raw = Enumerable.Range(0, 6).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
            var pkt = new byte[6 + 16 * 6];
            for (int i = 0; i < 6; i++) pkt[i] = 0xFF;
            for (int r = 0; r < 16; r++) Buffer.BlockCopy(raw, 0, pkt, 6 + r * 6, 6);
            return pkt;
        }

        static void SendMagic(string mac, IPAddress homeIp)
        {
            var pkt = MagicPacket(mac);
            var targets = new List<IPAddress> { IPAddress.Broadcast, homeIp };
            targets.AddRange(LocalNetworks().Where(n => n.Contains(homeIp)).Select(n => n.Broadcast));
            using (var u = new UdpClient())
            {
                u.EnableBroadcast = true;
                foreach (var t in targets.Distinct())
                    foreach (var port in new[] { 9, 7 })
                        try { u.Send(pkt, pkt.Length, new IPEndPoint(t, port)); } catch { }
            }
        }

        public static Result Wake(Config c, int timeoutSec)
        {
            string host;
            if (FindRoute(c, out host) != null) return new Result { Ok = true, Already = true };
            bool home;
            var homeIp = HomeIp(c, out home);
            // Wake routes, tried in order. A relay (e.g. a Raspberry Pi at home
            // reached over a VPN) would be added here as a second route.
            if (!home) return Result.Fail("away");
            if (string.IsNullOrWhiteSpace(c.Mac)) return Result.Fail("no_mac");
            var sw = Stopwatch.StartNew();
            var last = -WakeResend * 1000L;
            while (sw.Elapsed.TotalSeconds < timeoutSec)
            {
                if (sw.ElapsedMilliseconds - last >= WakeResend * 1000L)
                {
                    try { SendMagic(c.Mac, homeIp); } catch (FormatException ex) { return Result.Fail(ex.Message); }
                    last = sw.ElapsedMilliseconds;
                }
                if (FindRoute(c, out host) != null) return new Result { Ok = true, Seconds = (int)Math.Round(sw.Elapsed.TotalSeconds) };
                Thread.Sleep(500);
            }
            return Result.Fail("timeout");
        }

        // ---------- ssh ----------

        static string SshExe
        {
            get
            {
                var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"OpenSSH\ssh.exe");
                return File.Exists(p) ? p : "ssh";
            }
        }

        static string Quote(string arg)
        {
            return arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";
        }

        static ProcessStartInfo SshStart(Config c, string host, string remoteCmd)
        {
            var args = new List<string> { "-o", "BatchMode=yes", "-o", "ConnectTimeout=5", "-o", "StrictHostKeyChecking=accept-new",
                                          "-o", "ServerAliveInterval=2", "-o", "ServerAliveCountMax=2" };
            if (!string.IsNullOrWhiteSpace(c.SshKey))
                args.AddRange(new[] { "-i", Environment.ExpandEnvironmentVariables(c.SshKey.Trim()), "-o", "IdentitiesOnly=yes" });
            args.Add(c.User.Trim() + "@" + host);
            args.Add(remoteCmd);
            return new ProcessStartInfo(SshExe, string.Join(" ", args.Select(Quote)))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
        }

        /// <summary>Runs remoteCmd on host over SSH.</summary>
        static int Ssh(Config c, string host, string remoteCmd, int timeoutMs, out string output)
        {
            var psi = SshStart(c, host, remoteCmd);
            try
            {
                using (var p = Process.Start(psi))
                {
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    var errTask = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } output = "timed out"; return 124; }
                    var o = outTask.Result.Trim();
                    var e = errTask.Result.Trim();
                    output = p.ExitCode == 0 ? o : (e.Length > 0 ? e : o);
                    return p.ExitCode;
                }
            }
            catch (Exception ex) { output = "couldn't run ssh: " + ex.Message; return 127; }
        }

        static string LastLine(string text, string fallback)
        {
            var lines = (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            return lines.Length > 0 ? lines[lines.Length - 1] : fallback;
        }

        public static Result Sleep(Config c, int timeoutSec)
        {
            string host;
            if (FindRoute(c, out host) == null) return new Result { Ok = true, Already = true };
            Process p;
            try { p = Process.Start(SshStart(c, host, SleepCmd)); }
            catch (Exception ex) { return Result.Fail("couldn't run ssh: " + ex.Message); }
            using (p)
            {
                var errTask = p.StandardError.ReadToEndAsync();
                p.StandardOutput.ReadToEndAsync();
                var sw = Stopwatch.StartNew();
                try
                {
                    while (sw.Elapsed.TotalSeconds < timeoutSec)
                    {
                        bool exited = p.WaitForExit(1000);
                        if (FindRoute(c, out host) == null) return new Result { Ok = true, Seconds = (int)Math.Round(sw.Elapsed.TotalSeconds) };
                        if (exited && p.ExitCode != 0)   // an error while it's still awake: it failed
                            return Result.Fail(LastLine(errTask.Wait(2000) ? errTask.Result : "", "ssh exit " + p.ExitCode));
                    }
                    return Result.Fail("still awake");
                }
                finally
                {
                    if (!p.HasExited) try { p.Kill(); } catch { }
                }
            }
        }

        /// <summary>Asks the machine over SSH for its MAC and addresses (doesn't save them).</summary>
        public static Result Detect(Config c)
        {
            string host;
            if (FindRoute(c, out host) == null) return Result.Fail("It isn't answering. Wake it (or check the addresses) and try again.");
            string output;
            int code = Ssh(c, host, DetectCmd, 20000, out output);
            if (code != 0) return Result.Fail(LastLine(output, "ssh exit " + code));
            var info = new Dictionary<string, string>();
            foreach (var line in output.Split('\n'))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) info[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            return new Result { Ok = true, Info = info };
        }
    }
}
