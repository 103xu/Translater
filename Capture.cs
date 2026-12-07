using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;

namespace Translater
{
    internal sealed class SelectionMonitor : IDisposable, IMessageFilter
    {
        private const int HotkeyId = 1, WmHotkey = 0x0312;
        private const uint CtrlAltNoRepeat = 0x4003;
        public event Action<string, SelectionContext> Selected;
        private readonly Control dispatcher = new Control();
        private readonly Native.MouseHook callback;
        private readonly Native.ForegroundHook foregroundCallback;
        private readonly SemaphoreSlim clipboardCopies = new SemaphoreSlim(1);
        private readonly IntPtr dispatcherHandle;
        private IntPtr hook, foregroundHook, pendingWindow;
        private volatile bool enabled;
        private bool disposed;
        private int revision;
        private IntPtr dragWindow, previousWindow;
        private Point down, previousDown;
        private uint previousTime;
        private bool doubleClick;
        public bool HotkeyRegistered { get; private set; }

        public SelectionMonitor()
        {
            dispatcherHandle = dispatcher.Handle;
            callback = OnMouse;
            foregroundCallback = delegate(IntPtr handle, uint kind, IntPtr window, int obj, int child, uint thread, uint time) {
                if (pendingWindow != IntPtr.Zero && window != pendingWindow) CancelPending();
            };
        }

        public bool Enabled
        {
            get { return enabled; }
            set
            {
                if (enabled == value) return;
                if (value)
                {
                    hook = Native.SetWindowsHookEx(14, callback, Native.GetModuleHandle(null), 0);
                    if (hook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                    foregroundHook = Native.SetWinEventHook(3, 3, IntPtr.Zero, foregroundCallback, 0, 0, 0);
                    HotkeyRegistered = Native.RegisterHotKey(dispatcherHandle, HotkeyId, CtrlAltNoRepeat, (uint)Keys.T);
                    if (HotkeyRegistered) Application.AddMessageFilter(this);
                }
                else
                {
                    if (HotkeyRegistered)
                    {
                        Application.RemoveMessageFilter(this);
                        Native.UnregisterHotKey(dispatcherHandle, HotkeyId);
                        HotkeyRegistered = false;
                    }
                    Native.UnhookWindowsHookEx(hook);
                    if (foregroundHook != IntPtr.Zero) Native.UnhookWinEvent(foregroundHook);
                    hook = foregroundHook = pendingWindow = IntPtr.Zero;
                }
                enabled = value;
                Interlocked.Increment(ref revision);
                dragWindow = previousWindow = IntPtr.Zero;
            }
        }

        public bool PreFilterMessage(ref Message message)
        {
            if (message.Msg != WmHotkey || message.HWnd != dispatcherHandle || message.WParam.ToInt32() != HotkeyId)
                return false;
            IntPtr window = Native.GetForegroundWindow();
            if (enabled && window != IntPtr.Zero && !Native.SameProcess(window, dispatcherHandle))
            {
                int ticket = Interlocked.Increment(ref revision);
                CaptureAsync(null, Screen.FromHandle(window).WorkingArea.Location, window, ticket);
            }
            return true;
        }

        private IntPtr OnMouse(int code, IntPtr message, IntPtr info)
        {
            int kind = message.ToInt32();
            if (code >= 0 && enabled && (kind == 0x201 || kind == 0x202))
            {
                var mouse = (Native.MouseInfo)Marshal.PtrToStructure(info, typeof(Native.MouseInfo));
                if (!disposed)
                {
                    var window = Native.GetAncestor(Native.WindowFromPoint(mouse.point), 2);
                    var foreground = Native.GetForegroundWindow();
                    // Invalidate an older capture as soon as another press arrives.
                    if (kind == 0x201) pendingWindow = IntPtr.Zero;
                    int ticket = kind == 0x201 ? Interlocked.Increment(ref revision) : revision;
                    dispatcher.BeginInvoke((Action)delegate
                    {
                        if (!disposed && enabled)
                            HandleMouse(kind, mouse, window, foreground, ticket);
                    });
                }
            }
            return Native.CallNextHookEx(hook, code, message, info);
        }

        private void HandleMouse(int kind, Native.MouseInfo mouse, IntPtr window, IntPtr foreground, int ticket)
        {
            if (kind == 0x201)
            {
                dragWindow = IntPtr.Zero;
                if (window == IntPtr.Zero || Native.SameProcess(window, dispatcherHandle))
                {
                    previousWindow = IntPtr.Zero;
                    return;
                }
                down = mouse.point;
                var area = SystemInformation.DoubleClickSize;
                doubleClick = previousWindow == window && unchecked(mouse.time - previousTime) <= Native.GetDoubleClickTime()
                    && Math.Abs(down.X - previousDown.X) <= area.Width / 2
                    && Math.Abs(down.Y - previousDown.Y) <= area.Height / 2;
                dragWindow = previousWindow = window;
                previousDown = down;
                previousTime = mouse.time;
                return;
            }
            bool sameWindow = dragWindow != IntPtr.Zero && dragWindow == window && window == foreground;
            dragWindow = IntPtr.Zero;
            if (!sameWindow || ticket != revision) return;
            var distance = SystemInformation.DragSize;
            bool dragged = Math.Abs(mouse.point.X - down.X) >= Math.Max(2, distance.Width / 2)
                || Math.Abs(mouse.point.Y - down.Y) >= Math.Max(2, distance.Height / 2);
            if (dragged) previousWindow = IntPtr.Zero;
            if (dragged || doubleClick) CaptureAsync(down, mouse.point, window, ticket);
        }

        public void CancelPending()
        {
            pendingWindow = IntPtr.Zero;
            Interlocked.Increment(ref revision);
        }

        private bool StillCurrent(IntPtr window, int ticket)
        {
            return enabled && Volatile.Read(ref revision) == ticket && Native.GetForegroundWindow() == window;
        }

        private async void CaptureAsync(Point? start, Point end, IntPtr window, int ticket)
        {
            pendingWindow = window;
            try
            {
                if (start.HasValue) await Task.Delay(60);
                if (!StillCurrent(window, ticket)) return;
                IntPtr focusedWindow = Native.FocusedWindow(window);
                if (Native.IsPasswordEdit(focusedWindow)) return;
                Func<bool> currentFocus = delegate {
                    return StillCurrent(window, ticket) && Native.FocusedWindow(window) == focusedWindow;
                };
                if (!start.HasValue)
                {
                    while (Native.TranslationKeysDown() && currentFocus()) await Task.Delay(20);
                    if (!currentFocus()) return;
                }
                var context = await Task.Run(delegate {
                    var result = new SelectionContext { Window = window, Anchor = end };
                    InspectSelection(start, end, focusedWindow, result);
                    return result;
                });
                if (!currentFocus()) return;
                string text = context.SelectedText;
                if (text == null && context.CanCopy)
                {
                    await clipboardCopies.WaitAsync();
                    try
                    {
                        text = await Task.Run(delegate {
                            return ClipboardCapture.Copy(window, dispatcherHandle, delegate {
                                return focusedWindow != IntPtr.Zero && currentFocus() && !Native.IsPasswordEdit(focusedWindow);
                            }, focusedWindow);
                        });
                    }
                    finally { clipboardCopies.Release(); }
                }
                if (!currentFocus() || !IsEnglish(text)) return;
                if (context.SelectedText != null)
                {
                    for (int attempt = 0; ; attempt++)
                    {
                        try { Clipboard.SetDataObject(text, true, 0, 0); break; }
                        catch (ExternalException)
                        {
                            if (attempt >= 3) return;
                        }
                        await Task.Delay(25);
                        if (!currentFocus()) return;
                    }
                }
                if (!currentFocus()) return;
                var handler = Selected;
                if (handler != null) handler(text.Trim(), context);
            }
            catch (ElementNotAvailableException) { }
            catch (COMException) { }
            catch (InvalidOperationException) { }
            catch (UnauthorizedAccessException) { }
            catch (NotSupportedException) { }
            catch (ArgumentException) { }
            finally
            {
                if (ticket == revision) pendingWindow = IntPtr.Zero;
            }
        }

        internal static bool IsEnglish(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return false;
            int latin = 0, han = 0;
            foreach (char c in text)
            {
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) latin++;
                else if (c >= '\u3400' && c <= '\u9fff') han++;
            }
            return latin > han;
        }

        private enum TargetKind { Outside, Password, Command, Content, Text }

        // Follow only paths that reach this particular foreground window, including embedded providers.
        private static TargetKind AddProviders(AutomationElement element, AutomationElement root, List<AutomationElement> providers)
        {
            var path = new List<AutomationElement>();
            var kind = TargetKind.Content;
            for (int depth = 0; depth < 128 && element != null; depth++)
            {
                var current = element.Current;
                var type = current.ControlType;
                if (current.IsPassword) return TargetKind.Password;
                if (type == ControlType.Button || type == ControlType.MenuItem || type == ControlType.ScrollBar
                    || type == ControlType.TitleBar || type == ControlType.Thumb) return TargetKind.Command;
                if (type == ControlType.Text || type == ControlType.Edit || type == ControlType.Document) kind = TargetKind.Text;
                path.Add(element);
                if (Automation.Compare(element, root))
                {
                    foreach (var item in path)
                        if (!providers.Contains(item)) providers.Add(item);
                    return kind;
                }
                element = TreeWalker.RawViewWalker.GetParent(element);
            }
            return TargetKind.Outside;
        }

        private static void InspectSelection(Point? start, Point end, IntPtr focusedWindow, SelectionContext result)
        {
            var root = AutomationElement.FromHandle(result.Window);
            var providers = new List<AutomationElement>();
            bool textArea = false;
            if (start.HasValue)
            {
                Point first = start.Value;
                foreach (var point in first == end ? new[] { first } : new[] { first, end })
                {
                    if (Native.GetAncestor(Native.WindowFromPoint(point), 2) != result.Window) return;
                    var hit = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
                    var target = AddProviders(hit, root, providers);
                    if (target == TargetKind.Password || target == TargetKind.Command) return;
                    textArea |= target == TargetKind.Text;
                }
            }
            var focus = AutomationElement.FocusedElement;
            if (focus == null && focusedWindow != IntPtr.Zero) focus = AutomationElement.FromHandle(focusedWindow);
            var focusKind = AddProviders(focus, root, providers);
            if (focusKind == TargetKind.Password) return;
            bool hasFocus = focusKind == TargetKind.Content || focusKind == TargetKind.Text;
            if (!start.HasValue && !hasFocus) return;
            if (start.HasValue && !textArea && focusKind == TargetKind.Text)
            {
                var bounds = focus.Current.BoundingRectangle;
                textArea = bounds.Contains(start.Value.X, start.Value.Y) && bounds.Contains(end.X, end.Y);
            }

            bool queriedSelection = false, copyWholeSelection = false;
            foreach (var item in providers)
            {
                try
                {
                    object pattern;
                    if (!item.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) continue;
                    var textPattern = (TextPattern)pattern;
                    if (textPattern.SupportedTextSelection == SupportedTextSelection.None) continue;
                    var ranges = textPattern.GetSelection();
                    queriedSelection = true;
                    if (ranges == null) continue;
                    foreach (var range in ranges)
                    {
                        string selected = range.GetText(ClipboardCapture.MaxChars + 1);
                        if (String.IsNullOrWhiteSpace(selected)) continue;
                        if (selected.Length > ClipboardCapture.MaxChars) return;
                        if (start.HasValue)
                        {
                            bool atStart = false, atEnd = false;
                            var rectangles = range.GetBoundingRectangles();
                            if (rectangles == null || rectangles.Length == 0)
                            {
                                copyWholeSelection = true;
                                continue;
                            }
                            foreach (var rect in rectangles)
                            {
                                var margin = rect;
                                margin.Inflate(12, 10);
                                atStart |= margin.Contains(start.Value.X, start.Value.Y);
                                atEnd |= margin.Contains(end.X, end.Y);
                                if (rect.Height > 0 && rect.Height < 200) result.LineHeight = rect.Height;
                            }
                            if (!atStart || !atEnd)
                            {
                                copyWholeSelection |= atStart || atEnd;
                                continue;
                            }
                        }
                        if (ranges.Length > 1)
                        {
                            // Let the application copy all selected fragments with their original separators.
                            copyWholeSelection = true;
                            continue;
                        }
                        result.SelectedText = selected;
                        object size = range.GetAttributeValue(TextPattern.FontSizeAttribute);
                        if (size is double) result.FontPoints = (double)size;
                        return;
                    }
                }
                catch (ElementNotAvailableException) { }
                catch (InvalidOperationException) { }
                catch (COMException) { }
                if (result.SelectedText != null) return;
            }
            result.CanCopy = (textArea || !start.HasValue || copyWholeSelection) && hasFocus
                && (!queriedSelection || copyWholeSelection) && !Native.IsTerminal(result.Window);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Enabled = false;
            dispatcher.Dispose();
        }
    }

    internal sealed class SelectionContext
    {
        public IntPtr Window;
        public Point Anchor;
        public string SelectedText;
        public bool CanCopy;
        public double LineHeight;
        public double FontPoints;
    }

    internal static class ClipboardCapture
    {
        internal const int MaxChars = 2 * 1024 * 1024;
        public static string Copy(IntPtr window, IntPtr owner, Func<bool> stillCurrent, IntPtr focus = default(IntPtr))
        {
            if (!stillCurrent()) return null;
            uint sequence = Native.GetClipboardSequenceNumber();
            if (!stillCurrent() || !Native.CopyShortcut()) return null;
            var timeout = Stopwatch.StartNew();
            while (timeout.ElapsedMilliseconds < 1200 && stillCurrent())
            {
                Thread.Sleep(15);
                if (Native.GetClipboardSequenceNumber() == sequence || !Native.OpenClipboard(owner)) continue;
                try
                {
                    var writer = Native.GetClipboardOwner();
                    if (!stillCurrent() || Native.GetClipboardSequenceNumber() == sequence
                        || !(Native.SameProcess(writer, window) || Native.SameProcess(writer, focus))
                        || Native.IsClipboardFormatAvailable(15)) return null; // CF_HDROP is a file selection.
                    return ReadUnicode();
                }
                finally { Native.CloseClipboard(); }
            }
            return null;
        }

        private static string ReadUnicode()
        {
            var handle = Native.GetClipboardData(13);
            if (handle == IntPtr.Zero) return null;
            ulong length = Native.GlobalSize(handle).ToUInt64() / 2;
            if (length == 0 || length > MaxChars + 1) return null;
            var pointer = Native.GlobalLock(handle);
            if (pointer == IntPtr.Zero) return null;
            try
            {
                string text = Marshal.PtrToStringUni(pointer, (int)length);
                int terminator = text.IndexOf('\0');
                return terminator < 0 ? text : text.Substring(0, terminator);
            }
            finally { Native.GlobalUnlock(handle); }
        }
    }

    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct MouseInfo
        {
            public Point point;
            public uint mouseData, flags, time;
            public UIntPtr extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyboardInput
        {
            public ushort key, scan;
            public uint flags, time;
            public UIntPtr extra;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputPayload
        {
            [FieldOffset(0)] public KeyboardInput keyboard;
            [FieldOffset(0)] public MouseInfo mouse; // Pads the union to MOUSEINPUT size on x86/x64.
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint type;
            public InputPayload payload;
        }

        internal static bool CopyShortcut()
        {
            foreach (int key in new int[] { 1, 2, 0x10, 0x11, 0x12, 0x5b, 0x5c, 0x43 })
                if ((GetAsyncKeyState(key) & 0x8000) != 0) return false;
            var inputs = new Input[4];
            for (int i = 0; i < inputs.Length; i++)
            {
                inputs[i].type = 1;
                inputs[i].payload.keyboard.key = (ushort)(i == 0 || i == 3 ? 0x11 : 0x43);
                inputs[i].payload.keyboard.flags = i >= 2 ? 2u : 0u;
            }
            return SendInput(4, inputs, Marshal.SizeOf(typeof(Input))) == 4;
        }

        internal static bool SameProcess(IntPtr left, IntPtr right)
        {
            uint a, b;
            return GetWindowThreadProcessId(left, out a) != 0 && GetWindowThreadProcessId(right, out b) != 0 && a == b;
        }

        internal static bool TranslationKeysDown()
        {
            return (GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) != 0
                || (GetAsyncKeyState((int)Keys.Menu) & 0x8000) != 0 || (GetAsyncKeyState((int)Keys.T) & 0x8000) != 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            public int size, flags;
            public IntPtr active, focus, capture, menuOwner, moveSize, caret;
            public Rectangle caretRect;
        }

        internal static IntPtr FocusedWindow(IntPtr window)
        {
            var info = new GuiThreadInfo { size = Marshal.SizeOf(typeof(GuiThreadInfo)) };
            return GetGUIThreadInfo(0, ref info) && info.focus != IntPtr.Zero && GetAncestor(info.focus, 2) == window
                ? info.focus : IntPtr.Zero;
        }

        internal static bool IsPasswordEdit(IntPtr handle)
        {
            if (handle == IntPtr.Zero || (GetWindowLong(handle, -16) & 0x20) == 0) return false;
            var name = new StringBuilder(128);
            GetClassName(handle, name, name.Capacity);
            string type = name.ToString();
            return type.Equals("Edit", StringComparison.OrdinalIgnoreCase)
                || type.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase)
                || type.StartsWith("WindowsForms10.EDIT.", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsTerminal(IntPtr window)
        {
            var name = new StringBuilder(128);
            GetClassName(window, name, name.Capacity);
            return name.ToString() == "ConsoleWindowClass" || name.ToString() == "CASCADIA_HOSTING_WINDOW_CLASS";
        }

        internal delegate void ForegroundHook(IntPtr hook, uint kind, IntPtr window, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")] internal static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr window, int id);
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll")] internal static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, ForegroundHook callback, uint process, uint thread, uint flags);
        [DllImport("user32.dll")] internal static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
        internal delegate IntPtr MouseHook(int code, IntPtr message, IntPtr info);
        [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr SetWindowsHookEx(int id, MouseHook callback, IntPtr module, uint thread);
        [DllImport("user32.dll")] internal static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr info);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] internal static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] internal static extern uint GetDoubleClickTime();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
        [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] internal static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] internal static extern bool OpenClipboard(IntPtr owner);
        [DllImport("user32.dll")] internal static extern bool CloseClipboard();
        [DllImport("user32.dll")] internal static extern IntPtr GetClipboardData(uint format);
        [DllImport("user32.dll")] internal static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("kernel32.dll")] internal static extern UIntPtr GlobalSize(IntPtr data);
        [DllImport("kernel32.dll")] internal static extern IntPtr GlobalLock(IntPtr data);
        [DllImport("kernel32.dll")] internal static extern bool GlobalUnlock(IntPtr data);
    }
}
