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
    internal sealed class SelectionMonitor : IDisposable
    {
        public event Action<string, SelectionContext> Selected;
        private readonly Control dispatcher = new Control();
        private readonly Native.MouseHook callback;
        private readonly Native.ForegroundHook foregroundCallback;
        private readonly SemaphoreSlim captures = new SemaphoreSlim(1);
        private readonly IntPtr dispatcherHandle;
        private IntPtr hook, foregroundHook, pendingWindow;
        private volatile bool enabled;
        private bool disposed;
        private int revision;
        private IntPtr dragWindow, previousWindow;
        private Point down, previousDown;
        private uint previousTime;
        private bool doubleClick;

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
                }
                else
                {
                    Native.UnhookWindowsHookEx(hook);
                    if (foregroundHook != IntPtr.Zero) Native.UnhookWinEvent(foregroundHook);
                    hook = foregroundHook = pendingWindow = IntPtr.Zero;
                }
                enabled = value;
                Interlocked.Increment(ref revision);
                dragWindow = previousWindow = IntPtr.Zero;
            }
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
            Interlocked.Increment(ref revision);
        }

        private bool StillCurrent(IntPtr window, int ticket)
        {
            return enabled && Volatile.Read(ref revision) == ticket && Native.GetForegroundWindow() == window;
        }

        private async void CaptureAsync(Point start, Point end, IntPtr window, int ticket)
        {
            pendingWindow = window;
            await Task.Delay(60);
            if (!StillCurrent(window, ticket)) return;
            await captures.WaitAsync();
            try
            {
                if (!StillCurrent(window, ticket)) return;
                var context = await Task.Run(delegate {
                    var result = new SelectionContext { Window = window, Anchor = end };
                    InspectPoint(start, end, result);
                    return result;
                });
                if (!StillCurrent(window, ticket)) return;
                string text = context.SelectedText;
                if (text == null && context.CanCopy)
                    text = await Task.Run(delegate {
                        return ClipboardCapture.Copy(window, dispatcherHandle, delegate { return StillCurrent(window, ticket); });
                    });
                if (!StillCurrent(window, ticket) || !IsEnglish(text)) return;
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
                        if (!StillCurrent(window, ticket)) return;
                    }
                }
                if (!StillCurrent(window, ticket)) return;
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
                captures.Release();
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

        private static void InspectPoint(Point point, Point end, SelectionContext result)
        {
            if (Native.GetAncestor(Native.WindowFromPoint(point), 2) != result.Window ||
                Native.GetAncestor(Native.WindowFromPoint(end), 2) != result.Window) return;
            AutomationElement element = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
            var elements = new List<AutomationElement>();
            bool textArea = false;
            var focus = AutomationElement.FocusedElement;
            if (focus != null && focus.Current.IsPassword) return;
            for (int depth = 0; depth < 40 && element != null; depth++)
            {
                var current = element.Current;
                var type = current.ControlType;
                if (current.IsPassword || type == ControlType.DataItem || type == ControlType.TreeItem
                    || type == ControlType.Button || type == ControlType.MenuItem || type == ControlType.ScrollBar
                    || type == ControlType.TitleBar || type == ControlType.Thumb) return;
                if (type == ControlType.Edit || type == ControlType.Document) textArea = true;
                elements.Add(element);
                if (type == ControlType.Window) break;
                element = TreeWalker.RawViewWalker.GetParent(element);
            }
            bool queriedSelection = false, partialSelection = false;
            foreach (var item in elements)
            {
                object pattern;
                if (!item.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) continue;
                try
                {
                    var textPattern = (TextPattern)pattern;
                    if (textPattern.SupportedTextSelection == SupportedTextSelection.None) continue;
                    var ranges = textPattern.GetSelection();
                    queriedSelection = true;
                    foreach (var range in ranges)
                    {
                        bool atStart = false, atEnd = false;
                        double height = 0;
                        foreach (var rect in range.GetBoundingRectangles())
                        {
                            var margin = rect;
                            margin.Inflate(12, 10);
                            atStart |= margin.Contains(point.X, point.Y);
                            atEnd |= margin.Contains(end.X, end.Y);
                            if (rect.Height > 0 && rect.Height < 200) height = rect.Height;
                        }
                        if (!atStart && !atEnd) continue;
                        string selected = range.GetText(ClipboardCapture.MaxChars + 1);
                        if (String.IsNullOrWhiteSpace(selected) || selected.Length > ClipboardCapture.MaxChars) continue;
                        // Some readers expose one TextPattern per span. A parent or Copy
                        // can provide the whole selection when a drag crossed several spans.
                        if (!atStart || !atEnd) { partialSelection = true; continue; }
                        result.SelectedText = selected;
                        result.LineHeight = height;
                        object size = range.GetAttributeValue(TextPattern.FontSizeAttribute);
                        if (size is double) result.FontPoints = (double)size;
                        return;
                    }
                }
                catch (InvalidOperationException) { }
                catch (COMException) { }
            }
            result.CanCopy = textArea && (!queriedSelection || partialSelection) && !Native.IsTerminal(result.Window);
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
        public static string Copy(IntPtr window, IntPtr owner, Func<bool> stillCurrent)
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
                    if (!stillCurrent() || Native.GetClipboardSequenceNumber() == sequence
                        || !Native.SameProcess(Native.GetClipboardOwner(), window)) return null;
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

        internal static bool IsTerminal(IntPtr window)
        {
            var name = new StringBuilder(128);
            GetClassName(window, name, name.Capacity);
            return name.ToString() == "ConsoleWindowClass" || name.ToString() == "CASCADIA_HOSTING_WINDOW_CLASS";
        }

        internal delegate void ForegroundHook(IntPtr hook, uint kind, IntPtr window, int obj, int child, uint thread, uint time);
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
        [DllImport("kernel32.dll")] internal static extern UIntPtr GlobalSize(IntPtr data);
        [DllImport("kernel32.dll")] internal static extern IntPtr GlobalLock(IntPtr data);
        [DllImport("kernel32.dll")] internal static extern bool GlobalUnlock(IntPtr data);
    }
}
