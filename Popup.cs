using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Translater
{
    internal sealed class TranslationPopup : IDisposable
    {
        private readonly Border paper;
        private readonly RichTextBox body;
        private readonly ContextMenu menu;
        private readonly MenuItem copy, retry;
        private readonly StringBuilder translation = new StringBuilder();
        private HwndSource source;
        private Drawing.Icon icon;
        private SelectionContext context;
        private Drawing.Rectangle bounds, original;
        private Drawing.Point dragStart;
        private PopupPlacement placement;
        private bool dragging, waiting, failed;
        private int edges;
        private double scale = 1;
        // A minimized owner hides the HWND, but its translation is still open.
        public bool IsOpen { get { return source != null; } }
        public PopupPlacement Placement { get { return placement; } }
        public event Action<PopupPlacement> PlacementChanged;
        public bool HasFocus(IntPtr foreground)
        {
            return source != null && (foreground == source.Handle || menu.IsOpen);
        }
        public event EventHandler Dismissed;
        public event EventHandler RetryRequested;

        internal TranslationPopup(PopupPlacement initialPlacement)
        {
            placement = initialPlacement;
            body = new RichTextBox {
                IsReadOnly = true, IsUndoEnabled = false,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.FromRgb(37,47,41)),
                Padding = new Thickness(0), Margin = new Thickness(22,18,22,18),
                VerticalAlignment = VerticalAlignment.Top,
                FontFamily = new FontFamily(new Uri(AppDomain.CurrentDomain.BaseDirectory),
                    "./fonts/#Ubuntu, ./fonts/#Noto Sans CJK SC, Microsoft YaHei UI")
            };
            body.Document.PagePadding = new Thickness(0);
            body.Document.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            var paragraphs = new Style(typeof(Paragraph));
            paragraphs.Setters.Add(new Setter(Block.MarginProperty, new Thickness(0)));
            body.Document.Resources.Add(typeof(Paragraph), paragraphs);
            paper = new Border {
                Background = new SolidColorBrush(Color.FromArgb(225,250,248,241)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(136,150,154,151)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Child = body, SnapsToDevicePixels = true, UseLayoutRounding = true
            };
            menu = new ContextMenu();
            copy = new MenuItem { Header = "复制译文" };
            copy.Click += delegate {
                try { Forms.Clipboard.SetDataObject(translation.ToString(), true, 3, 30); }
                catch (ExternalException) { SetText(translation + "\n\n复制失败，请重试。"); }
            };
            retry = new MenuItem { Header = "重试" };
            retry.Click += delegate { if (RetryRequested != null) RetryRequested(this, EventArgs.Empty); };
            var close = new MenuItem { Header = "关闭" };
            close.Click += delegate { Dismiss(); };
            menu.Items.Add(copy); menu.Items.Add(retry); menu.Items.Add(close);
            paper.ContextMenu = menu;
            paper.SizeChanged += delegate { body.MaxHeight = Math.Max(1, paper.ActualHeight - 38); };
            body.ContextMenu = menu;
            menu.Opened += delegate { copy.IsEnabled = translation.Length > 0; retry.Visibility = failed ? Visibility.Visible : Visibility.Collapsed; };
            paper.PreviewMouseLeftButtonDown += Down;
            paper.PreviewMouseMove += Move;
            paper.PreviewMouseLeftButtonUp += delegate { if (dragging) paper.ReleaseMouseCapture(); };
            paper.LostMouseCapture += delegate {
                if (!dragging) return;
                dragging = false;
                if (original != bounds) SavePlacement();
            };
            paper.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Escape) { Dismiss(); e.Handled = true; }
            };
        }

        public bool BeginTranslation(SelectionContext selection)
        {
            if (source != null && GetWindow(source.Handle, GW_OWNER) != selection.Window) return false;
            if (!IsWindow(selection.Window)) return false;
            context = selection;
            if (source == null)
            {
                var options = new HwndSourceParameters("划译译文") {
                    WindowStyle = WS_POPUP,
                    ExtendedWindowStyle = WS_EX_TOOLWINDOW,
                    ParentWindow = selection.Window,
                    Width = 520, Height = 280, UsesPerPixelTransparency = true
                };
                // The source application can close between mouse-up and CreateWindowEx.
                try { source = new HwndSource(options); }
                catch (Win32Exception) { return false; }
                source.Disposed += SourceDisposed;
                if (icon == null) icon = Program.LoadIcon(32);
                SendMessage(source.Handle, 0x80, IntPtr.Zero, icon.Handle);
                SendMessage(source.Handle, 0x80, new IntPtr(1), icon.Handle);
                source.SizeToContent = SizeToContent.Manual;
                source.RootVisual = paper;
                source.AddHook(WindowMessage);
            }
            RestorePlacement();
            if (placement == null)
            {
                var screen = Forms.Screen.FromRectangle(bounds);
                placement = PopupPlacement.FromPixels(bounds, screen);
                bounds = placement.Restore(screen.WorkingArea, scale);
            }
            double sourceScale = Native.GetDpiForWindow(context.Window) / 96.0;
            double fontSize = context.LineHeight > 0 ? context.LineHeight / Math.Max(1, sourceScale) * .8 :
                context.FontPoints > 0 ? context.FontPoints * 96 / 72 : 17;
            body.FontSize = Math.Max(14, Math.Min(26, fontSize));
            body.Document.LineHeight = body.FontSize * 1.5;
            translation.Clear(); waiting = true; failed = false;
            SetText("正在翻译…");
            body.ScrollToHome();
            Position();
            SyncWithOwner();
            return IsOpen;
        }

        public void AppendTranslation(string delta)
        {
            if (!IsOpen || failed || String.IsNullOrEmpty(delta)) return;
            translation.Append(delta);
            if (waiting) { SetText(""); waiting = false; }
            double offset = body.VerticalOffset;
            body.AppendText(delta);
            body.ScrollToVerticalOffset(offset);
        }
        public void FinishTranslation()
        {
            if (IsOpen && waiting) ShowFailure("没有收到译文，请右键重试。");
        }
        public void ShowFailure(string message)
        {
            if (!IsOpen) return;
            failed = true; waiting = false;
            SetText(message + "\n\n右键可重试。");
        }

        private void SetText(string text)
        {
            body.Document.Blocks.Clear();
            body.Document.Blocks.Add(new Paragraph(new Run(text)));
        }
        public void Dismiss()
        {
            if (source != null) source.Dispose();
        }

        private void SourceDisposed(object sender, EventArgs e)
        {
            source = null;
            context = null;
            dragging = false;
            menu.IsOpen = false;
            paper.ReleaseMouseCapture();
            if (Dismissed != null) Dismissed(this, EventArgs.Empty);
        }

        public void SyncWithOwner()
        {
            if (!IsOpen) return;
            IntPtr hwnd = source.Handle;
            IntPtr owner = context.Window;
            // Windows can disown a popup when its owner belongs to another thread.
            if (GetWindow(hwnd, GW_OWNER) != owner || !IsWindow(owner))
            {
                Dismiss();
                return;
            }
            bool show = IsWindowVisible(owner) && !IsIconic(owner);
            if (!show && menu.IsOpen) menu.IsOpen = false;
            if (show != IsWindowVisible(hwnd))
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, KeepWindowOrder | SWP_NOMOVE | SWP_NOSIZE |
                    (show ? SWP_SHOWWINDOW : SWP_HIDEWINDOW));
        }

        private void RestorePlacement()
        {
            var screen = Forms.Screen.FromPoint(context.Anchor);
            if (placement != null)
            {
                foreach (var candidate in Forms.Screen.AllScreens)
                    if (candidate.DeviceName == placement.Display) { screen = candidate; break; }
            }
            scale = PopupPlacement.Scale(screen);
            var area = screen.WorkingArea;
            int width = (int)(520 * scale), height = (int)(280 * scale);
            bounds = placement != null ? placement.Restore(area, scale) : PopupPlacement.Fit(
                new Drawing.Rectangle(area.Left + (area.Width-width)/2, area.Top + (int)(area.Height*.62) - height/2,
                    width, height), area, scale);
        }
        private void SavePlacement()
        {
            var screen = Forms.Screen.FromRectangle(bounds);
            scale = PopupPlacement.Scale(screen);
            bounds = PopupPlacement.Fit(bounds, screen.WorkingArea, scale);
            placement = PopupPlacement.FromPixels(bounds, screen);
            bounds = placement.Restore(screen.WorkingArea, scale);
            Position();
            if (PlacementChanged != null) PlacementChanged(placement);
        }
        private void Position()
        {
            SetWindowPos(source.Handle, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, KeepWindowOrder);
        }
        private int Hit(Point p)
        {
            int sides = p.X < 7 ? 1 : p.X > paper.ActualWidth-7 ? 2 : 0;
            return sides | (p.Y < 7 ? 4 : p.Y > paper.ActualHeight-7 ? 8 : 0);
        }
        private void Down(object sender, MouseButtonEventArgs e)
        {
            edges = Hit(e.GetPosition(paper));
            if (edges == 0 && e.OriginalSource != paper) return;
            original = bounds; dragStart = Forms.Cursor.Position;
            dragging = paper.CaptureMouse(); e.Handled = dragging;
        }
        private void Move(object sender, MouseEventArgs e)
        {
            if (!dragging)
            {
                int hit = Hit(e.GetPosition(paper));
                paper.Cursor = hit == 0 ? null : hit == 1 || hit == 2 ? Cursors.SizeWE :
                    hit == 4 || hit == 8 ? Cursors.SizeNS : hit == 5 || hit == 10 ? Cursors.SizeNWSE : Cursors.SizeNESW;
                return;
            }
            var cursor = Forms.Cursor.Position;
            int dx=cursor.X-dragStart.X, dy=cursor.Y-dragStart.Y;
            int left=original.Left, top=original.Top, right=original.Right, bottom=original.Bottom;
            if (edges == 0) { left+=dx; right+=dx; top+=dy; bottom+=dy; }
            else
            {
                if ((edges&1)!=0) left=Math.Min(left+dx,right-(int)(260*scale));
                if ((edges&2)!=0) right=Math.Max(right+dx,left+(int)(260*scale));
                if ((edges&4)!=0) top=Math.Min(top+dy,bottom-(int)(120*scale));
                if ((edges&8)!=0) bottom=Math.Max(bottom+dy,top+(int)(120*scale));
            }
            bounds=Drawing.Rectangle.FromLTRB(left,top,right,bottom);
            Position(); e.Handled=true;
        }
        private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == 0x10) { handled = true; Dismiss(); }
            if (IsOpen && (message == 0x7e || message == 0x1a || message == 0x2e0))
                paper.Dispatcher.BeginInvoke((Action)delegate {
                    if (IsOpen && source.Handle == hwnd && !dragging) { RestorePlacement(); Position(); }
                });
            return IntPtr.Zero;
        }
        public void Dispose()
        {
            Dismiss();
            if (icon != null) icon.Dispose();
        }
        private const int WS_POPUP = unchecked((int)0x80000000), WS_EX_TOOLWINDOW = 0x80, GW_OWNER = 4;
        private const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10,
            SWP_SHOWWINDOW = 0x40, SWP_HIDEWINDOW = 0x80, SWP_NOOWNERZORDER = 0x200;
        private const uint KeepWindowOrder = SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, int command);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int width,int height,uint flags);
    }
}
