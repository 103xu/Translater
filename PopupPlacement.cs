using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Translater
{
    internal sealed class PopupPlacement
    {
        internal static readonly string DefaultPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Huayi", "popup-placement.txt");
        public readonly string Display;
        private readonly Rectangle logical;

        internal PopupPlacement(string display, Rectangle logicalBounds)
        {
            Display = display;
            logical = logicalBounds;
        }

        internal static double Scale(Screen screen)
        {
            Point center = new Point(screen.Bounds.Left + screen.Bounds.Width / 2, screen.Bounds.Top + screen.Bounds.Height / 2);
            uint x, y;
            return GetDpiForMonitor(MonitorFromPoint(center, 2), 0, out x, out y) == 0 && x > 0 ? x / 96.0 : 1;
        }

        internal static PopupPlacement FromPixels(Rectangle bounds, Screen screen)
        {
            var area = screen.WorkingArea;
            double scale = Scale(screen);
            return new PopupPlacement(screen.DeviceName, new Rectangle(
                Round((bounds.Left - area.Left) / scale), Round((bounds.Top - area.Top) / scale),
                Round(bounds.Width / scale), Round(bounds.Height / scale)));
        }

        internal Rectangle Restore(Rectangle area, double scale)
        {
            return Fit(new Rectangle(area.Left + Round(logical.Left * scale), area.Top + Round(logical.Top * scale),
                Round(logical.Width * scale), Round(logical.Height * scale)), area, scale);
        }

        internal static Rectangle Fit(Rectangle bounds, Rectangle area, double scale)
        {
            bounds.Width = Math.Min(area.Width, Math.Max(Round(260 * scale), bounds.Width));
            bounds.Height = Math.Min(area.Height, Math.Max(Round(120 * scale), bounds.Height));
            bounds.X = Math.Max(area.Left, Math.Min(bounds.Left, area.Right - bounds.Width));
            bounds.Y = Math.Max(area.Top, Math.Min(bounds.Top, area.Bottom - bounds.Height));
            return bounds;
        }

        internal static PopupPlacement Load(string path)
        {
            try
            {
                var values = File.ReadAllLines(path);
                if (values.Length != 5) return null;
                var n = new int[4];
                for (int i = 0; i < n.Length; i++)
                    if (!Int32.TryParse(values[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out n[i])
                        || Math.Abs((long)n[i]) > 1000000) return null;
                if (n[2] <= 0 || n[3] <= 0) return null;
                return new PopupPlacement(values[0], new Rectangle(n[0], n[1], n[2], n[3]));
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        internal void Save(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string temp = path + ".tmp";
                File.WriteAllLines(temp, new[] { Display, Number(logical.X), Number(logical.Y), Number(logical.Width), Number(logical.Height) });
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string Number(int n) { return n.ToString(CultureInfo.InvariantCulture); }
        private static int Round(double n) { return (int)Math.Round(n); }
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    }
}
