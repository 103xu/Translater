using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms.Integration;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Size = System.Drawing.Size;
using Brush = System.Windows.Media.Brush;
using Image = System.Windows.Controls.Image;

namespace Translater
{
    internal sealed class SettingsForm : Forms.Form
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const int ViewWidth = 484;
        private readonly FrameworkElement view;
        private readonly PasswordBox secret;
        private readonly CheckBox startup;
        private readonly TextBlock status, stateText, keyHint;
        private readonly System.Windows.Shapes.Ellipse stateDot;
        private readonly Border feedback;
        private readonly Button test;
        private CancellationTokenSource testing;
        private string savedKey;
        public event Action<string> KeySaved;

        public SettingsForm(string existing, string error, Icon icon)
        {
            Text = "划译 · 桌面划词翻译";
            Icon = icon;
            AutoScaleMode = Forms.AutoScaleMode.None;
            BackColor = System.Drawing.Color.FromArgb(245, 246, 242);
            FormBorderStyle = Forms.FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = Forms.FormStartPosition.Manual;
            savedKey = existing;

            var assembly = typeof(SettingsForm).Assembly;
            using (var markup = assembly.GetManifestResourceStream("Translater.SettingsView.xaml"))
                view = (FrameworkElement)XamlReader.Load(markup);
            TextElement.SetFontFamily(view, new System.Windows.Media.FontFamily(
                new Uri(AppDomain.CurrentDomain.BaseDirectory), "./fonts/#Ubuntu, ./fonts/#Noto Sans CJK SC, Microsoft YaHei UI"));
            using (var resource = assembly.GetManifestResourceStream("Translater.Icon"))
            {
                var frames = new IconBitmapDecoder(resource, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames;
                Find<Image>("Brand").Source = frames[frames.Count - 1];
            }
            secret = Find<PasswordBox>("Secret");
            startup = Find<CheckBox>("Startup");
            status = Find<TextBlock>("Status");
            stateText = Find<TextBlock>("StateText");
            stateDot = Find<System.Windows.Shapes.Ellipse>("StateDot");
            feedback = Find<Border>("Feedback");
            keyHint = Find<TextBlock>("KeyHint");
            test = Find<Button>("Test");
            secret.Password = existing ?? "";
            startup.IsChecked = IsStartup();
            test.Click += TestConnection;
            Find<Button>("Save").Click += Save;
            Find<Hyperlink>("GetKey").Click += delegate {
                try { Process.Start(new ProcessStartInfo("https://platform.deepseek.com/api_keys") { UseShellExecute = true }); }
                catch { SetStatus("请在浏览器中打开 platform.deepseek.com/api_keys。", true); }
            };
            secret.PasswordChanged += delegate {
                if (testing != null) testing.Cancel();
                RefreshInput();
                SetStatus(null, false);
            };
            var scroll = new ScrollViewer { Content = view, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            Controls.Add(new ElementHost { Dock = Forms.DockStyle.Fill, Child = scroll, TabStop = true });
            RefreshInput();
            SetCaptureState(!String.IsNullOrEmpty(existing), false);
            SetStatus(error, error != null);
            DpiChanged += delegate { BeginInvoke((Action)FitView); };
            FormClosed += delegate { if (testing != null) testing.Cancel(); };
        }

        private T Find<T>(string name) where T : class
        {
            return (T)view.FindName(name);
        }

        internal void SetCaptureState(bool configured, bool paused, bool hotkeyUnavailable = false)
        {
            Find<TextBlock>("SelectionHint").Text = hotkeyUnavailable ? "快捷键 Ctrl+Alt+T 不可用，仍可鼠标划词。"
                : "选中英文后松手，或按 Ctrl+Alt+T 翻译。";
            stateText.Text = !configured ? "待配置" : paused ? "已暂停" : "划词中";
            stateDot.Fill = ColorBrush(configured && !paused ? "#B9E399" : "#E2C78C");
        }

        private void RefreshInput()
        {
            keyHint.Visibility = secret.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            test.IsEnabled = !String.IsNullOrWhiteSpace(secret.Password) && testing == null;
        }

        internal void OpenCentered()
        {
            var screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
            if (WindowState == Forms.FormWindowState.Minimized) WindowState = Forms.FormWindowState.Normal;
            // Create or move the window on the target display before measuring its WPF content at that DPI.
            if (!Visible || Forms.Screen.FromControl(this).DeviceName != screen.DeviceName) CenterOn(screen);
            Show();
            FitView();
            CenterOn(screen);
            Activate();
        }

        private void CenterOn(Forms.Screen screen)
        {
            var bounds = screen.Bounds;
            var work = screen.WorkingArea;
            int left = bounds.Left + (bounds.Width - Width) / 2;
            int top = bounds.Top + (bounds.Height - Height) / 2;
            Location = new System.Drawing.Point(
                Math.Max(work.Left, Math.Min(left, work.Right - Width)),
                Math.Max(work.Top, Math.Min(top, work.Bottom - Height)));
        }

        private void FitView()
        {
            if (IsDisposed) return;
            var source = PresentationSource.FromVisual(view);
            double scale = source != null && source.CompositionTarget != null
                ? source.CompositionTarget.TransformToDevice.M11
                : IsHandleCreated ? Native.GetDpiForWindow(Handle) / 96.0 : 1;
            scale = Math.Max(1, scale);
            var area = Forms.Screen.FromControl(this).WorkingArea;
            double width = Math.Min(ViewWidth, Math.Max(200, (area.Width - 32) / scale));
            view.Measure(new System.Windows.Size(width, double.PositiveInfinity));
            ClientSize = new Size((int)Math.Ceiling(width * scale),
                Math.Min((int)Math.Ceiling(view.DesiredSize.Height * scale), Math.Max(120, area.Height - Height + ClientSize.Height)));
        }

        private static Brush ColorBrush(string hex)
        {
            return new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        }

        private static string LoginCommand { get { return "\"" + Forms.Application.ExecutablePath + "\" --login"; } }

        internal static void MigrateStartup()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                var command = key == null ? null : key.GetValue("HuayiTranslater") as string;
                if (command == null || !String.Equals(command.Trim().Trim('"'), Forms.Application.ExecutablePath,
                    StringComparison.OrdinalIgnoreCase)) return;
            }
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                key.SetValue("HuayiTranslater", LoginCommand);
        }

        private static bool IsStartup()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && key.GetValue("HuayiTranslater") != null;
        }

        private void Save(object sender, EventArgs e)
        {
            try
            {
                string value = secret.Password.Trim();
                if (value.Length == 0 && String.IsNullOrEmpty(savedKey)) { SetStatus("请先填写 DeepSeek API Key。", true); return; }
                if (value != savedKey)
                {
                    if (value.Length == 0) Credentials.Delete(); else Credentials.Save(value);
                    savedKey = value;
                    if (KeySaved != null) KeySaved(value);
                }
                if ((startup.IsChecked == true) != IsStartup())
                {
                    using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                    {
                        if ((startup.IsChecked == true)) key.SetValue("HuayiTranslater", LoginCommand);
                        else key.DeleteValue("HuayiTranslater", false);
                    }
                }
                Close();
            }
            catch (Exception ex) { SetStatus("保存失败。" + ex.Message, true); }
        }

        private async void TestConnection(object sender, EventArgs e)
        {
            var source = new CancellationTokenSource();
            testing = source;
            test.IsEnabled = false;
            SetStatus("正在翻译测试短句 “The sample is ready.”", false);
            var result = new System.Text.StringBuilder();
            try
            {
                await DeepSeek.TranslateAsync(secret.Password.Trim(), "The sample is ready.", delta => result.Append(delta), source.Token);
                if (!IsDisposed && !source.IsCancellationRequested) SetStatus("连接成功 · " + result.ToString().Trim(), false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!IsDisposed && !source.IsCancellationRequested) SetStatus(ex.Message, true); }
            finally
            {
                testing = null;
                if (!IsDisposed) test.IsEnabled = secret.Password.Trim().Length != 0;
                source.Dispose();
            }
        }

        private void SetStatus(string message, bool error)
        {
            status.Text = message ?? "";
            status.Foreground = ColorBrush(error ? "#833D2E" : "#28573F");
            feedback.Background = ColorBrush(error ? "#FAEBE6" : "#ECF3E8");
            feedback.Visibility = String.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            view.UpdateLayout();
            view.InvalidateMeasure();
            FitView();
        }
    }
}
