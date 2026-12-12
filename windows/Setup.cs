// MicLink installer: a small per-user installer (no admin rights needed).
// Installs to %LOCALAPPDATA%\Programs\MicLink, adds a Start menu shortcut and an
// "Installed apps" entry, and can enable start-with-Windows.
//
//   MicLink-Setup.exe                     interactive
//   MicLink-Setup.exe /S [/noautostart] [/nolaunch]   silent
//
// C# 5 / .NET Framework 4.8. MicLink.exe is embedded as a resource at build time.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("MicLink Setup")]
[assembly: AssemblyProduct("MicLink")]
[assembly: AssemblyVersion(MicLinkSetup.Setup.Version + ".0")]
[assembly: AssemblyFileVersion(MicLinkSetup.Setup.Version + ".0")]

namespace MicLinkSetup
{
    internal static class Setup
    {
        public const string Version = "1.1.0";
        public const string Url = "https://github.com/hoenchioma/miclink";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MicLink";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MicLink"); }
        }
        static string ExePath { get { return Path.Combine(InstallDir, "MicLink.exe"); } }
        static string ShortcutPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "MicLink.lnk"); }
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
            foreach (var p in Process.GetProcessesByName("MicLink"))
            {
                try { p.Kill(); p.WaitForExit(3000); } catch { }
                p.Dispose();
            }
            Directory.CreateDirectory(InstallDir);
            using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("MicLink.exe"))
            using (var f = File.Create(ExePath))
                res.CopyTo(f);

            CreateShortcut(ShortcutPath, ExePath);

            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "MicLink");
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", "MicLink");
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
                if (autostart) k.SetValue("MicLink", "\"" + ExePath + "\"");
                else k.DeleteValue("MicLink", false);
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
                sc.Description = "MicLink - send this PC's microphone to a SteamOS device";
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
            Text = "MicLink " + Setup.Version + " Setup";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = SystemFonts.MessageBoxFont;
            ClientSize = new Size(440, 230);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var title = new Label { Text = "MicLink " + Setup.Version, AutoSize = true, Location = new Point(16, 14) };
            title.Font = new Font(Font.FontFamily, 14f, FontStyle.Bold);
            var body = new Label
            {
                Text = "Sends this PC's microphone to a Steam Deck or Steam Machine over your network, " +
                       "so games and voice chat there can hear you while you stream with Steam Link.\n\n" +
                       "Installs for your user only (no admin rights needed).",
                Location = new Point(16, 50), Size = new Size(408, 80)
            };
            autostart.Text = "Start MicLink when Windows starts"; autostart.Checked = true;
            autostart.SetBounds(16, 134, 400, 24);
            launch.Text = "Open MicLink when setup finishes"; launch.Checked = true;
            launch.SetBounds(16, 160, 400, 24);

            var install = new Button { Text = "Install" };
            install.SetBounds(240, 192, 90, 28);
            install.Click += (s, e) =>
            {
                try
                {
                    Cursor = Cursors.WaitCursor;
                    Setup.Install(autostart.Checked, launch.Checked);
                    MessageBox.Show(this, "MicLink is installed.\n\nLook for the microphone icon in the system tray " +
                        "(it may be hidden under the ^ arrow). Right-click it for options.",
                        "MicLink", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    Close();
                }
                catch (Exception ex)
                {
                    Cursor = Cursors.Default;
                    MessageBox.Show(this, "Setup failed: " + ex.Message, "MicLink", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            var cancel = new Button { Text = "Cancel" };
            cancel.SetBounds(336, 192, 90, 28);
            cancel.Click += (s, e) => Close();
            Controls.AddRange(new Control[] { title, body, autostart, launch, install, cancel });
            AcceptButton = install; CancelButton = cancel;
        }
    }
}
