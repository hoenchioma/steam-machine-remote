// Steam Machine Remote tray app: wake a SteamOS machine (Wake-on-LAN), put it to
// sleep (over SSH) and show whether it's awake. C# 5 / .NET Framework 4.8.
// https://github.com/hoenchioma/steam-machine-remote  (GPL-3.0)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Steam Machine Remote")]
[assembly: AssemblyProduct("Steam Machine Remote")]
[assembly: AssemblyVersion(SteamMachineRemote.Program.Version + ".0")]
[assembly: AssemblyFileVersion(SteamMachineRemote.Program.Version + ".0")]

namespace SteamMachineRemote
{
    internal sealed class Config
    {
        public string Name = "Steam Machine";
        public string User = "deck";
        public string HomeAddress = "";        // IP or name on the home network
        public string VpnAddress = "";         // optional: its address on Tailscale, ZeroTier, WireGuard...
        public string Mac = "";                // filled in by Detect
        public string SshKey = "";             // optional private key file

        public bool Configured { get { return HomeAddress.Trim().Length > 0 || VpnAddress.Trim().Length > 0; } }

        public static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SteamMachineRemote"); } }
        static string FilePath { get { return Path.Combine(Dir, "config.ini"); } }

        public static Config Load()
        {
            var c = new Config();
            try
            {
                if (!File.Exists(FilePath)) return c;
                foreach (var raw in File.ReadAllLines(FilePath))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = raw.Substring(0, eq).Trim(), v = raw.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "Name": c.Name = v; break;
                        case "User": c.User = v; break;
                        case "HomeAddress": c.HomeAddress = v; break;
                        case "VpnAddress": c.VpnAddress = v; break;
                        case "TailscaleAddress": if (c.VpnAddress.Length == 0) c.VpnAddress = v; break;   // 1.0.0 name
                        case "Mac": c.Mac = v; break;
                        case "SshKey": c.SshKey = v; break;
                    }
                }
            }
            catch { }
            if (c.Name.Length == 0) c.Name = "Steam Machine";
            if (c.User.Length == 0) c.User = "deck";
            return c;
        }

        public void Save()
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllLines(FilePath, new[]
            {
                "Name=" + Name, "User=" + User, "HomeAddress=" + HomeAddress,
                "VpnAddress=" + VpnAddress, "Mac=" + Mac, "SshKey=" + SshKey,
            });
        }

        public Config Clone() { return (Config)MemberwiseClone(); }
    }

    internal static class Autostart
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Value = "SteamMachineRemote";
        public static bool Enabled
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k != null && k.GetValue(Value) != null; }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(Key))
                {
                    if (value) k.SetValue(Value, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(Value, false);
                }
            }
        }
    }

    internal enum Look { Checking, Unconfigured, Awake, AsleepCanWake, Unreachable, Busy }

    internal sealed class TrayApp : ApplicationContext
    {
        Config cfg = Config.Load();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer { Interval = 4000 };
        readonly Dictionary<Look, Icon> icons = new Dictionary<Look, Icon>();
        readonly SynchronizationContext ui;
        Status status = new Status();
        string busy;                 // "wake" / "sleep" while one is running
        bool polling;
        SettingsForm settings;

        public TrayApp()
        {
            foreach (Look l in Enum.GetValues(typeof(Look))) icons[l] = MakeIcon(l);
            tray.Icon = icons[Look.Checking];
            tray.Text = "Steam Machine Remote";
            tray.Visible = true;
            tray.ContextMenuStrip = new ContextMenuStrip();   // first control: installs the WinForms sync context
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            tray.ContextMenuStrip.Opening += (s, e) => { BuildMenu(); e.Cancel = false; };
            tray.MouseUp += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                // Show the same menu on left click.
                var mi = typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
                if (mi != null) mi.Invoke(tray, null);
            };
            poll.Tick += (s, e) => Refresh();
            poll.Start();
            Refresh();
            if (!cfg.Configured) ShowSettings();
        }

        public Config Cfg { get { return cfg; } }

        public void Apply(Config c)
        {
            cfg = c;
            cfg.Save();
            Refresh();
        }

        // ---------- status ----------

        void Refresh()
        {
            if (polling || busy != null) return;
            polling = true;
            var c = cfg.Clone();
            Task.Run(() => Remote.GetStatus(c)).ContinueWith(t =>
                ui.Post(_ =>
                {
                    polling = false;
                    if (t.Status == TaskStatus.RanToCompletion && busy == null) { status = t.Result; Show(); }
                }, null));
        }

        string StateText
        {
            get
            {
                if (busy == "wake") return "Waking...";
                if (busy == "sleep") return "Going to sleep...";
                switch (status.State)
                {
                    case State.Unconfigured: return "Not set up yet: open Settings";
                    case State.Awake: return status.Via == "vpn" ? "Awake (over VPN)" : "Awake (home network)";
                    case State.Asleep: return status.AtHome ? "Asleep or off" : "Unreachable (asleep, off, or VPN down)";
                    default: return "Checking...";
                }
            }
        }

        string WakeText
        {
            get
            {
                if (status.State == State.Unconfigured || status.State == State.Checking) return null;
                if (status.CanWake) return "Can wake it from here (home network)";
                if (status.WakeReason == "no_mac") return "Can't wake yet: run Detect in Settings while it's awake";
                return "Away from home: can sleep it over your VPN, but can't wake it";
            }
        }

        Look CurrentLook
        {
            get
            {
                if (busy != null) return Look.Busy;
                switch (status.State)
                {
                    case State.Unconfigured: return Look.Unconfigured;
                    case State.Awake: return Look.Awake;
                    case State.Asleep: return status.CanWake ? Look.AsleepCanWake : Look.Unreachable;
                    default: return Look.Checking;
                }
            }
        }

        void Show()
        {
            tray.Icon = icons[CurrentLook];
            var tip = cfg.Name + ": " + StateText;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        // ---------- actions ----------

        void Run(string action)
        {
            if (busy != null) return;
            busy = action;
            Show();
            var c = cfg.Clone();
            Task.Run(() => action == "wake" ? Remote.Wake(c, 60) : Remote.Sleep(c, 30)).ContinueWith(t =>
                ui.Post(_ =>
                {
                    busy = null;
                    var r = t.Status == TaskStatus.RanToCompletion ? t.Result : Result.Fail(t.Exception == null ? "failed" : t.Exception.GetBaseException().Message);
                    string msg;
                    if (action == "wake")
                        msg = r.Ok ? (r.Already ? "It's already awake." : "Awake after " + r.Seconds + " s.") : WakeFailure(r.Reason);
                    else
                        msg = r.Ok ? (r.Already ? "It's already asleep." : "It's asleep.") : "Couldn't put it to sleep: " + r.Reason;
                    tray.ShowBalloonTip(4000, cfg.Name, msg, r.Ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
                    Show();
                    Refresh();
                }, null));
        }

        static string WakeFailure(string reason)
        {
            if (reason == "away") return "You're away from its home network, so it can't be woken from here.";
            if (reason == "no_mac") return "Its MAC address isn't known yet: run Detect in Settings while it's awake.";
            if (reason == "timeout") return "No answer after 60 s. Is it plugged in and on Ethernet?";
            return reason;
        }

        void BuildMenu()
        {
            var m = tray.ContextMenuStrip;
            m.Items.Clear();
            m.Items.Add(new ToolStripMenuItem(cfg.Name + ": " + StateText) { Enabled = false });
            var hint = WakeText;
            if (hint != null && status.State != State.Awake) m.Items.Add(new ToolStripMenuItem(hint) { Enabled = false });
            m.Items.Add(new ToolStripSeparator());
            bool awake = status.State == State.Awake;
            var wake = new ToolStripMenuItem("Wake " + cfg.Name) { Enabled = busy == null && !awake && status.CanWake };
            wake.Click += (s, e) => Run("wake");
            var sleep = new ToolStripMenuItem("Sleep " + cfg.Name) { Enabled = busy == null && awake };
            sleep.Click += (s, e) => Run("sleep");
            m.Items.Add(wake);
            m.Items.Add(sleep);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Settings...", null, (s, e) => ShowSettings());
            var auto = new ToolStripMenuItem("Start with Windows") { Checked = Autostart.Enabled };
            auto.Click += (s, e) => { Autostart.Enabled = !Autostart.Enabled; };
            m.Items.Add(auto);
            m.Items.Add("About Steam Machine Remote " + Program.Version, null, (s, e) =>
            {
                try { Process.Start(new ProcessStartInfo(Program.Url) { UseShellExecute = true }); } catch { }
            });
            m.Items.Add("Exit", null, (s, e) => ExitThread());
        }

        void ShowSettings()
        {
            if (settings == null || settings.IsDisposed) settings = new SettingsForm(this);
            settings.Show(); settings.WindowState = FormWindowState.Normal; settings.Activate();
        }

        protected override void ExitThreadCore()
        {
            poll.Stop();
            tray.Visible = false;
            tray.Dispose();
            base.ExitThreadCore();
        }

        // ---------- icons: a power symbol on a coloured disc ----------
        static Icon MakeIcon(Look l)
        {
            Color c;
            switch (l)
            {
                case Look.Awake: c = Color.FromArgb(46, 160, 67); break;          // green
                case Look.AsleepCanWake: c = Color.FromArgb(110, 118, 129); break; // grey
                case Look.Unreachable: c = Color.FromArgb(110, 118, 129); break;   // grey outline
                case Look.Unconfigured: c = Color.FromArgb(210, 140, 0); break;    // orange
                case Look.Busy: c = Color.FromArgb(9, 105, 218); break;            // blue
                default: c = Color.FromArgb(160, 160, 160); break;
            }
            bool hollow = l == Look.Unreachable || l == Look.Checking;
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                if (hollow) using (var p = new Pen(c, 3)) g.DrawEllipse(p, 2, 2, 27, 27);
                else using (var b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 30, 30);
                var fg = hollow ? c : Color.White;
                using (var p = new Pen(fg, 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawArc(p, 9, 10, 14, 14, -60, 300);   // ring with a gap at the top
                    g.DrawLine(p, 16, 7, 16, 16);            // stem
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    internal sealed class SettingsForm : Form
    {
        readonly TrayApp app;
        readonly TextBox name = new TextBox(), home = new TextBox(), vpn = new TextBox(),
                         user = new TextBox(), key = new TextBox(), mac = new TextBox();
        readonly Label detectInfo = new Label();
        readonly Button detect = new Button(), copySetup = new Button();
        readonly CheckBox autostart = new CheckBox();

        public SettingsForm(TrayApp app)
        {
            this.app = app;
            var c = app.Cfg;
            Text = "Steam Machine Remote - Settings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(470, 520);
            Font = SystemFonts.MessageBoxFont;

            int y = 12;
            y = Row("Name (shown in the menu)", name, c.Name, null, y);
            y = Row("Home address: IP or name on your home network", home, c.HomeAddress, "e.g. steammachine.local or 192.168.x.x", y);
            y = Row("VPN address (optional: status and sleep when you're away)", vpn, c.VpnAddress, "Tailscale, ZeroTier, WireGuard... e.g. steammachine or 100.x.y.z", y);
            y = Row("SSH user (needs passwordless SSH: a key or Tailscale SSH)", user, c.User, "deck", y);

            AddLabel("SSH key file (optional; empty = your SSH defaults)", y); y += 20;
            key.SetBounds(14, y, 360, 24); key.Text = c.SshKey; Controls.Add(key);
            var browse = new Button { Text = "Browse...", Bounds = new Rectangle(380, y - 1, 76, 26) };
            browse.Click += (s, e) =>
            {
                using (var d = new OpenFileDialog { Title = "SSH private key", InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh") })
                    if (d.ShowDialog(this) == DialogResult.OK) key.Text = d.FileName;
            };
            Controls.Add(browse); y += 36;

            y = Row("MAC address (filled in by Detect; needed to wake it)", mac, c.Mac, "aa:bb:cc:dd:ee:ff", y);

            detect.Text = "Detect"; detect.SetBounds(14, y, 100, 28);
            detect.Click += (s, e) => RunDetect();
            Controls.Add(detect);
            detectInfo.SetBounds(122, y - 2, 334, 48);
            detectInfo.Text = "Asks it over SSH for its MAC and addresses. It must be awake.";
            Controls.Add(detectInfo); y += 50;

            copySetup.Text = "Copy sleep setup command"; copySetup.SetBounds(14, y, 190, 28); copySetup.Visible = false;
            copySetup.Click += (s, e) =>
            {
                Clipboard.SetText(Remote.SleepRuleSetup);
                MessageBox.Show(this, "Copied. On the Steam Machine, open Konsole in Desktop Mode, paste it, press Enter and type the deck password.\n\n" +
                    "It allows exactly one command, `systemctl suspend`, to run without a password (see the README).\n\n" + Remote.SleepRuleSetup,
                    "Set up remote sleep", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            Controls.Add(copySetup); y += 36;

            autostart.Text = "Start with Windows"; autostart.Checked = Autostart.Enabled;
            autostart.SetBounds(14, y, 300, 24); Controls.Add(autostart);

            var ok = new Button { Text = "Save", DialogResult = DialogResult.None, Bounds = new Rectangle(290, ClientSize.Height - 40, 80, 28) };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(376, ClientSize.Height - 40, 80, 28) };
            ok.Click += (s, e) => { app.Apply(Read()); if (autostart.Checked != Autostart.Enabled) Autostart.Enabled = autostart.Checked; Close(); };
            cancel.Click += (s, e) => Close();
            Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
        }

        void AddLabel(string text, int y) { Controls.Add(new Label { Text = text, AutoSize = true, Location = new Point(12, y) }); }

        int Row(string label, TextBox box, string value, string cue, int y)
        {
            AddLabel(label, y); y += 20;
            box.SetBounds(14, y, 442, 24); box.Text = value;
            if (cue != null) SetCue(box, cue);
            Controls.Add(box);
            return y + 36;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
        static void SetCue(TextBox b, string cue) { b.HandleCreated += (s, e) => SendMessage(b.Handle, 0x1501 /*EM_SETCUEBANNER*/, (IntPtr)1, cue); }

        Config Read()
        {
            var c = app.Cfg.Clone();
            c.Name = name.Text.Trim().Length > 0 ? name.Text.Trim() : "Steam Machine";
            c.HomeAddress = home.Text.Trim();
            c.VpnAddress = vpn.Text.Trim();
            c.User = user.Text.Trim().Length > 0 ? user.Text.Trim() : "deck";
            c.SshKey = key.Text.Trim();
            c.Mac = mac.Text.Trim();
            return c;
        }

        void RunDetect()
        {
            var c = Read();
            detect.Enabled = false;
            detectInfo.Text = "Detecting...";
            Task.Run(() => Remote.Detect(c)).ContinueWith(t => BeginInvoke((Action)(() =>
            {
                detect.Enabled = true;
                var r = t.Status == TaskStatus.RanToCompletion ? t.Result : Result.Fail("failed");
                if (!r.Ok) { detectInfo.Text = "Detect failed: " + r.Reason; return; }
                string v;
                if (r.Info.TryGetValue("mac", out v) && v.Length > 0) mac.Text = v;
                if (home.Text.Trim().Length == 0 && r.Info.TryGetValue("home_ip", out v)) home.Text = v;
                if (vpn.Text.Trim().Length == 0 && r.Info.TryGetValue("vpn_ip", out v)) vpn.Text = v;
                string n, wired, ready;
                r.Info.TryGetValue("name", out n);
                r.Info.TryGetValue("wired", out wired);
                r.Info.TryGetValue("sleep_ready", out ready);
                var text = "Found " + n + " (" + mac.Text + ").";
                if (wired == "no") text += " It's on Wi-Fi: Wake-on-LAN usually needs Ethernet.";
                text += ready == "yes" ? " Remote sleep is ready." : " Remote sleep needs a one-time sudo rule: see below.";
                detectInfo.Text = text + " Save to keep.";
                copySetup.Visible = ready != "yes";
            })));
        }
    }

    internal static class Program
    {
        public const string Version = "1.0.2";
        public const string Url = "https://github.com/hoenchioma/steam-machine-remote";

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
            {
                Uninstall();
                return;
            }
            bool first;
            using (new Mutex(true, "SteamMachineRemote-single-instance", out first))
            {
                if (!first) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }

        // Removes what SteamMachineRemote-Setup.exe installed (per-user, no admin rights).
        // Run by Settings -> Apps -> Installed apps -> Uninstall.
        static void Uninstall()
        {
            const string name = "Steam Machine Remote";
            Application.EnableVisualStyles();
            if (MessageBox.Show("Uninstall " + name + "?", name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            int self = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcessesByName("SteamMachineRemote"))
            {
                if (p.Id != self) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
                p.Dispose();
            }
            try { Autostart.Enabled = false; } catch { }
            try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), name + ".lnk")); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\SteamMachineRemote", false); } catch { }
            if (Directory.Exists(Config.Dir) &&
                MessageBox.Show("Also delete your settings?", name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                try { Directory.Delete(Config.Dir, true); } catch { }
            }
            // The running exe can't delete itself: remove the folder a moment after we exit.
            var dir = Path.GetDirectoryName(Application.ExecutablePath);
            Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + dir + "\"")
            { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
            MessageBox.Show(name + " was uninstalled.", name, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }
}
