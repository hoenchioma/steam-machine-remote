// Steam Machine Remote installer: a small per-user installer (no admin rights
// needed). Installs to %LOCALAPPDATA%\Programs\SteamMachineRemote, adds a Start
// menu shortcut and an "Installed apps" entry, and can enable start-with-Windows.
// Settings (%APPDATA%\SteamMachineRemote) are kept, so it also updates in place.
//
//   SteamMachineRemote-Setup.exe                                interactive
//   SteamMachineRemote-Setup.exe /S [/noautostart] [/nolaunch]  silent
//
// C# 5 / .NET Framework 4.8. SteamMachineRemote.exe is embedded at build time.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Steam Machine Remote Setup")]
[assembly: AssemblyProduct("Steam Machine Remote")]
[assembly: AssemblyVersion(SteamMachineRemoteSetup.Setup.Version + ".0")]
[assembly: AssemblyFileVersion(SteamMachineRemoteSetup.Setup.Version + ".0")]

namespace SteamMachineRemoteSetup
{
    internal static class Setup
    {
        public const string Version = "1.0.1";
        public const string Url = "https://github.com/hoenchioma/steam-machine-remote";
        public const string Name = "Steam Machine Remote";
        const string ExeName = "SteamMachineRemote.exe";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SteamMachineRemote";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "SteamMachineRemote";

        static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SteamMachineRemote"); }
        }
        static string ExePath { get { return Path.Combine(InstallDir, ExeName); } }
        static string ShortcutPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Name + ".lnk"); }
        }

        [STAThread]
        static int Main(string[] args)
        {
            bool silent = args.Any(a => a.Equals("/S", StringComparison.OrdinalIgnoreCase));
            bool autostart = !args.Any(a => a.Equals("/noautostart", StringComparison.OrdinalIgnoreCase));
            bool launch = !args.Any(a => a.Equals("/nolaunch", StringComparison.OrdinalIgnoreCase));
            if (silent)
            {
                try { Install(autostart, launch); return 0; }
                catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
            }
            Application.EnableVisualStyles();
            Application.Run(new SetupForm());
            return 0;
        }

        public static void Install(bool autostart, bool launch)
        {
            // Close a running copy so the file can be replaced (upgrade).
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
            {
                try { p.Kill(); p.WaitForExit(3000); } catch { }
                p.Dispose();
            }
            Directory.CreateDirectory(InstallDir);
            using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream(ExeName))
            using (var f = File.Create(ExePath))
                res.CopyTo(f);

            CreateShortcut(ShortcutPath, ExePath);

            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", Name);
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", Name);
                k.SetValue("DisplayIcon", ExePath);
                k.SetValue("InstallLocation", InstallDir);
                k.SetValue("UninstallString", "\"" + ExePath + "\" --uninstall");
                k.SetValue("URLInfoAbout", Url);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("EstimatedSize", (int)(new FileInfo(ExePath).Length / 1024), RegistryValueKind.DWord);
            }
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (autostart) k.SetValue(RunValue, "\"" + ExePath + "\"");
                else k.DeleteValue(RunValue, false);
            }
            if (launch) Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = true });
        }

        static void CreateShortcut(string lnk, string target)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return;
            object shell = Activator.CreateInstance(t);
            try
            {
                dynamic sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                sc.TargetPath = target;
                sc.WorkingDirectory = Path.GetDirectoryName(target);
                sc.Description = "Steam Machine Remote - wake, sleep and check on a SteamOS machine";
                sc.IconLocation = target + ",0";
                sc.Save();
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }
    }

    internal sealed class SetupForm : Form
    {
        readonly CheckBox autostart = new CheckBox(), launch = new CheckBox();

        public SetupForm()
        {
            Text = Setup.Name + " " + Setup.Version + " Setup";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = SystemFonts.MessageBoxFont;
            ClientSize = new Size(440, 240);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var title = new Label { Text = Setup.Name + " " + Setup.Version, AutoSize = true, Location = new Point(16, 14) };
            title.Font = new Font(Font.FontFamily, 14f, FontStyle.Bold);
            var body = new Label
            {
                Text = "Wakes your Steam Machine over the home network, puts it to sleep over SSH, " +
                       "and shows whether it's on, from the system tray.\n\n" +
                       "Installs for your user only (no admin rights needed). Your settings are kept when updating.",
                Location = new Point(16, 50), Size = new Size(408, 86)
            };
            autostart.Text = "Start " + Setup.Name + " when Windows starts"; autostart.Checked = true;
            autostart.SetBounds(16, 142, 400, 24);
            launch.Text = "Open " + Setup.Name + " when setup finishes"; launch.Checked = true;
            launch.SetBounds(16, 168, 400, 24);

            var install = new Button { Text = "Install" };
            install.SetBounds(240, 202, 90, 28);
            install.Click += (s, e) =>
            {
                try
                {
                    Cursor = Cursors.WaitCursor;
                    Setup.Install(autostart.Checked, launch.Checked);
                    MessageBox.Show(this, Setup.Name + " is installed.\n\nLook for the power icon in the system tray " +
                        "(it may be hidden under the ^ arrow) and click it. Settings opens on first run.",
                        Setup.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    Close();
                }
                catch (Exception ex)
                {
                    Cursor = Cursors.Default;
                    MessageBox.Show(this, "Setup failed: " + ex.Message, Setup.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            var cancel = new Button { Text = "Cancel" };
            cancel.SetBounds(336, 202, 90, 28);
            cancel.Click += (s, e) => Close();
            Controls.AddRange(new Control[] { title, body, autostart, launch, install, cancel });
            AcceptButton = install; CancelButton = cancel;
        }
    }
}
