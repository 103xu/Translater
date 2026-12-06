using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: AssemblyTitle("划译")]
[assembly: AssemblyDescription("桌面划词翻译")]
[assembly: AssemblyProduct("划译")]
[assembly: AssemblyVersion("2.2.3.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace Translater
{
    internal static class Program
    {
        internal static Icon LoadIcon(int size)
        {
            using (var stream = typeof(Program).Assembly.GetManifestResourceStream("Translater.Icon"))
            using (var original = new Icon(stream, size, size))
                return (Icon)original.Clone();
        }

        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

        [STAThread]
        private static void Main(string[] args)
        {
            System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.SystemDefault;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool login = Array.IndexOf(args, "--login") >= 0;
            bool first;
            using (var mutex = new Mutex(true, @"Local\Translater.Huayi.Owner", out first))
            using (var reopen = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Translater.Huayi.Settings"))
            {
                if (!first)
                {
                    if (!login)
                    {
                        using (var self = System.Diagnostics.Process.GetCurrentProcess())
                        {
                            foreach (var process in System.Diagnostics.Process.GetProcessesByName(self.ProcessName))
                            using (process)
                                if (process.Id != self.Id && process.SessionId == self.SessionId)
                                    AllowSetForegroundWindow(process.Id);
                        }
                        reopen.Set();
                    }
                    return;
                }
                try
                {
                    using (var app = new TrayApp(reopen, login)) Application.Run(app);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("启动划译时遇到问题。\n" + ex.Message, "划译",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }

    internal sealed class TrayApp : ApplicationContext
    {
        private readonly Control dispatcher = new Control();
        private readonly SelectionMonitor monitor;
        // Entries stay in opening order. Only the oldest open note writes the shared placement.
        private readonly List<WindowTranslation> translations = new List<WindowTranslation>();
        private readonly string placementPath;
        private PopupPlacement rememberedPlacement;
        private readonly Func<string, string, Action<string>, CancellationToken, Task> translateAsync;
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip menu = new ContextMenuStrip();
        private readonly ToolStripMenuItem pause;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly EventWaitHandle reopen;
        private readonly Icon icon;
        private SettingsForm settings;
        private string key;
        private bool lastEscape;
        private bool stopping;
        private bool opened;
        private string startupError;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);

        private sealed class WindowTranslation
        {
            public readonly TranslationPopup Popup;
            public SelectionContext Selection;
            public string Text;
            public CancellationTokenSource Active;

            public WindowTranslation(SelectionContext selection, PopupPlacement initialPlacement)
            {
                Selection = selection;
                Popup = new TranslationPopup(initialPlacement);
            }

            public void CancelRequest()
            {
                var previous = Active;
                Active = null;
                if (previous != null) previous.Cancel();
            }
        }

        public TrayApp(EventWaitHandle reopen, bool login) : this(reopen, login, DeepSeek.TranslateAsync) { }

        internal TrayApp(EventWaitHandle reopen, bool login,
            Func<string, string, Action<string>, CancellationToken, Task> translateAsync, string placementPath = null)
        {
            this.translateAsync = translateAsync;
            this.placementPath = placementPath ?? PopupPlacement.DefaultPath;
            rememberedPlacement = PopupPlacement.Load(this.placementPath);
            this.reopen = reopen;
            dispatcher.CreateControl();
            icon = Program.LoadIcon(32);
            monitor = new SelectionMonitor();
            monitor.Selected += OnSelection;
            pause = new ToolStripMenuItem("暂停划词翻译", null, TogglePause);
            menu.Font = AppFonts.Chinese(10);
            menu.Renderer = new ToolStripSystemRenderer();
            menu.Items.Add(new ToolStripMenuItem("打开划译", null, delegate { OpenMain(); }));
            menu.Items.Add(pause);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("退出划译", null, delegate { ExitThread(); }));
            tray = new NotifyIcon { Icon = icon, ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += delegate { OpenMain(); };
            try { key = Credentials.Read(); }
            catch (Exception ex) { startupError = ex.Message; }
            try { SettingsForm.MigrateStartup(); }
            catch (Exception ex) { startupError = "登录启动设置更新失败。" + ex.Message; }
            UpdateMonitor();
            timer.Interval = 90;
            timer.Tick += Tick;
            timer.Start();
            if (!login) dispatcher.BeginInvoke((Action)OpenMain);
        }

        private void Tick(object sender, EventArgs e)
        {
            if (reopen.WaitOne(0)) OpenMain();
            if (!monitor.Enabled && translations.Count == 0) return;
            bool escape = (GetAsyncKeyState((int)Keys.Escape) & 0x8000) != 0;
            bool dismiss = escape && !lastEscape;
            lastEscape = escape;
            if (dismiss) monitor.CancelPending();
            if (translations.Count == 0) return;
            IntPtr foreground = dismiss ? Native.GetForegroundWindow() : IntPtr.Zero;
            // Sync can close a note (and remove its entry) during iteration.
            foreach (var entry in translations.ToArray())
            {
                entry.Popup.SyncWithOwner();
                if (dismiss && entry.Popup.IsOpen && (entry.Selection.Window == foreground || entry.Popup.HasFocus(foreground)))
                {
                    dismiss = false;
                    entry.Popup.Dismiss();
                }
            }
        }

        private void TogglePause(object sender, EventArgs e)
        {
            pause.Checked = !pause.Checked;
            pause.Text = pause.Checked ? "继续划词翻译" : "暂停划词翻译";
            if (pause.Checked) CloseAllTranslations();
            UpdateMonitor();
        }

        private void UpdateMonitor()
        {
            pause.Enabled = opened && !String.IsNullOrEmpty(key);
            monitor.Enabled = !stopping && pause.Enabled && !pause.Checked;
            tray.Text = !opened ? "划译 · 等待手动开启" : String.IsNullOrEmpty(key) ? "划译 · 双击配置 DeepSeek" :
                pause.Checked ? "划译 · 已暂停" : "划译 · 全局划词";
            if (settings != null) settings.SetCaptureState(!String.IsNullOrEmpty(key), pause.Checked);
        }

        private void OpenMain()
        {
            opened = true;
            UpdateMonitor();
            if (settings != null)
            {
                if (settings.WindowState == FormWindowState.Minimized) settings.WindowState = FormWindowState.Normal;
                ShowWindow(settings.Handle, 5);
                settings.Activate();
                return;
            }
            settings = new SettingsForm(key, startupError, icon);
            startupError = null;
            settings.KeySaved += delegate(string saved) {
                key = saved;
                CloseAllTranslations();
                UpdateMonitor();
            };
            settings.FormClosed += delegate { settings = null; UpdateMonitor(); };
            UpdateMonitor();
            settings.Show();
            ShowWindow(settings.Handle, 5);
            settings.Activate();
        }

        private void OnSelection(string text, SelectionContext point)
        {
            if (monitor.Enabled && Native.GetForegroundWindow() == point.Window) Translate(text.Trim(), point);
        }

        private void Translate(string text, SelectionContext point)
        {
            var entry = translations.FirstOrDefault(item => item.Selection.Window == point.Window);
            if (entry != null)
                entry.Popup.SyncWithOwner(); // A closed owner may have had its HWND recycled.
            if (entry == null || !entry.Popup.IsOpen)
            {
                entry = new WindowTranslation(point, rememberedPlacement);
                translations.Add(entry);
                entry.Popup.PlacementChanged += delegate(PopupPlacement placement) {
                    if (translations.Count == 0 || translations[0] != entry) return;
                    rememberedPlacement = placement;
                    placement.Save(placementPath);
                };
                entry.Popup.Dismissed += delegate { CloseTranslation(entry); };
                entry.Popup.RetryRequested += delegate { StartRequest(entry, entry.Text, entry.Selection); };
            }
            StartRequest(entry, text, point);
        }

        private async void StartRequest(WindowTranslation entry, string text, SelectionContext point)
        {
            entry.CancelRequest();
            var popup = entry.Popup;
            if (!popup.BeginTranslation(point))
            {
                CloseTranslation(entry);
                return;
            }
            if (rememberedPlacement == null) rememberedPlacement = popup.Placement;
            var request = new CancellationTokenSource();
            entry.Active = request;
            entry.Text = text;
            entry.Selection = point;
            // Queue deltas and completion in the same order on the window thread.
            Action<Action> post = action => {
                if (request.IsCancellationRequested) return;
                try
                {
                    dispatcher.BeginInvoke((Action)delegate {
                        if (entry.Active == request && !stopping) action();
                    });
                }
                catch (InvalidOperationException) { /* Window closed while streaming. */ }
            };
            try
            {
                await translateAsync(key, text,
                    delta => post(delegate { popup.AppendTranslation(delta); }), request.Token).ConfigureAwait(false);
                post(popup.FinishTranslation);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { post(delegate { popup.ShowFailure(ex.Message); }); }
            finally
            {
                // UI owns active; dispose after queued delta and completion callbacks.
                try
                {
                    dispatcher.BeginInvoke((Action)delegate {
                        if (entry.Active == request) entry.Active = null;
                        request.Dispose();
                    });
                }
                catch (InvalidOperationException) { request.Dispose(); }
            }
        }

        private void CloseTranslation(WindowTranslation entry)
        {
            if (!translations.Remove(entry)) return;
            // The WPF key handler can dismiss a focused note before the tray timer sees Esc.
            if ((GetAsyncKeyState((int)Keys.Escape) & 0x8000) != 0) lastEscape = true;
            entry.CancelRequest();
            entry.Popup.Dispose();
        }

        private void CloseAllTranslations()
        {
            foreach (var entry in translations.ToArray()) CloseTranslation(entry);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !stopping)
            {
                stopping = true;
                timer.Dispose();
                monitor.Dispose();
                CloseAllTranslations();
                if (settings != null) settings.Dispose();
                tray.Visible = false;
                tray.Dispose();
                menu.Dispose();
                icon.Dispose();
                dispatcher.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
