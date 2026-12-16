// MicLink tray app: sends this PC's microphone to a MicLink receiver (e.g. a
// SteamOS machine) while chosen programs are running. C# 5 / .NET Framework 4.8.
// https://github.com/hoenchioma/miclink  (GPL-3.0)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("MicLink")]
[assembly: System.Reflection.AssemblyProduct("MicLink")]
[assembly: System.Reflection.AssemblyVersion(MicLink.Program.Version + ".0")]
[assembly: System.Reflection.AssemblyFileVersion(MicLink.Program.Version + ".0")]

namespace MicLink
{
    internal sealed class Config
    {
        public bool Enabled = true;
        public bool Muted = false;
        public string Host = "";                   // receiver IPs or names, comma-separated; set in Settings
        public string Active = "";                 // which of them to send to (tray menu "Send to")
        public int Port = 47800;
        public string DisplayName = "";            // empty = PC name
        public bool FollowDefault = true;
        public string ManualMicId = "";
        public string ManualMicName = "";
        public bool AlwaysSend = false;
        public bool NoiseSuppression = true;
        public List<string> Triggers = new List<string> { "SteamLink.exe" };

        static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicLink"); } }
        public static void Log(string line)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var f = Path.Combine(Dir, "miclink.log");
                if (File.Exists(f) && new FileInfo(f).Length > 256 * 1024) File.Delete(f);
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + Environment.NewLine);
            }
            catch { }
        }

        static string FilePath { get { return Path.Combine(Dir, "config.ini"); } }

        public static string[] SplitHosts(string hosts)
        {
            return (hosts ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        }

        public string[] Receivers { get { return SplitHosts(Host); } }

        /// <summary>The receiver to send to: the one picked in the tray menu, else the first listed.</summary>
        public string ActiveHost
        {
            get
            {
                var all = Receivers;
                foreach (var h in all) if (string.Equals(h, Active, StringComparison.OrdinalIgnoreCase)) return h;
                return all.Length > 0 ? all[0] : "";
            }
        }

        public string EffectiveName
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(DisplayName)) return DisplayName.Trim();
                try { return Dns.GetHostName(); } catch { return Environment.MachineName; }
            }
        }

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
                        case "Enabled": c.Enabled = v == "true"; break;
                        case "Muted": c.Muted = v == "true"; break;
                        case "Host": c.Host = v; break;
                        case "Active": c.Active = v; break;
                        case "Port": int.TryParse(v, out c.Port); break;
                        case "DisplayName": c.DisplayName = v; break;
                        case "FollowDefault": c.FollowDefault = v == "true"; break;
                        case "ManualMicId": c.ManualMicId = v; break;
                        case "ManualMicName": c.ManualMicName = v; break;
                        case "AlwaysSend": c.AlwaysSend = v == "true"; break;
                        case "NoiseSuppression": c.NoiseSuppression = v == "true"; break;
                        case "Triggers":
                            c.Triggers = v.Split(';').Select(s => s.Trim()).Where(s => s.Length > 0).ToList(); break;
                    }
                }
            }
            catch { }
            if (c.Port <= 0) c.Port = 47800;
            return c;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllLines(FilePath, new[]
                {
                    "Enabled=" + (Enabled ? "true" : "false"),
                    "Muted=" + (Muted ? "true" : "false"),
                    "Host=" + Host,
                    "Active=" + Active,
                    "Port=" + Port,
                    "DisplayName=" + DisplayName,
                    "FollowDefault=" + (FollowDefault ? "true" : "false"),
                    "ManualMicId=" + ManualMicId,
                    "ManualMicName=" + ManualMicName,
                    "AlwaysSend=" + (AlwaysSend ? "true" : "false"),
                    "NoiseSuppression=" + (NoiseSuppression ? "true" : "false"),
                    "Triggers=" + string.Join(";", Triggers),
                });
            }
            catch { }
        }
    }

    internal static class Autostart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public static bool Enabled
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("MicLink") != null;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue("MicLink", "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue("MicLink", false);
                }
            }
        }
    }

    internal enum TrayState { Off, Waiting, Sending, Muted, Problem }

    internal sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, int mods, int vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        const int WM_HOTKEY = 0x0312;
        public event EventHandler Pressed;
        public readonly bool Registered;

        public HotkeyWindow()
        {
            CreateHandle(new CreateParams());
            Registered = RegisterHotKey(Handle, 1, 0x1 /*Alt*/ | 0x2 /*Ctrl*/ | 0x4000 /*NoRepeat*/, (int)Keys.M);
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && Pressed != null) Pressed(this, EventArgs.Empty);
            base.WndProc(ref m);
        }
        public void Dispose() { UnregisterHotKey(Handle, 1); DestroyHandle(); }
    }

    internal sealed class TrayApp : ApplicationContext
    {
        readonly Config cfg = Config.Load();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly HotkeyWindow hotkey = new HotkeyWindow();
        readonly Dictionary<TrayState, Icon> icons = new Dictionary<TrayState, Icon>();
        Streamer streamer;
        MicInfo currentMic;
        bool usingFallback;
        string triggerFound;
        string problem;
        TrayState state = TrayState.Off;
        SettingsForm settings;
        DateTime retryAfter = DateTime.MinValue;
        string lastLogged;

        public TrayApp()
        {
            foreach (TrayState s in Enum.GetValues(typeof(TrayState))) icons[s] = MakeIcon(s);
            tray.Icon = icons[TrayState.Off];
            tray.Text = "MicLink";
            tray.Visible = true;
            tray.ContextMenuStrip = new ContextMenuStrip();
            tray.ContextMenuStrip.Opening += (s, e) => { BuildMenu(); e.Cancel = false; };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowSettings(); };
            hotkey.Pressed += (s, e) => ToggleMute();
            tick.Tick += (s, e) => Update();
            tick.Start();
            Update();
            if (cfg.Host.Length == 0) ShowSettings();   // first run: ask where to send
        }

        public Config Cfg { get { return cfg; } }
        public Streamer Current { get { return streamer; } }
        public string StatusText { get; private set; }

        // ---------- state machine ----------
        string RunningTrigger()
        {
            foreach (var t in cfg.Triggers)
            {
                var name = t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? t.Substring(0, t.Length - 4) : t;
                var procs = Process.GetProcessesByName(name);
                bool any = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (any) return t;
            }
            return null;
        }

        MicInfo DesiredMic(out bool fallback)
        {
            fallback = false;
            if (!cfg.FollowDefault && cfg.ManualMicId.Length > 0)
            {
                var mics = CoreAudio.ListActiveMics();
                var m = mics.FirstOrDefault(x => x.Id == cfg.ManualMicId)
                     ?? mics.FirstOrDefault(x => x.Name == cfg.ManualMicName);
                if (m != null) return m;
                fallback = true;
            }
            return CoreAudio.DefaultMic();
        }

        public void Update()
        {
            problem = null;
            string target = cfg.ActiveHost;
            triggerFound = cfg.AlwaysSend ? "always on" : RunningTrigger();
            bool shouldSend = cfg.Enabled && triggerFound != null;
            MicInfo want = null;
            if (shouldSend)
            {
                try { want = DesiredMic(out usingFallback); } catch (Exception ex) { problem = ex.Message; }
                if (want == null && problem == null) problem = "No microphone found";
            }

            bool restart = streamer != null && (!shouldSend || want == null || streamer.DeviceId != want.Id ||
                                                streamer.Host != target || !streamer.IsAlive);
            if (restart) { StopStreamer(); }

            if (shouldSend && target.Length == 0) problem = "No receiver set - left-click to open Settings";
            if (shouldSend && want != null && target.Length > 0 && streamer == null && DateTime.UtcNow >= retryAfter)
            {
                currentMic = want;
                streamer = new Streamer(want.Id, target, cfg.Port, () => cfg.EffectiveName, () => cfg.Muted, () => cfg.NoiseSuppression);
                streamer.Start();
            }
            if (streamer != null && streamer.Unresolved && problem == null)
                problem = "Can't find receiver '" + streamer.Host + "' - check the name/IP in Settings";
            if (streamer != null && streamer.Error != null)
            {
                problem = "Mic error: " + streamer.Error;
                StopStreamer();
                retryAfter = DateTime.UtcNow.AddSeconds(5);
            }

            if (!cfg.Enabled) { state = TrayState.Off; StatusText = "Off"; }
            else if (problem != null) { state = TrayState.Problem; StatusText = problem; }
            else if (!shouldSend) { state = TrayState.Waiting; StatusText = "Waiting for " + string.Join(", ", cfg.Triggers); }
            else if (cfg.Muted) { state = TrayState.Muted; StatusText = "Muted (Ctrl+Alt+M)"; }
            else
            {
                state = TrayState.Sending;
                StatusText = "Sending " + (currentMic != null ? currentMic.Name : "mic") +
                             (usingFallback ? " (fallback)" : cfg.FollowDefault ? " (Windows default)" : " (manual)") +
                             " to " + target + (cfg.NoiseSuppression ? " | noise suppression on" : "");
            }
            if (StatusText != lastLogged) { Config.Log(StatusText); lastLogged = StatusText; }
            tray.Icon = icons[state];
            var tip = "MicLink: " + StatusText;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 62) + "…" : tip;
        }

        public void RestartStream()
        {
            StopStreamer();
            retryAfter = DateTime.MinValue;
            Update();
        }

        void StopStreamer()
        {
            if (streamer == null) return;
            var s = streamer; streamer = null;
            s.Dispose();
        }

        // ---------- actions ----------
        public void ToggleMute()
        {
            cfg.Muted = !cfg.Muted; cfg.Save();
            ThreadPool.QueueUserWorkItem(_ => { try { Console.Beep(cfg.Muted ? 440 : 880, 90); } catch { } });
            Update();
        }

        void ShowSettings()
        {
            if (settings == null || settings.IsDisposed) settings = new SettingsForm(this);
            settings.Show(); settings.WindowState = FormWindowState.Normal; settings.Activate();
        }

        void BuildMenu()
        {
            var m = tray.ContextMenuStrip;
            m.Items.Clear();
            m.Items.Add(new ToolStripMenuItem(StatusText) { Enabled = false });
            m.Items.Add(new ToolStripSeparator());

            var en = new ToolStripMenuItem("Enabled") { Checked = cfg.Enabled };
            en.Click += (s, e) => { cfg.Enabled = !cfg.Enabled; cfg.Save(); Update(); };
            m.Items.Add(en);
            var mute = new ToolStripMenuItem("Mute", null, null, Keys.Control | Keys.Alt | Keys.M) { Checked = cfg.Muted };
            mute.Click += (s, e) => ToggleMute();
            m.Items.Add(mute);

            var mic = new ToolStripMenuItem("Microphone");
            var def = new ToolStripMenuItem("Follow Windows default") { Checked = cfg.FollowDefault };
            def.Click += (s, e) => { cfg.FollowDefault = true; cfg.Save(); Update(); };
            mic.DropDownItems.Add(def);
            mic.DropDownItems.Add(new ToolStripSeparator());
            var mics = new List<MicInfo>();
            try { mics = CoreAudio.ListActiveMics(); } catch { }
            bool manualListed = false;
            foreach (var mi in mics)
            {
                var info = mi;
                bool chosen = !cfg.FollowDefault && (info.Id == cfg.ManualMicId);
                manualListed |= chosen;
                var item = new ToolStripMenuItem(info.Name) { Checked = chosen };
                item.Click += (s, e) => { cfg.FollowDefault = false; cfg.ManualMicId = info.Id; cfg.ManualMicName = info.Name; cfg.Save(); Update(); };
                mic.DropDownItems.Add(item);
            }
            if (!cfg.FollowDefault && !manualListed && cfg.ManualMicName.Length > 0)
                mic.DropDownItems.Add(new ToolStripMenuItem(cfg.ManualMicName + " (not connected)") { Checked = true, Enabled = false });
            m.Items.Add(mic);

            var receivers = cfg.Receivers;
            if (receivers.Length > 1)
            {
                var to = new ToolStripMenuItem("Send to");
                string active = cfg.ActiveHost;
                foreach (var h in receivers)
                {
                    var host = h;
                    var item = new ToolStripMenuItem(host) { Checked = host == active };
                    item.Click += (s, e) => { cfg.Active = host; cfg.Save(); Update(); };
                    to.DropDownItems.Add(item);
                }
                m.Items.Add(to);
            }

            var ns = new ToolStripMenuItem("Noise suppression (RNNoise)") { Checked = cfg.NoiseSuppression };
            ns.Click += (s, e) => { cfg.NoiseSuppression = !cfg.NoiseSuppression; cfg.Save(); Update(); };
            m.Items.Add(ns);

            var when = new ToolStripMenuItem("Send");
            var onlyTrig = new ToolStripMenuItem("Only while " + string.Join(", ", cfg.Triggers) + " runs") { Checked = !cfg.AlwaysSend };
            onlyTrig.Click += (s, e) => { cfg.AlwaysSend = false; cfg.Save(); Update(); };
            var always = new ToolStripMenuItem("Always") { Checked = cfg.AlwaysSend };
            always.Click += (s, e) => { cfg.AlwaysSend = true; cfg.Save(); Update(); };
            when.DropDownItems.Add(onlyTrig); when.DropDownItems.Add(always);
            m.Items.Add(when);

            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Settings…", null, (s, e) => ShowSettings());
            var auto = new ToolStripMenuItem("Start with Windows") { Checked = Autostart.Enabled };
            auto.Click += (s, e) => { Autostart.Enabled = !Autostart.Enabled; };
            m.Items.Add(auto);
            m.Items.Add("About MicLink " + Program.Version, null, (s, e) =>
            {
                try { Process.Start(new ProcessStartInfo(Program.Url) { UseShellExecute = true }); } catch { }
            });
            m.Items.Add("Exit", null, (s, e) => ExitThread());
        }

        protected override void ExitThreadCore()
        {
            tick.Stop();
            StopStreamer();
            hotkey.Dispose();
            tray.Visible = false;
            tray.Dispose();
            base.ExitThreadCore();
        }

        // ---------- icons ----------
        static Icon MakeIcon(TrayState s)
        {
            Color c;
            switch (s)
            {
                case TrayState.Sending: c = Color.FromArgb(46, 160, 67); break;
                case TrayState.Muted: c = Color.FromArgb(207, 34, 46); break;
                case TrayState.Problem: c = Color.FromArgb(210, 140, 0); break;
                case TrayState.Waiting: c = Color.FromArgb(9, 105, 218); break;
                default: c = Color.FromArgb(120, 120, 120); break;
            }
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var b = new SolidBrush(c))
                {
                    if (s == TrayState.Waiting)
                        using (var p = new Pen(c, 3)) g.DrawEllipse(p, 2, 2, 27, 27);
                    else g.FillEllipse(b, 1, 1, 30, 30);
                }
                Color fg = s == TrayState.Waiting ? c : Color.White;
                using (var fb = new SolidBrush(fg))
                using (var fp = new Pen(fg, 2.2f))
                {
                    using (var path = new GraphicsPath())
                    {   // mic capsule
                        path.AddArc(12, 6, 8, 8, 180, 180);
                        path.AddLine(20, 10, 20, 15);
                        path.AddArc(12, 11, 8, 8, 0, 180);
                        path.CloseFigure();
                        g.FillPath(fb, path);
                    }
                    g.DrawArc(fp, 9, 9, 14, 12, 0, 180);   // holder
                    g.DrawLine(fp, 16, 21, 16, 25);        // stand
                    g.DrawLine(fp, 12, 25.5f, 20, 25.5f);
                    if (s == TrayState.Muted || s == TrayState.Off)
                        using (var slash = new Pen(fg, 2.6f)) g.DrawLine(slash, 8, 24, 24, 7);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    internal sealed class SettingsForm : Form
    {
        readonly TrayApp app;
        readonly TextBox name = new TextBox(), host = new TextBox(), triggers = new TextBox();
        readonly ComboBox running = new ComboBox(), micBox = new ComboBox();
        readonly CheckBox autostart = new CheckBox(), noise = new CheckBox();
        readonly ProgressBar meter = new ProgressBar();
        readonly Label status = new Label();
        readonly System.Windows.Forms.Timer meterTimer = new System.Windows.Forms.Timer { Interval = 50 };

        public SettingsForm(TrayApp app)
        {
            this.app = app;
            var c = app.Cfg;
            Text = "MicLink settings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(460, 490);
            Font = SystemFonts.MessageBoxFont;

            int y = 14;
            AddLabel("Display name (shown on the receiver as \"<name> Mic\")", y); y += 20;
            name.SetBounds(14, y, 430, 24); name.Text = c.DisplayName;
            SetCue(name, "Default: " + DefaultName()); Controls.Add(name); y += 36;

            AddLabel("Receivers: Steam Deck / Steam Machine IPs or names (comma-separated)", y); y += 20;
            host.SetBounds(14, y, 430, 24); host.Text = c.Host;
            SetCue(host, "e.g. steamdeck.local - list several and pick one from the tray menu"); Controls.Add(host); y += 36;

            AddLabel("Microphone", y); y += 20;
            micBox.DropDownStyle = ComboBoxStyle.DropDownList; micBox.SetBounds(14, y, 430, 24);
            micBox.Items.Add("Follow Windows default");
            List<MicInfo> mics;
            try { mics = CoreAudio.ListActiveMics(); } catch { mics = new List<MicInfo>(); }
            foreach (var mi in mics) micBox.Items.Add(mi);
            if (!c.FollowDefault && !mics.Any(x => x.Id == c.ManualMicId) && c.ManualMicName.Length > 0)
                micBox.Items.Add(new MicInfo { Id = c.ManualMicId, Name = c.ManualMicName + " (not connected)" });
            micBox.SelectedIndex = 0;
            if (!c.FollowDefault)
                for (int i = 1; i < micBox.Items.Count; i++)
                    if (((MicInfo)micBox.Items[i]).Id == c.ManualMicId) { micBox.SelectedIndex = i; break; }
            Controls.Add(micBox); y += 36;

            AddLabel("Send only while one of these programs runs (one per line)", y); y += 20;
            triggers.Multiline = true; triggers.ScrollBars = ScrollBars.Vertical;
            triggers.SetBounds(14, y, 430, 80); triggers.Text = string.Join(Environment.NewLine, c.Triggers);
            Controls.Add(triggers); y += 86;
            running.DropDownStyle = ComboBoxStyle.DropDownList; running.SetBounds(14, y, 330, 24);
            running.DropDown += (s, e) => FillRunning();
            Controls.Add(running);
            var add = new Button { Text = "Add" }; add.SetBounds(352, y - 1, 92, 26);
            add.Click += (s, e) =>
            {
                if (running.SelectedItem == null) return;
                var exe = running.SelectedItem.ToString();
                if (!triggers.Lines.Any(l => l.Trim().Equals(exe, StringComparison.OrdinalIgnoreCase)))
                    triggers.AppendText((triggers.Text.Length > 0 && !triggers.Text.EndsWith(Environment.NewLine) ? Environment.NewLine : "") + exe);
            };
            Controls.Add(add); y += 40;

            autostart.Text = "Start with Windows"; autostart.Checked = Autostart.Enabled;
            autostart.SetBounds(14, y, 180, 24); Controls.Add(autostart);
            noise.Text = "Noise suppression (RNNoise)"; noise.Checked = c.NoiseSuppression;
            noise.SetBounds(200, y, 250, 24); Controls.Add(noise); y += 36;

            AddLabel("Mic level (moves while sending)", y); y += 20;
            meter.SetBounds(14, y, 430, 16); meter.Maximum = 100; Controls.Add(meter); y += 24;
            status.SetBounds(14, y, 430, 40); Controls.Add(status);

            var save = new Button { Text = "Save", DialogResult = DialogResult.OK };
            save.SetBounds(256, 450, 92, 28);
            save.Click += (s, e) => Save();
            var cancel = new Button { Text = "Close", DialogResult = DialogResult.Cancel };
            cancel.SetBounds(352, 450, 92, 28);
            cancel.Click += (s, e) => Close();
            Controls.Add(save); Controls.Add(cancel);
            AcceptButton = save; CancelButton = cancel;

            meterTimer.Tick += (s, e) =>
            {
                var st = app.Current;
                float lvl = st != null ? st.Level : 0;
                int v = lvl <= 0.0001f ? 0 : (int)Math.Max(0, Math.Min(100, 100 + 20 * Math.Log10(lvl) * 100 / 60)); // -60..0 dB
                meter.Value = v;
                status.Text = app.StatusText;
            };
            meterTimer.Start();
            FormClosed += (s, e) => meterTimer.Stop();
        }

        static string DefaultName() { try { return Dns.GetHostName(); } catch { return Environment.MachineName; } }

        void AddLabel(string text, int y)
        {
            var l = new Label { Text = text, AutoSize = true };
            l.Location = new Point(12, y); Controls.Add(l);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
        static void SetCue(TextBox box, string cue) { SendMessage(box.Handle, 0x1501, (IntPtr)1, cue); }

        void FillRunning()
        {
            running.Items.Clear();
            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Process.GetProcesses())
            {
                try { if (p.MainWindowHandle != IntPtr.Zero) names.Add(p.ProcessName + ".exe"); } catch { }
                p.Dispose();
            }
            foreach (var n in names) running.Items.Add(n);
        }

        void Save()
        {
            var c = app.Cfg;
            c.DisplayName = name.Text.Trim();
            c.Host = host.Text.Trim();
            c.Triggers = triggers.Lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            if (c.Triggers.Count == 0) c.Triggers.Add("SteamLink.exe");
            c.NoiseSuppression = noise.Checked;
            var picked = micBox.SelectedItem as MicInfo;
            if (picked == null) c.FollowDefault = true;
            else
            {
                c.FollowDefault = false; c.ManualMicId = picked.Id;
                c.ManualMicName = picked.Name.Replace(" (not connected)", "");
            }
            c.Save();
            if (autostart.Checked != Autostart.Enabled) Autostart.Enabled = autostart.Checked;
            // Restart the stream so a new name/host takes effect right away.
            app.RestartStream();
            Close();
        }
    }

    internal static class Program
    {
        public const string Version = "1.2.0";
        public const string Url = "https://github.com/hoenchioma/miclink";

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
            {
                Uninstall();
                return;
            }
            bool created;
            using (var mutex = new Mutex(true, "Local\\MicLinkTray", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }

        // Removes what MicLink-Setup.exe installed (per-user, no admin rights).
        static void Uninstall()
        {
            Application.EnableVisualStyles();
            if (MessageBox.Show("Uninstall MicLink?", "MicLink", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            int self = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcessesByName("MicLink"))
            {
                if (p.Id != self) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
                p.Dispose();
            }
            try { Autostart.Enabled = false; } catch { }
            try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "MicLink.lnk")); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\MicLink", false); } catch { }
            var settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicLink");
            if (Directory.Exists(settings) &&
                MessageBox.Show("Also delete your MicLink settings?", "MicLink", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                try { Directory.Delete(settings, true); } catch { }
            }
            // The running exe can't delete itself: remove the folder a moment after we exit.
            var dir = Path.GetDirectoryName(Application.ExecutablePath);
            Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + dir + "\"")
            { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
            MessageBox.Show("MicLink was uninstalled.", "MicLink", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }
}
