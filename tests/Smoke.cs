using System;
using System.IO;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using Translater;

internal static class Smoke
{
    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
    private static object Field(object obj, string name)
    {
        return obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).GetValue(obj);
    }
    private static string DocumentText(RichTextBox body)
    {
        return new TextRange(body.Document.ContentStart, body.Document.ContentEnd).Text.TrimEnd('\r', '\n');
    }
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out WindowRect rect);
    private static void Invoke(object obj, string method, params object[] args)
    {
        obj.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(obj, args);
    }
    private static void CheckMainCenter()
    {
        var screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
        using (var icon = Program.LoadIcon(32))
        using (var form = new SettingsForm(null, null, icon))
        {
            form.OpenCentered();
            Forms.Application.DoEvents();
            var bounds = form.Bounds;
            var display = screen.Bounds;
            var area = screen.WorkingArea;
            int expectedLeft = Math.Max(area.Left, Math.Min(display.Left + (display.Width - bounds.Width) / 2, area.Right - bounds.Width));
            int expectedTop = Math.Max(area.Top, Math.Min(display.Top + (display.Height - bounds.Height) / 2, area.Bottom - bounds.Height));
            Check(form.WindowState == Forms.FormWindowState.Normal && bounds.X == expectedLeft && bounds.Y == expectedTop,
                "main window opens centered on the full display");
            double scale = Native.GetDpiForWindow(form.Handle) / 96.0;
            if (area.Width >= 484 * scale + 32)
                Check(Math.Abs(form.ClientSize.Width - 484 * scale) <= 1, "main window keeps its original layout width");
            form.Location = area.Location;
            form.WindowState = Forms.FormWindowState.Minimized;
            form.OpenCentered();
            Forms.Application.DoEvents();
            Check(form.Bounds == bounds && form.WindowState == Forms.FormWindowState.Normal,
                "reopening the minimized main window restores the same centered bounds");
            Console.WriteLine("Display " + display + ", main window " + bounds);
        }
    }

    private static void CheckTray()
    {
        using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset))
        using (var app = new TrayApp(signal, true))
        {
            var monitor = (SelectionMonitor)Field(app, "monitor");
            Check(!monitor.Enabled && Field(app,"settings")==null, "login waits in tray without a mouse hook");
            var key = typeof(TrayApp).GetField("key", BindingFlags.NonPublic | BindingFlags.Instance);
            key.SetValue(app, null);
            Invoke(app, "OpenMain");
            var form = (Forms.Form)Field(app, "settings");
            Check(form.Visible && !monitor.Enabled, "first-time setup waits for a saved key");
            ((PasswordBox)Field(form, "secret")).Password = "test-only";
            var saved = (Action<string>)Field(form, "KeySaved");
            saved("test-only"); // Exercise the saved-key notification without touching the real credential.
            Check(monitor.Enabled, "saving the first key enables capture while the main window is open");
            Invoke(app, "OpenMain");
            Check(Object.ReferenceEquals(form, Field(app, "settings")), "reopening reuses the main window");
            var view = (FrameworkElement)Field(form, "view");
            Forms.Application.DoEvents();
            view.UpdateLayout();
            Console.WriteLine("Settings layout: client " + form.ClientSize + ", WPF content " + view.ActualWidth + " x " + view.ActualHeight);
            var preview = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight),
                96, 96, PixelFormats.Pbgra32);
            preview.Render(view);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(preview));
            using (var stream = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "main-preview.png"))) encoder.Save(stream);
            int idleHeight = form.ClientSize.Height;
            Invoke(form, "SetStatus", "连接失败，请检查网络后重试。", true);
            Forms.Application.DoEvents();
            Console.WriteLine("Feedback layout: client " + form.ClientSize + ", feedback " + ((Border)Field(form,"feedback")).ActualHeight);
            Check(form.ClientSize.Height > idleHeight, "feedback grows the settings window to fit the message");
            form.Close();
            Check(monitor.Enabled, "closing main window leaves capture active");
            var pause = (Forms.ToolStripMenuItem)Field(app,"pause");
            pause.PerformClick();
            Check(!monitor.Enabled, "pause releases capture");
            pause.PerformClick();
            Check(monitor.Enabled, "resume enables capture");
        }
    }
    private sealed class PendingTranslation
    {
        public string Text;
        public Action<string> Append;
        public CancellationToken Token;
        public readonly TaskCompletionSource<bool> Completion = new TaskCompletionSource<bool>();
    }

    private static TranslationPopup NoteFor(IList notes, IntPtr window)
    {
        foreach (var note in notes)
            if (((SelectionContext)Field(note, "Selection")).Window == window) return (TranslationPopup)Field(note, "Popup");
        throw new Exception("Missing translation for source " + window);
    }

    private static Rectangle ActualBounds(TranslationPopup popup, IntPtr owner)
    {
        var handle = ((HwndSource)Field(popup, "source")).Handle;
        WindowRect rect;
        if (GetWindow(handle, 4) != owner || !IsWindowVisible(handle) || !GetWindowRect(handle, out rect))
            throw new Exception("Expected a visible native translation window attached to " + owner);
        return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    private static bool SameBounds(Rectangle a, Rectangle b)
    {
        return Math.Abs(a.X-b.X) <= 1 && Math.Abs(a.Y-b.Y) <= 1
            && Math.Abs(a.Width-b.Width) <= 1 && Math.Abs(a.Height-b.Height) <= 1;
    }

    private static void Adjust(TranslationPopup popup, Rectangle bounds)
    {
        popup.GetType().GetField("bounds", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(popup, bounds);
        Invoke(popup, "SavePlacement"); // Same commit operation used on mouse release after moving or resizing.
    }

    private static void CheckWindowPositions()
    {
        var testPath = Path.Combine(Path.GetTempPath(), "huayi-position-" + Guid.NewGuid() + ".txt");
        Func<string, string, Action<string>, CancellationToken, Task> translate = (key, text, append, token) => {
            append(text);
            return Task.FromResult(true);
        };
        try
        {
            using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset))
            using (var first = new Forms.Form())
            using (var second = new Forms.Form())
            using (var third = new Forms.Form())
            {
                first.Show(); second.Show(); third.Show();
                var screens = Forms.Screen.AllScreens;
                var screen = Forms.Screen.FromHandle(first.Handle);
                var area = screen.WorkingArea;
                var a = new SelectionContext { Window = first.Handle, Anchor = area.Location };
                var b = new SelectionContext { Window = second.Handle, Anchor = screens[screens.Length-1].WorkingArea.Location };
                var c = new SelectionContext { Window = third.Handle, Anchor = area.Location };
                var primary = new Rectangle(area.Left + 35, area.Top + 42, area.Width/3, area.Height/3);
                var secondary = new Rectangle(area.Left + area.Width/4, area.Top + area.Height/4, area.Width/2, area.Height/2);
                var promoted = new Rectangle(secondary.Left + 20, secondary.Top + 20, secondary.Width, secondary.Height);
                using (var app = new TrayApp(signal, true, translate, testPath))
                {
                    var notes = (IList)Field(app, "translations");
                    Invoke(app, "Translate", "first", a);
                    Invoke(app, "Translate", "second", b);
                    Forms.Application.DoEvents();
                    var left = NoteFor(notes, a.Window);
                    var right = NoteFor(notes, b.Window);
                    var initial = ActualBounds(left, a.Window);
                    Check(area.Contains(initial) && Math.Abs(initial.Left + initial.Width/2 - (area.Left + area.Width/2)) <= 1
                        && Math.Abs(initial.Top + initial.Height/2 - (area.Top + (int)(area.Height*.62))) <= 1
                        && SameBounds(initial, ActualBounds(right, b.Window)), "new notes share the first selection's lower-center position");
                    Adjust(left, primary);
                    var saved = File.ReadAllText(testPath);
                    Adjust(right, secondary);
                    Invoke(app, "Translate", "second again", b);
                    Invoke(app, "Translate", "first again", a);
                    Invoke(app, "Translate", "third", c);
                    Forms.Application.DoEvents();
                    var last = NoteFor(notes, c.Window);
                    Check(SameBounds(ActualBounds(left, a.Window), primary) && SameBounds(ActualBounds(right, b.Window), secondary)
                        && SameBounds(ActualBounds(last, c.Window), primary) && saved == File.ReadAllText(testPath),
                        "reselection retains each note and a third note inherits only the oldest note's placement");
                    left.Dismiss();
                    Check(saved == File.ReadAllText(testPath), "closing the oldest note preserves the saved location");
                    Adjust(last, secondary);
                    Check(saved == File.ReadAllText(testPath), "a younger remaining note cannot write the shared location");
                    Adjust(right, promoted);
                    Check(saved != File.ReadAllText(testPath), "the next-oldest note can save its next adjustment");
                    Console.WriteLine("Native bounds (pixels) initial=" + initial + " first adjusted=" + primary
                        + " second adjusted=" + secondary + " monitors=" + screens.Length);
                }
                using (var app = new TrayApp(signal, true, translate, testPath))
                {
                    Invoke(app, "Translate", "new session", c);
                    var reopened = NoteFor((IList)Field(app, "translations"), c.Window);
                    Check(SameBounds(ActualBounds(reopened, c.Window), promoted), "a fresh session restores the primary note's saved bounds");
                }
            }
        }
        finally { File.Delete(testPath); }
    }

    private static void CheckWindowTranslations()
    {
        var requests = new List<PendingTranslation>();
        using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset))
        using (var app = new TrayApp(signal, true, (key, text, append, token) => {
            var request = new PendingTranslation { Text = text, Append = append, Token = token };
            requests.Add(request);
            return request.Completion.Task;
        }))
        using (var first = new Forms.Form())
        using (var second = new Forms.Form())
        {
            first.Show();
            second.Show();
            var a = new SelectionContext { Window = first.Handle };
            var b = new SelectionContext { Window = second.Handle };
            var notes = (IList)Field(app, "translations");
            Invoke(app, "Translate", "first", a);
            Invoke(app, "Translate", "second", b);
            var left = NoteFor(notes, a.Window);
            var right = NoteFor(notes, b.Window);
            var leftBody = (RichTextBox)Field(left, "body");
            var rightBody = (RichTextBox)Field(right, "body");
            Check(notes.Count == 2 && GetWindow(((HwndSource)Field(left, "source")).Handle, 4) == a.Window
                && GetWindow(((HwndSource)Field(right, "source")).Handle, 4) == b.Window,
                "each source window owns a separate note");
            requests[1].Append("Two");
            requests[0].Append("One");
            Forms.Application.DoEvents();
            Check(DocumentText(leftBody) == "One" && DocumentText(rightBody) == "Two",
                "interleaved translations are routed to their own notes");
            requests[0].Append("obsolete");
            Invoke(app, "Translate", "updated", a);
            requests[2].Append("New");
            Forms.Application.DoEvents();
            Check(requests[0].Token.IsCancellationRequested && !requests[1].Token.IsCancellationRequested
                && left == NoteFor(notes, a.Window) && DocumentText(leftBody) == "New"
                && DocumentText(rightBody) == "Two", "reselection replaces only its own stream and ignores stale chunks");

            requests[1].Completion.SetException(new InvalidOperationException("sample failure"));
            Check(SpinWait.SpinUntil(delegate {
                Forms.Application.DoEvents();
                return DocumentText(rightBody).Contains("sample failure");
            }, 3000), "a failed request reports its error in the originating note");
            ((MenuItem)Field(right, "retry")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(requests.Count == 4 && requests[3].Text == "second" && !requests[2].Token.IsCancellationRequested,
                "retry uses that window's original and leaves other requests active");
            first.Close();
            Forms.Application.DoEvents();
            left.SyncWithOwner();
            Check(notes.Count == 1 && !left.IsOpen && right.IsOpen && requests[2].Token.IsCancellationRequested
                && !requests[3].Token.IsCancellationRequested, "closing one source preserves the other translation");
            requests[3].Append("Retried");
            Forms.Application.DoEvents();
            Check(DocumentText(rightBody) == "Retried", "the remaining translation continues streaming");
            right.Dismiss();
            Check(notes.Count == 0 && requests[3].Token.IsCancellationRequested, "dismissing a note releases its request");
            foreach (var request in requests) request.Completion.TrySetResult(true);
            Forms.Application.DoEvents();
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Forms.Application.EnableVisualStyles();
            if (Array.IndexOf(args, "--main-center") >= 0) { CheckMainCenter(); return 0; }
            CheckWindowPositions();
            if (Array.IndexOf(args, "--positions") >= 0) return 0;
            CheckTray();
            CheckWindowTranslations();
            string testPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test-placement-" + Guid.NewGuid() + ".txt");
            var sample = new PopupPlacement("disconnected", new Rectangle(-50, 9000, 500, 220));
            sample.Save(testPath);
            var restored = PopupPlacement.Load(testPath);
            Check(restored.Display == sample.Display &&
                restored.Restore(new Rectangle(-1920, 0, 1920, 1000), 1.5) == new Rectangle(-1920, 670, 750, 330),
                "saved placement restores at new DPI within negative monitor coordinates");
            File.WriteAllText(testPath, "damaged");
            Check(PopupPlacement.Load(testPath) == null, "invalid saved placement falls back to defaults");
            File.Delete(testPath);
            Check(SelectionMonitor.IsEnglish("The sample 准备好了") && !SelectionMonitor.IsEnglish("样品 42")
                && !SelectionMonitor.IsEnglish("  "), "English selection filter");
            using (var host = new Forms.Form { Width=1000, Height=800, Text="划译回归检查" })
            using (var popup = new TranslationPopup(PopupPlacement.Load(testPath)))
            {
                popup.PlacementChanged += position => position.Save(testPath);
                host.Show(); Forms.Application.DoEvents();
                var context = new SelectionContext { Window=host.Handle, FontPoints=0, LineHeight=0 };
                IntPtr foreground = Native.GetForegroundWindow();
                popup.BeginTranslation(context);
                Forms.Application.DoEvents();
                var body = (RichTextBox)Field(popup,"body");
                var paper = (Border)Field(popup,"paper");
                var hwnd = ((HwndSource)Field(popup, "source")).Handle;
                int style = GetWindowLong(hwnd, -20);
                Check((style & 0x80) != 0 && (style & (0x8 | 0x40000)) == 0 &&
                    GetWindow(hwnd, 4) == host.Handle, "tool window is owned by the selection window");
                Check(Native.GetForegroundWindow() == foreground, "opening a translation preserves the foreground window");
                Check(body.FontSize==17 && body.Document.LineHeight==25.5,"17 DIP fallback with 1.5 line height");
                Check(((SolidColorBrush)paper.Background).Color.A==225 && body.Opacity==1,"paper alpha and opaque text");
                popup.AppendTranslation("温度与反应速率有关，但这一结果尚不能确立因果关系。\n\n当 T = 298 K 时，样品的质量为 2.5 mg [12]。");
                Forms.Application.DoEvents();
                var bounds = (Rectangle)Field(popup,"bounds");
                Check(DocumentText(body).StartsWith("温度") && DocumentText(body).Contains("2.5 mg")
                    && !DocumentText(body).Contains("正在翻译"),"streamed text replaces waiting state");
                host.WindowState = Forms.FormWindowState.Minimized;
                Forms.Application.DoEvents();
                popup.SyncWithOwner();
                Check(popup.IsOpen && !IsWindowVisible(hwnd), "minimizing the owner hides the open note");
                popup.AppendTranslation("译文继续。");
                host.WindowState = Forms.FormWindowState.Normal;
                Forms.Application.DoEvents();
                popup.SyncWithOwner();
                Check(IsWindowVisible(hwnd) && DocumentText(body).EndsWith("译文继续。"),
                    "restoring the owner shows text received while minimized");
                popup.FinishTranslation();
                popup.Dismiss();
                popup.BeginTranslation(context);
                Check(bounds == (Rectangle)Field(popup,"bounds"),"placement retained between selections");
                context.LineHeight=1000;
                popup.BeginTranslation(context);
                Check(body.FontSize==26 && body.Document.LineHeight == 39,"large source font is clamped");
                context.LineHeight=1;
                popup.BeginTranslation(context);
                Check(body.FontSize==14 && body.Document.LineHeight == 21,"small source font is clamped");
                context.LineHeight=0;
                popup.BeginTranslation(context);
                popup.AppendTranslation("温度与反应速率有关，但这一结果尚不能确立因果关系。\n\n当 T = 298 K 时，样品的质量为 2.5 mg [12]。研究结果提示，这一效应可能受实验条件影响。");
                popup.FinishTranslation(); Forms.Application.DoEvents();
                paper.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(paper.ActualWidth),(int)Math.Ceiling(paper.ActualHeight),96,96,PixelFormats.Pbgra32);
                bitmap.Render(paper);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using(var file=File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"popup-preview.png"))) encoder.Save(file);
                popup.ShowFailure("连接中断");
                Check(DocumentText(body).Contains("连接中断"),"error feedback visible without heading");
                bool retried = false;
                popup.RetryRequested += delegate { retried = true; };
                ((MenuItem)Field(popup, "retry")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(retried, "retry menu dispatches a new request");
                var adjusted = new Rectangle(bounds.Left + 14, bounds.Top - 20, bounds.Width - 30, bounds.Height - 18);
                typeof(TranslationPopup).GetField("bounds", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(popup,adjusted);
                Invoke(popup,"SavePlacement");
                using (var next = new TranslationPopup(PopupPlacement.Load(testPath)))
                {
                    next.BeginTranslation(context);
                    var savedBounds = (Rectangle)Field(popup,"bounds");
                    var nextBounds = (Rectangle)Field(next,"bounds");
                    Check(Math.Abs(nextBounds.X-savedBounds.X)<=1 && Math.Abs(nextBounds.Y-savedBounds.Y)<=1 &&
                        Math.Abs(nextBounds.Width-savedBounds.Width)<=1 && Math.Abs(nextBounds.Height-savedBounds.Height)<=1,
                        "a new window restores the user's position and size from disk");
                }
                File.Delete(testPath);
                popup.Dismiss(); Check(!popup.IsOpen,"dismiss closes popup");
                Check(ClipboardCapture.Copy(host.Handle,host.Handle,delegate{return false;})==null,"cancelled selection never copies");
            }
            if (args.Length>0 && args[0]=="--api")
            {
                string key=Credentials.Read();
                if(String.IsNullOrEmpty(key)) throw new Exception("No configured key for API check");
                var output=new System.Text.StringBuilder();
                DeepSeek.TranslateAsync(key,"At T = 298 K, the sample mass was 2.5 mg [12]. Higher temperature was associated with faster reaction rates, but this observational result does not establish causality and may depend on experimental conditions.",s=>output.Append(s),CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine("TRANSLATION " + output);
                Check(output.ToString().Contains("298") && output.ToString().Contains("2.5") && output.ToString().Contains("[12]"),"API preserves quantities and citation");
            }
            return 0;
        }
        catch(Exception ex) { Console.WriteLine("FAIL " + ex); return 1; }
    }
}
