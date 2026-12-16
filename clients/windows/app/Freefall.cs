// Freefall for Windows: the window, tray icon, settings and microphone.
//
// It starts two programs that ship next to it and holds no agent logic:
// the brain (brain\python, on a free loopback port) and, while there is work,
// bin\freefall-windows.exe --app, which sees the screen, acts and enforces the
// safety rules. The two pipes carry JSON lines (clients/core/src/app.rs).
//
// Built by build-app.ps1 with the C# compiler that is part of Windows, so it
// needs no runtime download. That compiler speaks C# 5: no ?. and no $"".
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("Freefall")]
[assembly: AssemblyProduct("Freefall")]

namespace Freefall
{
    static class Native
    {
        public const int AgentTag = 0x05C7D1FE; // EVENT_TAG in clients/core/src/safety.rs
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern IntPtr GetMessageExtraInfo();
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr window, int id);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessage(IntPtr window, int message, IntPtr w, string l);

        [StructLayout(LayoutKind.Sequential)]
        public struct WaveFormat
        {
            public ushort Tag, Channels; public uint Rate, BytesPerSecond; public ushort Align, Bits, Extra;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct WaveHeader
        {
            public IntPtr Data; public uint Length, Recorded; public IntPtr User; public uint Flags, Loops;
            public IntPtr Next, Reserved;
        }
        [DllImport("winmm.dll")] public static extern int waveInOpen(out IntPtr wave, int device, ref WaveFormat format, IntPtr callback, IntPtr instance, int flags);
        [DllImport("winmm.dll")] public static extern int waveInPrepareHeader(IntPtr wave, IntPtr header, int size);
        [DllImport("winmm.dll")] public static extern int waveInUnprepareHeader(IntPtr wave, IntPtr header, int size);
        [DllImport("winmm.dll")] public static extern int waveInAddBuffer(IntPtr wave, IntPtr header, int size);
        [DllImport("winmm.dll")] public static extern int waveInStart(IntPtr wave);
        [DllImport("winmm.dll")] public static extern int waveInReset(IntPtr wave);
        [DllImport("winmm.dll")] public static extern int waveInClose(IntPtr wave);
    }

    /// Drops clicks and keys the agent itself posted, so in drive mode it can
    /// never press Allow on its own request.
    sealed class AgentInputFilter : IMessageFilter
    {
        public static bool IsInput(int m)
        {
            return (m >= 0x100 && m <= 0x109) || (m >= 0x200 && m <= 0x20E) || (m >= 0xA0 && m <= 0xAD);
        }
        public bool PreFilterMessage(ref Message m)
        {
            return IsInput(m.Msg) && (int)(Native.GetMessageExtraInfo().ToInt64() & 0xFFFFFFFF) == Native.AgentTag;
        }
    }

    sealed class Provider
    {
        public string Name, Id, KeyEnv, Model, Speech;
        public override string ToString() { return Name; }

        public static readonly Provider[] All =
        {
            new Provider { Name = "OpenRouter", Id = "openrouter", KeyEnv = "OPENROUTER_API_KEY", Model = "google/gemini-3.1-flash-lite" },
            new Provider { Name = "OpenAI", Id = "openai", KeyEnv = "OPENAI_API_KEY", Model = "gpt-6-luna", Speech = "openai:gpt-4o-mini-transcribe" },
            new Provider { Name = "Google Gemini", Id = "gemini", KeyEnv = "GEMINI_API_KEY", Model = "gemini-3.1-flash-lite", Speech = "gemini:gemini-3.5-flash-lite" },
            new Provider { Name = "Anthropic", Id = "anthropic", KeyEnv = "ANTHROPIC_API_KEY", Model = "claude-haiku-5-5" },
            new Provider { Name = "Ollama (on this PC)", Id = "ollama", Model = "qwen2.5vl:7b" },
        };
        public static Provider Find(string id) { return All.FirstOrDefault(p => p.Id == id) ?? All[0]; }
    }

    /// %APPDATA%\Freefall\settings.json. Keys are encrypted for this Windows
    /// account (DPAPI) and reach only the brain this app starts.
    sealed class Settings
    {
        public string Vendor = "openrouter";
        public Dictionary<string, string> Models = new Dictionary<string, string>();
        public Dictionary<string, string> Keys = new Dictionary<string, string>();

        public static string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Freefall");
        static string FilePath { get { return Path.Combine(Folder, "settings.json"); } }

        public static Settings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    return new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
            }
            catch (Exception)
            {
                // Keep the unreadable file: it may still hold the user's keys.
                try { File.Copy(FilePath, FilePath + ".bad", true); } catch (IOException) { }
            }
            return new Settings();
        }
        public void Save()
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(this));
        }
        public string Key(string env)
        {
            string stored;
            if (env == null || !Keys.TryGetValue(env, out stored)) return null;
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser));
            }
            catch (Exception) { return null; } // another account's file: ask for the key again
        }
        public void SetKey(string env, string key)
        {
            Keys[env] = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));
        }
        public string Model(Provider p)
        {
            string m;
            return Models.TryGetValue(p.Id, out m) && m != "" ? m : p.Model;
        }
        public bool Ready
        {
            get
            {
                Provider p = Provider.Find(Vendor);
                return Model(p) != "" && (p.KeyEnv == null || Key(p.KeyEnv) != null);
            }
        }
        /// The speech service: the chosen provider's, else any other saved key's.
        public string Speech
        {
            get
            {
                Provider chosen = Provider.Find(Vendor);
                Provider p = new[] { chosen }.Concat(Provider.All).FirstOrDefault(x => x.Speech != null && Key(x.KeyEnv) != null);
                return p == null ? null : p.Speech;
            }
        }
    }

    /// Push to talk: 24 kHz mono PCM16 from the default microphone.
    sealed class Microphone
    {
        const int Buffers = 8, Bytes = 4800; // 100 ms each
        static readonly int Size = Marshal.SizeOf(typeof(Native.WaveHeader));
        readonly List<IntPtr> headers = new List<IntPtr>();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 40 };
        readonly Action<byte[]> sink;
        IntPtr wave;
        int next;

        public Microphone(Action<byte[]> sink) { this.sink = sink; timer.Tick += delegate { Drain(true); }; }
        public bool On { get { return wave != IntPtr.Zero; } }

        public bool Start()
        {
            var format = new Native.WaveFormat { Tag = 1, Channels = 1, Rate = 24000, BytesPerSecond = 48000, Align = 2, Bits = 16 };
            if (Native.waveInOpen(out wave, -1, ref format, IntPtr.Zero, IntPtr.Zero, 0) != 0) { wave = IntPtr.Zero; return false; }
            next = 0;
            for (int i = 0; i < Buffers; i++)
            {
                IntPtr h = Marshal.AllocHGlobal(Size);
                Marshal.StructureToPtr(new Native.WaveHeader { Data = Marshal.AllocHGlobal(Bytes), Length = Bytes }, h, false);
                headers.Add(h);
                Native.waveInPrepareHeader(wave, h, Size);
                Native.waveInAddBuffer(wave, h, Size);
            }
            if (Native.waveInStart(wave) != 0) { Stop(); return false; }
            timer.Start();
            return true;
        }
        void Drain(bool again)
        {
            for (int i = 0; i < headers.Count; i++)
            {
                IntPtr h = headers[next];
                var head = (Native.WaveHeader)Marshal.PtrToStructure(h, typeof(Native.WaveHeader));
                if ((head.Flags & 1) == 0) return; // not full yet
                if (head.Recorded > 0)
                {
                    var pcm = new byte[head.Recorded & ~1u];
                    Marshal.Copy(head.Data, pcm, 0, pcm.Length);
                    sink(pcm);
                }
                if (again) Native.waveInAddBuffer(wave, h, Size);
                next = (next + 1) % headers.Count;
            }
        }
        public void Stop()
        {
            timer.Stop();
            if (!On) return;
            Native.waveInReset(wave); // hands back every buffer, the last one part full
            Drain(false);
            foreach (IntPtr h in headers)
            {
                Native.waveInUnprepareHeader(wave, h, Size);
                Marshal.FreeHGlobal(((Native.WaveHeader)Marshal.PtrToStructure(h, typeof(Native.WaveHeader))).Data);
                Marshal.FreeHGlobal(h);
            }
            headers.Clear();
            Native.waveInClose(wave);
            wave = IntPtr.Zero;
        }
    }

    /// A child program. Its output arrives on the UI thread; closing stdin ends it.
    sealed class Child
    {
        readonly Process process;
        public string LastError = "";

        public Child(Control ui, string file, string args, Dictionary<string, string> env, Action<string> line, Action<int> exited)
        {
            var info = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Settings.Folder,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var e in env) info.EnvironmentVariables[e.Key] = e.Value;
            process = new Process { StartInfo = info };
            process.OutputDataReceived += (s, e) => { if (e.Data != null) Post(ui, () => line(e.Data)); };
            process.ErrorDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) LastError = e.Data.Trim(); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            new Thread(() => { process.WaitForExit(); int code = process.ExitCode; Post(ui, () => exited(code)); }) { IsBackground = true }.Start();
        }
        static void Post(Control ui, Action action)
        {
            try { ui.BeginInvoke(action); } catch (InvalidOperationException) { } // the window is gone: quitting
        }
        public void Send(object message)
        {
            // Bytes, not StandardInput: its encoding is the system code page.
            byte[] bytes = Encoding.UTF8.GetBytes(new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(message) + "\n");
            try
            {
                process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                process.StandardInput.BaseStream.Flush();
            }
            catch (IOException) { } // it exited; `exited` says so
        }
        public void Close() { try { process.StandardInput.Close(); } catch (IOException) { } }
    }

    static class Look
    {
        public static readonly Color Paper = Color.FromArgb(247, 246, 242), Card = Color.White, Ink = Color.FromArgb(28, 38, 43),
            Soft = Color.FromArgb(92, 102, 107), Line = Color.FromArgb(214, 213, 206), Teal = Color.FromArgb(10, 104, 99),
            Amber = Color.FromArgb(255, 243, 214), Red = Color.FromArgb(164, 44, 32);
        public static readonly Font Body = new Font("Segoe UI", 10f), Small = new Font("Segoe UI", 9f), Head = new Font("Segoe UI Semibold", 13f);

        public static Button Button(string text, bool main)
        {
            var b = new Button
            {
                Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, Font = Body, Padding = new Padding(8, 3, 8, 3),
                BackColor = main ? Teal : Card, ForeColor = main ? Color.White : Ink, Margin = new Padding(0, 0, 8, 0),
            };
            b.FlatAppearance.BorderColor = main ? Teal : Line;
            return b;
        }
        public static Label Label(string text, bool soft)
        {
            return new Label { Text = text, AutoSize = true, Font = soft ? Small : Body, ForeColor = soft ? Soft : Ink, Margin = new Padding(0, 4, 0, 4) };
        }
        /// Two falling strokes on a teal disc.
        public static Icon Icon()
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                using (var fill = new SolidBrush(Teal))
                using (var pen = new Pen(Color.White, 3.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillEllipse(fill, 0, 0, 31, 31);
                    g.DrawLines(pen, new[] { new PointF(9, 9), new PointF(16, 15), new PointF(23, 9) });
                    g.DrawLines(pen, new[] { new PointF(9, 17), new PointF(16, 23), new PointF(23, 17) });
                }
                return System.Drawing.Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    sealed class SettingsForm : Form
    {
        readonly Settings settings;
        readonly ComboBox vendor = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Font = Look.Body, Dock = DockStyle.Top, AccessibleName = "AI provider" };
        readonly TextBox model = new TextBox { Font = Look.Body, Dock = DockStyle.Top, AccessibleName = "Model" };
        readonly TextBox key = new TextBox { Font = Look.Body, Dock = DockStyle.Top, UseSystemPasswordChar = true, AccessibleName = "API key" };
        readonly Label keyNote = Look.Label("", true);

        public SettingsForm(Settings settings)
        {
            this.settings = settings;
            Text = "Freefall settings";
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(430, 360);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            BackColor = Look.Paper;
            Icon = Look.Icon();
            var rows = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20, 16, 20, 16), ColumnCount = 1 };
            rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var wide = new Size(390, 0);
            var privacy = Look.Label("While a task runs, Freefall sends pictures of your screen and your request to this provider. Voice goes to OpenAI or Gemini, whichever key you saved. Keys are encrypted for your Windows account.", true);
            privacy.MaximumSize = keyNote.MaximumSize = wide;
            var save = Look.Button("Save", true);
            var cancel = Look.Button("Cancel", false);
            save.Click += delegate { Save(); };
            cancel.DialogResult = DialogResult.Cancel;
            var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
            buttons.Controls.AddRange(new Control[] { save, cancel });
            foreach (Control c in new Control[] { Look.Label("AI provider", false), vendor, Look.Label("Model", false), model, Look.Label("API key", false), key, keyNote, privacy, buttons })
                rows.Controls.Add(c);
            Controls.Add(rows);
            AcceptButton = save;
            CancelButton = cancel;
            vendor.Items.AddRange(Provider.All);
            vendor.SelectedIndexChanged += delegate { Show((Provider)vendor.SelectedItem); };
            vendor.SelectedItem = Provider.Find(settings.Vendor);
        }
        void Show(Provider p)
        {
            model.Text = settings.Model(p);
            key.Text = "";
            key.Enabled = p.KeyEnv != null;
            keyNote.Text = p.KeyEnv == null ? "No key needed. Enter the name of a vision model you have pulled."
                : settings.Key(p.KeyEnv) != null ? "A key is saved. Leave this empty to keep it."
                : "Paste a key from your " + p.Name + " account.";
        }
        void Save()
        {
            var p = (Provider)vendor.SelectedItem;
            string typed = key.Text.Trim();
            if (model.Text.Trim() == "") { keyNote.Text = "Enter a model name first."; model.Focus(); return; }
            if (p.KeyEnv != null && typed == "" && settings.Key(p.KeyEnv) == null) { keyNote.Text = "Paste your " + p.Name + " key first."; key.Focus(); return; }
            settings.Vendor = p.Id;
            settings.Models[p.Id] = model.Text.Trim();
            if (typed != "") settings.SetKey(p.KeyEnv, typed);
            try { settings.Save(); }
            catch (Exception e)
            {
                if (!(e is IOException) && !(e is UnauthorizedAccessException)) throw;
                keyNote.Text = "Could not save: " + e.Message;
                return;
            }
            DialogResult = DialogResult.OK;
        }
    }

    sealed class AppWindow
    {
        public string Process, Title;
        public override string ToString() { return Title.Length > 46 ? Title.Substring(0, 45) + "…" : Title; }
    }

    sealed class MainForm : Form
    {
        static readonly string[] ModeNames = { "Preview: shows the plan, never clicks", "Work in one app, leave my mouse alone", "Use my mouse and keyboard" };
        static readonly string[] ModeIds = { "dry-run", "background", "drive" };

        readonly string root;
        readonly string fakeProvider; // --check only
        readonly Settings settings = Settings.Load();
        readonly Microphone mic;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 100 };
        readonly Label status = new Label { AutoSize = true, Font = Look.Small, ForeColor = Look.Soft, Margin = new Padding(0, 0, 0, 8) };
        readonly ComboBox mode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, Font = Look.Body, AccessibleName = "What Freefall may do" };
        readonly ComboBox apps = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, Font = Look.Body, AccessibleName = "App to work in", Margin = new Padding(3, 6, 3, 3) };
        readonly RichTextBox log = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Look.Card, Font = Look.Body, AccessibleName = "Activity", TabStop = false, Margin = new Padding(3, 10, 3, 10) };
        readonly TableLayoutPanel ask = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, BackColor = Look.Amber, Padding = new Padding(12), ColumnCount = 1, Visible = false, Margin = new Padding(3, 0, 3, 10) };
        readonly Label askText = new Label { AutoSize = true, Font = Look.Body, ForeColor = Look.Ink, Margin = new Padding(0, 0, 0, 8) };
        readonly Button allow = Look.Button("Allow", true), deny = Look.Button("Don't allow", false);
        readonly TextBox input = new TextBox { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 11f), AccessibleName = "Task" };
        readonly Button run = Look.Button("Start", true), talk = Look.Button("Hold to talk", false), setup = Look.Button("Settings", false);
        readonly TableLayoutPanel rows = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1 };
        readonly TableLayoutPanel entry = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = new Padding(0) };
        readonly FlowLayoutPanel foot = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(3, 8, 3, 0) };
        readonly List<object> waiting = new List<object>(); // requests until the client runs
        Child brain, client;
        int port, lastMode;
        bool brainUp, busy, active, quitting, compact, talkByKey, saidTray;
        Size fullSize;
        string confirmId;
        // The brain lets only the app that started it use drive mode; both children get this secret.
        readonly string owner = NewToken();
        DateTime confirmEnds, idleSince = DateTime.Now, brainStarted;
        public Action<string> OnState; // --check only

        public MainForm(string root, string fakeProvider)
        {
            this.root = root;
            this.fakeProvider = fakeProvider;
            mic = new Microphone(pcm => Post(new { @do = "audio", pcm = BitConverter.ToString(pcm).Replace("-", "") }));
            Text = "Freefall";
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(420, 560);
            MinimumSize = new Size(360, 120);
            MaximizeBox = false;
            TopMost = true;
            BackColor = Look.Paper;
            StartPosition = FormStartPosition.Manual;
            Icon = tray.Icon = Look.Icon();

            rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            entry.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            entry.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            run.Margin = new Padding(6, 0, 3, 0);
            entry.Controls.Add(input, 0, 0);
            entry.Controls.Add(run, 1, 0);
            foot.Controls.AddRange(new Control[] { talk, setup });
            var answer = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0) };
            answer.Controls.AddRange(new Control[] { deny, allow }); // the safe answer comes first
            ask.Controls.Add(askText);
            ask.Controls.Add(answer);
            Control[] order = { status, mode, apps, log, ask, entry, foot };
            for (int i = 0; i < order.Length; i++)
            {
                rows.RowStyles.Add(order[i] == log ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
                rows.Controls.Add(order[i], 0, i);
            }
            Controls.Add(rows);

            mode.Items.AddRange(ModeNames);
            mode.SelectedIndex = 0;
            apps.Visible = false;
            apps.DropDown += delegate { ListApps(); };
            apps.SelectedIndexChanged += delegate { EndSession(); };
            mode.SelectedIndexChanged += delegate { ModeChanged(); };
            run.Click += delegate { if (busy) StopTask(); else StartTask(); };
            input.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; if (!busy) StartTask(); } };
            talk.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) StartTalk(false); };
            talk.MouseUp += (s, e) => { if (!talkByKey) EndTalk(); };
            setup.Click += delegate { OpenSettings(); };
            allow.Click += delegate { Answer(true); };
            deny.Click += delegate { Answer(false); };
            tick.Tick += delegate { Tick(); };

            tray.Text = "Freefall";
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open Freefall", null, delegate { ShowUp(); });
            menu.Items.Add("Settings", null, delegate { ShowUp(); OpenSettings(); });
            menu.Items.Add("Quit", null, delegate { quitting = true; Close(); });
            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowUp(); };
            tray.Visible = true;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Keep this window out of the pictures the model gets (Windows 10 2004 and later).
            if (fakeProvider == null) Native.SetWindowDisplayAffinity(Handle, 0x11);
            Native.SendMessage(input.Handle, 0x1501, new IntPtr(1), "What should Freefall do?"); // EM_SETCUEBANNER
            if (!Native.RegisterHotKey(Handle, 1, 0x4003, 0x20)) // Ctrl+Alt+Space, no repeat
                Say("Ctrl+Alt+Space is taken by another app. Use the Hold to talk button.", Look.Soft);
        }
        protected override void OnShown(EventArgs e)
        {
            Dock2Corner();
            askText.MaximumSize = new Size(log.Width - ask.Padding.Horizontal - 8, 0);
            Say("Type a task, or hold Ctrl+Alt+Space and say it. Esc twice stops everything.", Look.Soft);
            tick.Start();
            if (fakeProvider != null || settings.Ready) StartBrain();
            else { SetStatus("Add an AI key to begin"); if (OnState == null) OpenSettings(); }
            input.Focus();
            base.OnShown(e);
        }
        void Dock2Corner()
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(area.Right - Width - 16, area.Bottom - Height - 16);
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x312) StartTalk(true); // WM_HOTKEY
            base.WndProc(ref m);
        }
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (!saidTray) tray.ShowBalloonTip(4000, "Freefall is still running", "Open or quit it from this icon.", ToolTipIcon.None);
                saidTray = true;
                return;
            }
            mic.Stop();
            EndSession();
            if (brain != null) brain.Close();
            Native.UnregisterHotKey(Handle, 1);
            tray.Visible = false;
            base.OnFormClosing(e);
        }
        void ShowUp() { Show(); WindowState = FormWindowState.Normal; Activate(); input.Focus(); }

        // ---------------------------------------------------------------- brain

        void StartBrain()
        {
            if (brain != null) brain.Close();
            brainUp = false;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Provider p = Provider.Find(settings.Vendor);
            var env = new Dictionary<string, string> { { "FREEFALL_EXIT_WITH_APP", "1" }, { "FREEFALL_OWNER_TOKEN", owner } };
            var sent = new List<string>();
            foreach (string name in settings.Keys.Keys)
            {
                string key = settings.Key(name);
                if (key != null) { env[name] = key; sent.Add(name); }
            }
            env["FREEFALL_APP_KEYS"] = string.Join(",", sent);
            string spec = fakeProvider ?? p.Id + ":" + settings.Model(p);
            string args = "-I -B -m freefall.cli serve --port " + port + " --provider " + Quote(spec);
            if (settings.Speech != null) args += " --stt " + Quote(settings.Speech);
            Child started = null;
            SetStatus("Starting…");
            brainStarted = DateTime.Now;
            Directory.CreateDirectory(Settings.Folder);
            try
            {
                started = new Child(this, Path.Combine(root, @"brain\python\python.exe"), args, env, line => { }, code =>
                {
                    if (brain != started || quitting) return; // replaced by a newer one
                    brain = null;
                    brainUp = false;
                    Fail("Freefall's brain stopped. " + started.LastError);
                });
                brain = started;
            }
            catch (System.ComponentModel.Win32Exception e) { Fail("Could not start Freefall's brain: " + e.Message); }
        }
        static string NewToken()
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-", "");
        }
        /// One argument for the Windows command line.
        static string Quote(string s) { return "\"" + s.Replace("\"", "").TrimEnd('\\') + "\""; }

        bool Listening()
        {
            return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(l => l.Port == port);
        }

        // --------------------------------------------------------------- client

        void Post(object request)
        {
            idleSince = DateTime.Now;
            if (client != null) { client.Send(request); return; }
            waiting.Add(request);
            if (brain == null) StartBrain();
            StartClient();
        }
        /// Starts once the brain listens; `Tick` calls it again until then.
        void StartClient()
        {
            if (client != null || waiting.Count == 0 || !brainUp) return;
            string id = ModeIds[mode.SelectedIndex];
            string args = "--app --brain ws://127.0.0.1:" + port + "/v1/session --mode " + id;
            if (id == "drive") args += " --drive-consent";
            var app = apps.SelectedItem as AppWindow;
            if (id == "background" && app != null) args += " --private " + Quote(app.Process);
            Child started = null;
            bool killed = false;
            try
            {
                started = new Child(this, Path.Combine(root, @"bin\freefall-windows.exe"), args, new Dictionary<string, string> { { "FREEFALL_OWNER_TOKEN", owner } }, line =>
                {
                    if (client != started) return;
                    var e = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(line);
                    if ((string)e["event"] == "killed") killed = true; else Handle_(e);
                }, code =>
                {
                    if (client != started) return; // ended by us
                    client = null;
                    if (killed) { Say("Stopped. You pressed Esc twice.", Look.Red); Finish("stopped"); }
                    else Fail(Friendly(started.LastError));
                });
                client = started;
            }
            catch (System.ComponentModel.Win32Exception e) { waiting.Clear(); Fail("Could not start the Windows client: " + e.Message); return; }
            foreach (object r in waiting) client.Send(r);
            waiting.Clear();
        }
        static string Friendly(string error)
        {
            if (error.Contains("no visible window")) return "That app has no open window. Open it and pick it again.";
            return error == "" ? "The task ended unexpectedly." : error.Replace("error: ", "");
        }
        void EndSession()
        {
            waiting.Clear();
            Child c = client;
            client = null;
            if (c != null) c.Close();
        }

        static string Str(Dictionary<string, object> e, string key)
        {
            object v;
            return e.TryGetValue(key, out v) && v != null ? v.ToString() : "";
        }
        void Handle_(Dictionary<string, object> e)
        {
            idleSince = DateTime.Now;
            switch (Str(e, "event"))
            {
                case "label":
                    SetStatus(Str(e, "label") == "Listening" ? "Ready" : Str(e, "label"));
                    if (Str(e, "label") != "Waiting for you") CloseAsk(); // answered, stopped or timed out
                    break;
                case "step": Say("  " + Str(e, "line"), Look.Soft); break;
                case "failed": Say("  That step did not work: " + Str(e, "message"), Look.Red); break;
                case "say": Say(Str(e, "text"), Look.Teal); break;
                case "confirm":
                    confirmId = Str(e, "id");
                    confirmEnds = DateTime.Now.AddSeconds(Convert.ToDouble(e["seconds"]));
                    askText.Tag = "Freefall wants to:\n" + Str(e, "summary");
                    ask.Visible = true;
                    ShowUp();
                    deny.Focus();
                    Resize_();
                    break;
                case "error":
                    Say(Str(e, "message"), Look.Red);
                    if (!active) Finish("failed"); // nothing started: no key, no speech heard
                    break;
                case "task":
                    string state = Str(e, "state");
                    if (state == "done" || state == "stopped")
                    {
                        if (active) { Say(state == "done" ? "Done." : "Stopped.", Look.Ink); Finish(state); }
                    }
                    else if (!active)
                    {
                        if (!busy || talkByKeyTitle) Say("You: " + Str(e, "title"), Look.Ink);
                        talkByKeyTitle = false;
                        active = true;
                        SetBusy(true);
                    }
                    break;
            }
        }
        bool talkByKeyTitle; // the next task's words came by voice: show them

        // ---------------------------------------------------------------- tasks

        bool CanStart()
        {
            if (fakeProvider == null && !settings.Ready) { OpenSettings(); return false; }
            if (mode.SelectedIndex == 1 && apps.SelectedItem == null) { Say("Pick the app to work in first.", Look.Red); apps.Focus(); return false; }
            return true;
        }
        void StartTask()
        {
            string text = input.Text.Trim();
            if (text == "" || !CanStart()) return;
            input.Clear();
            Say("You: " + text, Look.Ink);
            SetBusy(true);
            Post(new { @do = "task", text = text });
        }
        void StopTask()
        {
            if (active && client != null) client.Send(new { @do = "stop" });
            else { EndSession(); Finish("stopped"); } // still starting or transcribing
        }
        void StartTalk(bool byKey)
        {
            if (mic.On || busy || ask.Visible || !CanStart()) return;
            if (settings.Speech == null && fakeProvider == null)
            {
                ShowUp();
                Say("Voice needs an OpenAI or Gemini key. Add one in Settings, then switch back to your provider. You can still type.", Look.Red);
                return;
            }
            talkByKey = byKey;
            if (!mic.Start())
            {
                ShowUp();
                Say("No microphone. Check Windows Settings > Privacy & security > Microphone.", Look.Red);
                return;
            }
            SetStatus("Listening, let go when you are done");
            talk.BackColor = Look.Amber;
        }
        void EndTalk()
        {
            if (!mic.On) return;
            mic.Stop();
            talk.BackColor = Look.Card;
            talkByKeyTitle = true;
            SetBusy(true);
            SetStatus("Working out what you said");
            Post(new { @do = "audio_end" });
        }
        void Answer(bool approved)
        {
            if (confirmId == null) return;
            if (client != null) client.Send(new { @do = "confirm", id = confirmId, approved = approved });
            Say(approved ? "You allowed it." : "You did not allow it.", Look.Soft);
            CloseAsk();
        }
        void CloseAsk()
        {
            if (confirmId == null) return;
            confirmId = null;
            ask.Visible = false;
            Resize_();
        }
        void Fail(string why) { Say(why, Look.Red); waiting.Clear(); Finish("failed"); }
        void Finish(string state)
        {
            active = talkByKeyTitle = false;
            CloseAsk();
            SetBusy(false);
            SetStatus(brainUp ? "Ready" : "Not running");
            if (OnState != null) OnState(state);
        }
        void SetBusy(bool on)
        {
            busy = on;
            run.Text = on ? "Stop" : "Start";
            run.BackColor = run.FlatAppearance.BorderColor = on ? Look.Red : Look.Teal;
            mode.Enabled = apps.Enabled = talk.Enabled = setup.Enabled = !on;
            Resize_();
        }
        /// In drive mode the window shrinks while the agent works: it is
        /// invisible to the model, so it must not cover what the model clicks.
        void Resize_()
        {
            bool small = busy && mode.SelectedIndex == 2;
            if (small && !compact) fullSize = Size;
            mode.Visible = log.Visible = foot.Visible = !small;
            apps.Visible = !small && mode.SelectedIndex == 1;
            if (small) { UpdateAsk(); Height = Height - ClientSize.Height + rows.GetPreferredSize(new Size(ClientSize.Width, 0)).Height; Dock2Corner(); }
            else if (compact) { Size = fullSize; Dock2Corner(); }
            compact = small;
        }

        // ------------------------------------------------------------------- ui

        void ModeChanged()
        {
            if (mode.SelectedIndex == lastMode) return;
            if (mode.SelectedIndex == 2 && MessageBox.Show(this,
                "Freefall will move your real mouse and type on your keyboard in any app.\n\n" +
                "It asks before it sends, deletes or pays. Moving the mouse or typing interrupts it, and Esc twice stops everything.\n\nAllow this?",
                "Use my mouse and keyboard", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                mode.SelectedIndex = lastMode;
                return;
            }
            lastMode = mode.SelectedIndex;
            apps.Visible = lastMode == 1;
            if (lastMode == 1) ListApps();
            EndSession();
        }
        void ListApps()
        {
            var kept = apps.SelectedItem as AppWindow;
            apps.Items.Clear();
            int own = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcesses().OrderBy(p => p.ProcessName))
                using (p)
                    if (p.Id != own && p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle != "")
                        apps.Items.Add(new AppWindow { Process = p.ProcessName, Title = p.MainWindowTitle });
            if (kept != null) apps.SelectedItem = apps.Items.Cast<AppWindow>().FirstOrDefault(a => a.Process == kept.Process);
        }
        void OpenSettings()
        {
            if (busy) return;
            using (var f = new SettingsForm(settings))
                if (f.ShowDialog(this) == DialogResult.OK) { EndSession(); StartBrain(); }
        }
        void UpdateAsk()
        {
            if (confirmId != null) askText.Text = askText.Tag + "\n\nNot allowed in " + Math.Max(0, (int)(confirmEnds - DateTime.Now).TotalSeconds) + " s unless you answer.";
        }
        void Tick()
        {
            UpdateAsk();
            if (!brainUp && brain != null)
            {
                if (Listening()) { brainUp = true; if (!busy) SetStatus("Ready"); }
                else if ((DateTime.Now - brainStarted).TotalSeconds > 60) { Child b = brain; brain = null; b.Close(); Fail("Freefall's brain did not start within a minute. " + b.LastError); }
            }
            StartClient();
            if (mic.On && talkByKey && Native.GetAsyncKeyState(0x20) >= 0) EndTalk();
            // Let the screen capture and the input hooks go when nothing happens.
            if (client != null && !busy && !mic.On && (DateTime.Now - idleSince).TotalMinutes > 2) EndSession();
        }
        void SetStatus(string text) { status.Text = text; tray.Text = "Freefall: " + (text.Length > 50 ? text.Substring(0, 50) : text); }
        void Say(string text, Color color)
        {
            if (log.TextLength > 200000) log.Clear();
            log.SelectionStart = log.TextLength;
            log.SelectionColor = color;
            log.AppendText(text + "\n");
            log.ScrollToCaret();
        }

        // --------------------------------------------------------------- --check

        public void Shot(string file)
        {
            // The real screen: DrawToBitmap leaves the activity list out.
            Application.DoEvents();
            using (var bmp = new Bitmap(Width, Height))
            {
                using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(Location, Point.Empty, Size);
                bmp.Save(file, ImageFormat.Png);
            }
        }
        public void CheckTask(string text) { input.Text = text; StartTask(); }
        public void CheckAsk()
        {
            Handle_(new Dictionary<string, object> { { "event", "confirm" }, { "id", "check" }, { "summary", "click the Send button" }, { "seconds", 60 } });
            UpdateAsk();
        }
        public void CheckQuit() { quitting = true; Close(); }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.AddMessageFilter(new AgentInputFilter());
            string root = AppDomain.CurrentDomain.BaseDirectory;
            if (args.Length == 2 && args[0] == "--check") return Check(root, args[1]);
            bool first;
            using (new Mutex(true, "Local\\FreefallWindowsApp", out first))
            {
                if (!first) { MessageBox.Show("Freefall is already running. Look for its icon next to the clock.", "Freefall"); return 0; }
                Application.Run(new MainForm(root, null));
            }
            return 0;
        }

        /// `Freefall.exe --check DIR`, for CI: a preview task through the
        /// installed brain and client with the offline fake model, plus a
        /// picture of each screen. Exit 0 when the task finished.
        static int Check(string root, string dir)
        {
            Directory.CreateDirectory(dir);
            Settings.Folder = Path.Combine(Path.GetFullPath(dir), "settings");
            var s = new Settings();
            s.SetKey("OPENROUTER_API_KEY", "check-ключ");
            s.Save();
            if (File.ReadAllText(Path.Combine(Settings.Folder, "settings.json")).Contains("check-")) return 2;
            if (Settings.Load().Key("OPENROUTER_API_KEY") != "check-ключ" || !Settings.Load().Ready || Settings.Load().Speech != null) return 3;
            if (!AgentInputFilter.IsInput(0x201) || !AgentInputFilter.IsInput(0x100) || AgentInputFilter.IsInput(0x0F)) return 4;
            using (var f = new SettingsForm(s))
            {
                f.Show();
                Application.DoEvents();
                using (var bmp = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height)); bmp.Save(Path.Combine(dir, "settings.png"), ImageFormat.Png); }
            }
            int result = 5; // no answer in time
            var form = new MainForm(root, "fake:demo");
            form.OnState = state =>
            {
                form.OnState = null;
                result = state == "done" ? 0 : 6;
                form.Shot(Path.Combine(dir, "task.png"));
                form.CheckAsk(); // Shot above handled every event of the finished task
                form.Shot(Path.Combine(dir, "confirm.png"));
                form.CheckQuit();
            };
            form.Shown += delegate { form.CheckTask("search for flights to Lisbon"); };
            var limit = new System.Windows.Forms.Timer { Interval = 90000 };
            limit.Tick += delegate { limit.Stop(); form.Shot(Path.Combine(dir, "timeout.png")); form.CheckQuit(); };
            limit.Start();
            Application.Run(form);
            return result;
        }
    }
}
