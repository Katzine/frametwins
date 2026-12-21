using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Xml;
using System.Xml.Linq;
using Forms = System.Windows.Forms;

namespace FrameTwins
{
    internal sealed class WindowPlacementStore
    {
        private string display;
        private int x, y, width, height, dpi;
        private bool maximized;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct NativePlacement
        {
            public int Length, Flags, Show;
            public System.Drawing.Point Minimum, Maximum;
            public NativeRect Normal;
        }
        [DllImport("user32.dll")]
        private static extern bool GetWindowPlacement(IntPtr handle, ref NativePlacement placement);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(System.Drawing.Point point, uint flags);
        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

        private static int ScreenDpi(Forms.Screen screen, IntPtr handle)
        {
            try
            {
                var monitor = MonitorFromPoint(screen.Bounds.Location, 2);
                uint dx, dy;
                if (GetDpiForMonitor(monitor, 0, out dx, out dy) == 0 && dx > 0) return (int)dx;
            }
            catch (DllNotFoundException) {}
            catch (EntryPointNotFoundException) {}
            using (var graphics = Graphics.FromHwnd(handle)) return (int)Math.Round(graphics.DpiX);
        }

        internal static void Attach(Window window, string preferences)
        {
            if (String.IsNullOrEmpty(preferences)) return;
            string path = Path.ChangeExtension(Path.GetFullPath(preferences), "window.xml");
            var saved = Read(path);
            if (saved != null)
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.SourceInitialized += delegate { saved.Restore(window); };
            }
            WindowPlacementStore onClose = null;
            // Closed runs after cancellation handlers; the window handle is still valid in Closing.
            window.Closing += delegate { onClose = Capture(new WindowInteropHelper(window).Handle); };
            window.Closed += delegate { if (onClose != null) onClose.Write(path); };
        }

        internal static WindowPlacementStore Capture(IntPtr handle)
        {
            var p = new NativePlacement { Length = Marshal.SizeOf(typeof(NativePlacement)) };
            if (handle == IntPtr.Zero || !GetWindowPlacement(handle, ref p)) return null;
            var screen = Forms.Screen.FromHandle(handle);
            var normal = p.Normal;
            if (normal.Right <= normal.Left || normal.Bottom <= normal.Top) return null;
            // WINDOWPLACEMENT uses workspace coordinates. Subtracting the monitor origin
            // produces an offset from the working area, including for a top/left taskbar.
            return new WindowPlacementStore {
                display = screen.DeviceName, dpi = ScreenDpi(screen, handle),
                x = normal.Left - screen.Bounds.Left, y = normal.Top - screen.Bounds.Top,
                width = normal.Right - normal.Left, height = normal.Bottom - normal.Top,
                maximized = p.Show == 3 || ((p.Show == 2 || p.Show == 6 || p.Show == 7) && (p.Flags & 2) != 0)
            };
        }

        internal static Rectangle Fit(Rectangle work, int x, int y, int width, int height, double scale, Rectangle[] neighbors)
        {
            double w = Math.Max(1, Math.Round(width * scale)), h = Math.Max(1, Math.Round(height * scale));
            double left = work.Left + Math.Round(x * scale), top = work.Top + Math.Round(y * scale);
            // Restore a window straddling connected monitors while its title bar remains reachable.
            var desktop = neighbors.Aggregate(work, Rectangle.Union);
            if (w <= desktop.Width && h <= desktop.Height && left >= desktop.Left && left + w <= desktop.Right &&
                top >= desktop.Top && top + h <= desktop.Bottom)
            {
                var candidate = new Rectangle((int)left, (int)top, (int)w, (int)h);
                var title = new Rectangle(candidate.Left, candidate.Top, candidate.Width, Math.Min(24, candidate.Height));
                if (work.IntersectsWith(candidate) && neighbors.Any(area => area.IntersectsWith(candidate)) &&
                    neighbors.Concat(new[] { work }).Any(area => area.Top <= title.Top && area.Bottom >= title.Bottom &&
                        Rectangle.Intersect(area, title).Width >= 100))
                    return candidate;
            }
            w = Math.Min(work.Width, w); h = Math.Min(work.Height, h);
            return new Rectangle((int)Math.Max(work.Left, Math.Min(work.Right - w, left)),
                (int)Math.Max(work.Top, Math.Min(work.Bottom - h, top)), (int)w, (int)h);
        }

        private void Restore(Window window)
        {
            var screens = Forms.Screen.AllScreens;
            var screen = screens.FirstOrDefault(s => String.Equals(s.DeviceName, display, StringComparison.OrdinalIgnoreCase));
            var neighbors = screen == null ? new Rectangle[0] :
                screens.Where(s => s != screen).Select(s => s.WorkingArea).ToArray();
            if (screen == null) screen = Forms.Screen.PrimaryScreen;
            if (screen == null) return;
            IntPtr handle = new WindowInteropHelper(window).Handle;
            int w = Math.Max(width, (int)Math.Ceiling(window.MinWidth * dpi / 96.0));
            int h = Math.Max(height, (int)Math.Ceiling(window.MinHeight * dpi / 96.0));
            Rectangle bounds = Fit(screen.WorkingArea, x, y, w, h, (double)ScreenDpi(screen, handle) / dpi, neighbors);
            // SourceInitialized precedes Show. Keep the initial placement invisible until WPF shows it.
            if (SetWindowPos(handle, IntPtr.Zero, bounds.Left, bounds.Top, bounds.Width, bounds.Height, 0x14) && maximized)
                window.WindowState = WindowState.Maximized;
        }

        private static WindowPlacementStore Read(string path)
        {
            try
            {
                var options = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4096 };
                using (var reader = XmlReader.Create(path, options))
                {
                    var e = XElement.Load(reader);
                    int x, y, width, height, dpi;
                    string display = (string)e.Attribute("display");
                    if (e.Name != "window" || String.IsNullOrWhiteSpace(display) ||
                        !Int32.TryParse((string)e.Attribute("x"), out x) || !Int32.TryParse((string)e.Attribute("y"), out y) ||
                        !Int32.TryParse((string)e.Attribute("width"), out width) || width <= 0 ||
                        !Int32.TryParse((string)e.Attribute("height"), out height) || height <= 0 ||
                        !Int32.TryParse((string)e.Attribute("dpi"), out dpi) || dpi < 48 || dpi > 1000) return null;
                    return new WindowPlacementStore { display=display, x=x, y=y, width=width, height=height, dpi=dpi,
                        maximized=String.Equals((string)e.Attribute("maximized"), "true", StringComparison.OrdinalIgnoreCase) };
                }
            }
            catch (IOException) {}
            catch (UnauthorizedAccessException) {}
            catch (XmlException) {}
            return null;
        }

        internal void Write(string path)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                new XElement("window", new XAttribute("display", display), new XAttribute("x", x), new XAttribute("y", y),
                    new XAttribute("width", width), new XAttribute("height", height), new XAttribute("dpi", dpi),
                    new XAttribute("maximized", maximized)).Save(temp);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch (IOException) {}
            catch (UnauthorizedAccessException) {}
            finally
            {
                try { File.Delete(temp); }
                catch (IOException) {}
                catch (UnauthorizedAccessException) {}
            }
        }
    }
}
