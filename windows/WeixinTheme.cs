using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

internal static class WeixinTheme
{
    internal enum ThemeMode { Unknown, Light, Dark }
    private enum Appearance { FollowSystem, Light, Dark }

    internal sealed class ThemeResult
    {
        internal bool Success { get; private set; }
        internal ThemeMode Mode { get; private set; }
        internal string Message { get; private set; }

        internal ThemeResult(bool success, ThemeMode mode, string message)
        {
            Success = success;
            Mode = mode;
            Message = message;
        }
    }

    private const uint MouseMove = 0x0200;
    private const uint LeftButtonDown = 0x0201;
    private const uint LeftButtonUp = 0x0202;
    private const uint Close = 0x0010;
    private const uint Wheel = 0x020a;
    private const uint DefaultColor = 0xffffffff;
    private static readonly object ChangeLock = new object();

    internal static ThemeMode Detect(IntPtr mainWindow)
    {
        try
        {
            if (!ValidMainWindow(mainWindow)) return ThemeMode.Unknown;
            using (var screen = Capture(mainWindow))
            {
                var scale = ScaleOf(mainWindow);
                Point menuPoint;
                if (!TryFindMenuIcon(screen, scale, out menuPoint)) return ThemeMode.Unknown;
                return DetectSidebar(screen, scale);
            }
        }
        catch (ExternalException)
        {
            return ThemeMode.Unknown;
        }
        catch (InvalidOperationException)
        {
            return ThemeMode.Unknown;
        }
    }

    internal static ThemeResult Toggle(IntPtr mainWindow)
    {
        lock (ChangeLock)
        {
            var current = Detect(mainWindow);
            if (current == ThemeMode.Unknown)
                return new ThemeResult(false, current, "无法确认微信当前外观，请打开微信主窗口后重试。");
            return ChangeAppearance(mainWindow, current == ThemeMode.Dark ? Appearance.Light : Appearance.Dark);
        }
    }

    internal static ThemeResult Set(IntPtr mainWindow, ThemeMode mode)
    {
        if (mode == ThemeMode.Unknown)
            throw new ArgumentOutOfRangeException("mode");
        lock (ChangeLock)
            return ChangeAppearance(mainWindow, mode == ThemeMode.Dark ? Appearance.Dark : Appearance.Light);
    }

    internal static ThemeResult RestoreFollowSystem(IntPtr mainWindow)
    {
        lock (ChangeLock)
            return ChangeAppearance(mainWindow, Appearance.FollowSystem);
    }

    private static ThemeResult ChangeAppearance(IntPtr mainWindow, Appearance requested)
    {
        var stage = "确认微信主窗口";
        IntPtr mainMenu = IntPtr.Zero, settings = IntPtr.Zero, options = IntPtr.Zero;
        HashSet<IntPtr> originallyVisible = null;
        uint pid = 0;
        OffscreenWindows transient = null;
        try
        {
            if (!ValidMainWindow(mainWindow))
                throw new InvalidOperationException("请先打开微信主窗口。");
            GetWindowThreadProcessId(mainWindow, out pid);
            var engine = OcrEngine.TryCreateFromLanguage(new Language("zh-Hans-CN"));
            if (engine == null)
                throw new InvalidOperationException("系统没有安装简体中文 OCR。");
            var initialMode = Detect(mainWindow);
            var scale = ScaleOf(mainWindow);
            Point menuPoint;
            Size mainSize;
            using (var screen = Capture(mainWindow))
            {
                if (!TryFindMenuIcon(screen, scale, out menuPoint))
                    throw new InvalidOperationException("没有识别到微信左下角的菜单按钮。");
                mainSize = screen.Size;
            }

            originallyVisible = new HashSet<IntPtr>(VisibleWindows(pid));
            transient = new OffscreenWindows(pid, originallyVisible);
            stage = "打开微信菜单";
            Click(mainWindow, pid, menuPoint, mainSize);
            var menu = WaitForWindow(pid, originallyVisible, true, transient, delegate(IntPtr hwnd)
            {
                using (var image = Capture(hwnd))
                {
                    var labels = Recognize(image, PopupContent(image, ScaleOf(hwnd)), engine);
                    var settingsLabel = Find(labels, "设置");
                    if (settingsLabel == null || (Find(labels, "意见反馈") == null && Find(labels, "聊天文件") == null))
                        return null;
                    return new Destination(hwnd, settingsLabel.Position, image.Size);
                }
            });
            if (menu == null) throw new InvalidOperationException("微信菜单里没有识别到设置入口。");
            mainMenu = menu.Window;

            stage = "打开微信设置";
            Click(mainMenu, pid, menu.Position, menu.Size);
            var general = WaitForWindow(pid, new HashSet<IntPtr> { mainWindow }, false, transient, delegate(IntPtr hwnd)
            {
                using (var image = Capture(hwnd))
                {
                    var rail = Bound(image, 0, 0, Pixels(174, scale), Pixels(320, scale));
                    var labels = Recognize(image, rail, engine);
                    var generalLabel = Find(labels, "通用");
                    if (generalLabel == null || Find(labels, "通知") == null || Find(labels, "关于微信") == null)
                        return null;
                    return new Destination(hwnd, generalLabel.Position, image.Size);
                }
            });
            if (general == null) throw new InvalidOperationException("微信设置里没有识别到通用标签。");
            settings = general.Window;

            stage = "查找外观设置";
            Click(settings, pid, general.Position, general.Size);
            var appearance = WaitForAppearance(settings, scale, engine, null);
            if (appearance == null)
            {
                ScrollToGeneralStart(settings, pid);
                appearance = WaitForAppearance(settings, scale, engine, null);
            }
            if (appearance == null) throw new InvalidOperationException("微信通用设置里没有识别到外观。");
            if (appearance.Mode != requested)
            {
                stage = "打开外观选项";
                var beforeOptions = new HashSet<IntPtr>(VisibleWindows(pid));
                Click(settings, pid, appearance.Position, appearance.Size);
                var desired = WaitForWindow(pid, beforeOptions, true, transient, delegate(IntPtr hwnd)
                {
                    using (var image = Capture(hwnd))
                    {
                        var labels = Recognize(image, PopupContent(image, ScaleOf(hwnd)), engine);
                        var label = Find(labels, LabelText(requested));
                        if (label == null || !Enum.GetValues(typeof(Appearance)).Cast<Appearance>()
                            .Any(mode => mode != requested && Find(labels, LabelText(mode)) != null))
                            return null;
                        return new Destination(hwnd, label.Position, image.Size);
                    }
                });
                if (desired == null) throw new InvalidOperationException("没有识别到微信的深色和浅色选项。");
                options = desired.Window;

                stage = "保存外观并核对";
                Click(options, pid, desired.Position, desired.Size);
                var wanted = requested == Appearance.Dark ? ThemeMode.Dark : ThemeMode.Light;
                bool canvasChanged = requested != Appearance.FollowSystem && initialMode != wanted
                    && WaitForCanvas(mainWindow, wanted);
                if (!canvasChanged && WaitForAppearance(settings, scale, engine, requested) == null)
                {
                    ScrollToGeneralStart(settings, pid);
                    if (WaitForAppearance(settings, scale, engine, requested) == null)
                        throw new InvalidOperationException("微信没有回读出所选的外观。");
                }
            }

            var actualMode = requested == Appearance.FollowSystem
                ? Detect(mainWindow) : (requested == Appearance.Dark ? ThemeMode.Dark : ThemeMode.Light);
            if (actualMode == ThemeMode.Unknown)
                return new ThemeResult(true, actualMode, "微信已恢复跟随系统。");
            if (!ApplyFrame(mainWindow, actualMode))
                return new ThemeResult(false, actualMode, "微信外观已切换，系统边框更新失败。");
            return new ThemeResult(true, actualMode, "微信外观已切换。");
        }
        catch (Exception error)
        {
            if (error is OutOfMemoryException || error is StackOverflowException) throw;
            return new ThemeResult(false, Detect(mainWindow), stage + "失败。 " + error.Message);
        }
        finally
        {
            if (transient != null) transient.RestorePositionsWithoutShowing();
            CloseOwned(options, pid, originallyVisible);
            CloseOwned(mainMenu, pid, originallyVisible);
            CloseOwned(settings, pid, originallyVisible);
        }
    }

    // Keep native automation windows outside the visible desktop when their contents remain readable.
    private sealed class OffscreenWindows
    {
        private const uint PreserveWindow = 0x0001 | 0x0004 | 0x0010 | 0x0200;
        private const uint HideWindow = 0x0080;
        private const int VirtualScreenLeft = 76;
        private readonly uint processId;
        private readonly HashSet<IntPtr> originallyVisible;
        private readonly Dictionary<IntPtr, NativeRect> moved = new Dictionary<IntPtr, NativeRect>();

        internal OffscreenWindows(uint processId, HashSet<IntPtr> originallyVisible)
        {
            this.processId = processId;
            this.originallyVisible = originallyVisible;
        }

        internal void MoveVerified(IntPtr handle)
        {
            NativeRect before;
            if (originallyVisible.Contains(handle) || moved.ContainsKey(handle) || !Owned(handle)
                || !IsWindowVisible(handle) || !GetWindowRect(handle, out before))
                return;

            int width = before.Right - before.Left;
            int height = before.Bottom - before.Top;
            if (width <= 0 || height <= 0) return;
            int edge = GetSystemMetrics(VirtualScreenLeft);
            int x = edge - width - 64;
            if (!SetWindowPos(handle, IntPtr.Zero, x, before.Top, 0, 0, PreserveWindow))
            {
                Trace("move " + handle + " rejected, Win32 " + Marshal.GetLastWin32Error());
                return;
            }

            moved.Add(handle, before);
            NativeRect after;
            bool positionVerified = GetWindowRect(handle, out after)
                && after.Right < edge && after.Right - after.Left == width
                && after.Bottom - after.Top == height;
            bool canCapture = false;
            if (positionVerified)
            {
                try
                {
                    using (var snapshot = Capture(handle))
                        canCapture = HasPixelVariation(snapshot);
                }
                catch (ExternalException) { }
                catch (InvalidOperationException) { }
            }

            Trace("move " + handle + ", before " + before.Left + "," + before.Top
                + ", after " + after.Left + "," + after.Top + ", right " + after.Right
                + ", screen left " + edge + ", verified " + positionVerified
                + ", PrintWindow nonuniform " + canCapture);
            if ((!positionVerified || !canCapture) && TryRestore(handle, before, false))
                moved.Remove(handle);
        }

        internal void RestorePositionsWithoutShowing()
        {
            foreach (var entry in moved)
            {
                // Restore original coordinates while setting WS_VISIBLE off so Qt cannot persist
                // the offscreen position when WM_CLOSE is dispatched next.
                if (!TryRestore(entry.Key, entry.Value, true))
                    TryRestore(entry.Key, entry.Value, false);
            }
            moved.Clear();
        }

        private bool TryRestore(IntPtr handle, NativeRect bounds, bool hide)
        {
            if (!Owned(handle)) return true;
            bool result = SetWindowPos(handle, IntPtr.Zero, bounds.Left, bounds.Top, 0, 0,
                PreserveWindow | (hide ? HideWindow : 0));
            var error = result ? 0 : Marshal.GetLastWin32Error();
            NativeRect restored;
            result = result && GetWindowRect(handle, out restored)
                && restored.Left == bounds.Left && restored.Top == bounds.Top;
            Trace("restore " + handle + ", hide " + hide + ", verified " + result + ", Win32 " + error);
            return result;
        }

        private bool Owned(IntPtr handle)
        {
            uint current;
            return GetWindowThreadProcessId(handle, out current) != 0 && current == processId;
        }

        private static bool HasPixelVariation(Bitmap image)
        {
            var first = image.GetPixel(image.Width / 2, image.Height / 2);
            for (int row = 2; row <= 17; row++)
            {
                for (int column = 2; column <= 17; column++)
                {
                    var pixel = image.GetPixel(image.Width * column / 20, image.Height * row / 20);
                    if (Math.Abs(pixel.R - first.R) > 10 || Math.Abs(pixel.G - first.G) > 10
                        || Math.Abs(pixel.B - first.B) > 10) return true;
                }
            }
            return false;
        }

        [Conditional("THEME_OFFSCREEN_DIAGNOSTICS")]
        private static void Trace(string message)
        {
            Console.WriteLine(message);
        }
    }

    private static bool WaitForCanvas(IntPtr mainWindow, ThemeMode target)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            if (Detect(mainWindow) == target) return true;
            Thread.Sleep(55);
        } while (timer.ElapsedMilliseconds < 1200);
        return false;
    }

    private static void ScrollToGeneralStart(IntPtr window, uint pid)
    {
        uint owner;
        NativeRect bounds;
        GetWindowThreadProcessId(window, out owner);
        if (owner != pid || !GetClientRect(window, out bounds) || bounds.Right < 200 || bounds.Bottom < 200) return;

        var point = new NativePoint { X = bounds.Right * 3 / 4, Y = bounds.Bottom / 3 };
        if (!ClientToScreen(window, ref point)) return;
        var position = new IntPtr((point.Y << 16) | (point.X & 0xffff));
        const int TenWheelNotchesUp = 1200 << 16;
        PostMessage(window, Wheel, new IntPtr(TenWheelNotchesUp), position);
    }

    private sealed class Destination
    {
        internal readonly IntPtr Window;
        internal readonly Point Position;
        internal readonly Size Size;

        internal Destination(IntPtr window, Point position, Size size)
        {
            Window = window;
            Position = position;
            Size = size;
        }
    }

    private sealed class AppearanceSelection
    {
        internal readonly Appearance? Mode;
        internal readonly Point Position;
        internal readonly Size Size;

        internal AppearanceSelection(Appearance? mode, Point position, Size size)
        {
            Mode = mode;
            Position = position;
            Size = size;
        }
    }

    private sealed class TextLabel
    {
        internal readonly string Name;
        internal readonly Point Position;
        internal TextLabel(string name, Point position)
        {
            Name = name;
            Position = position;
        }
    }

    private static Destination WaitForWindow(uint pid, HashSet<IntPtr> excluded, bool popup, OffscreenWindows transient,
        Func<IntPtr, Destination> recognize)
    {
        var processed = new HashSet<IntPtr>();
        var wait = Stopwatch.StartNew();
        do
        {
            foreach (var hwnd in VisibleWindows(pid))
            {
                if (excluded.Contains(hwnd) || !QtWindow(hwnd, popup)) continue;

                try
                {
                    var target = recognize(hwnd);
                    if (target != null)
                    {
                        transient.MoveVerified(target.Window);
                        return target;
                    }
                    processed.Add(hwnd);
                }
                catch (ExternalException) { }
                catch (InvalidOperationException) { }
            }
            Thread.Sleep(processed.Count > 0 ? 130 : 80);
        } while (wait.ElapsedMilliseconds < 1800);
        return null;
    }

    private static AppearanceSelection WaitForAppearance(IntPtr window, double scale, OcrEngine engine, Appearance? expected)
    {
        var wait = Stopwatch.StartNew();
        do
        {
            try
            {
                using (var image = Capture(window))
                {
                    var left = Pixels(157, scale);
                    var region = Bound(image, left, Pixels(24, scale),
                        image.Width - left - Pixels(23, scale), Pixels(160, scale));
                    var labels = Recognize(image, region, engine);
                    var label = Find(labels, "外观");
                    if (label != null)
                    {
                        var values = labels.Where(value => value.Position.X > image.Width / 2
                            && Math.Abs(value.Position.Y - label.Position.Y) < Pixels(18, scale));
                        foreach (Appearance mode in Enum.GetValues(typeof(Appearance)))
                        {
                            if (expected.HasValue && expected.Value != mode) continue;
                            var value = Find(values, LabelText(mode));
                            if (value != null) return new AppearanceSelection(mode, value.Position, image.Size);
                        }
                        Point arrow;
                        if (!expected.HasValue && TryFindAppearanceArrow(image, label.Position.Y, scale, out arrow))
                            return new AppearanceSelection(null, arrow, image.Size);
                    }
                }
            }
            catch (ExternalException) { }
            catch (InvalidOperationException) { }
            Thread.Sleep(80);
        } while (wait.ElapsedMilliseconds < 1700);
        return null;
    }

    private static bool TryFindAppearanceArrow(Bitmap image, int labelY, double scale, out Point position)
    {
        var row = Bound(image, image.Width - Pixels(96, scale), labelY - Pixels(13, scale),
            Pixels(66, scale), Pixels(27, scale));
        var marks = new List<Point>();
        for (int y = row.Top; y < row.Bottom; y++)
        {
            for (int x = row.Left; x < row.Right; x++)
            {
                var pixel = image.GetPixel(x, y);
                if (pixel.G >= 90 && pixel.G - pixel.R > 35 && pixel.G - pixel.B > 18)
                    marks.Add(new Point(x, y));
            }
        }
        position = Point.Empty;
        if (marks.Count < Pixels(65, scale)) return false;
        int left = marks.Min(point => point.X), right = marks.Max(point => point.X);
        int top = marks.Min(point => point.Y), bottom = marks.Max(point => point.Y);
        int width = right - left, height = bottom - top;
        if (width < Pixels(7, scale) || width > Pixels(23, scale)
            || height < Pixels(7, scale) || height > Pixels(23, scale)) return false;
        position = new Point((left + right) / 2, (top + bottom) / 2);
        return true;
    }

    private static string LabelText(Appearance mode)
    {
        switch (mode)
        {
            case Appearance.Light: return "浅色模式";
            case Appearance.Dark: return "深色模式";
            default: return "跟随系统";
        }
    }

    private static TextLabel Find(IEnumerable<TextLabel> labels, string name)
    {
        return labels.FirstOrDefault(text => String.Equals(text.Name, name, StringComparison.Ordinal)
            || (text.Name.Length > name.Length && text.Name.Length - name.Length <= 2
                && text.Name.EndsWith(name, StringComparison.Ordinal)
                && text.Name.Take(text.Name.Length - name.Length).All(c => c < '\u3400')));
    }

    private static List<TextLabel> Recognize(Bitmap image, Rectangle region, OcrEngine engine)
    {
        var labels = new List<TextLabel>();
        if (region.Width <= 2 || region.Height <= 2) return labels;
        using (var crop = PrepareForOcr(image, region))
        using (var imageStream = new MemoryStream())
        {
            crop.Save(imageStream, ImageFormat.Bmp);
            imageStream.Position = 0;
            using (var random = imageStream.AsRandomAccessStream())
            {
                var decoder = BitmapDecoder.CreateAsync(random).AsTask().GetAwaiter().GetResult();
                using (var bitmap = decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore)
                    .AsTask().GetAwaiter().GetResult())
                {
                    var result = engine.RecognizeAsync(bitmap).AsTask().GetAwaiter().GetResult();
                    foreach (var line in result.Lines)
                    {
                        var spans = line.Words.Select(word => word.BoundingRect).ToList();
                        if (spans.Count == 0) continue;
                        var name = String.Concat(line.Text.Where(character => !Char.IsWhiteSpace(character)));
                        var x = (spans.Min(span => span.Left) + spans.Max(span => span.Right)) / 2;
                        var y = (spans.Min(span => span.Top) + spans.Max(span => span.Bottom)) / 2;
                        labels.Add(new TextLabel(name, new Point(region.X + (int)x, region.Y + (int)y)));
                    }
                }
            }
        }
        return labels;
    }

    private static Rectangle PopupContent(Bitmap image, double scale)
    {
        var margin = Pixels(25, scale);
        var pad = Math.Max(0, margin - 3);
        return Bound(image, pad, pad, image.Width - 2 * pad, image.Height - 2 * pad);
    }

    private static Bitmap PrepareForOcr(Bitmap image, Rectangle region)
    {
        var crop = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppRgb);
        using (var drawing = Graphics.FromImage(crop))
        using (var options = new ImageAttributes())
        {
            var center = image.GetPixel(region.Left + (region.Width / 2), region.Top + (region.Height / 2));
            if (Luminance(center) < 105)
            {
                options.SetColorMatrix(new ColorMatrix(new[]
                {
                    new[] { -1f, 0f, 0f, 0f, 0f },
                    new[] { 0f, -1f, 0f, 0f, 0f },
                    new[] { 0f, 0f, -1f, 0f, 0f },
                    new[] { 0f, 0f, 0f, 1f, 0f },
                    new[] { 1f, 1f, 1f, 0f, 1f }
                }));
            }
            drawing.DrawImage(image, new Rectangle(Point.Empty, crop.Size), region.X,
                region.Y, region.Width, region.Height, GraphicsUnit.Pixel, options);
        }
        return crop;
    }

    private static Rectangle Bound(Bitmap image, int x, int y, int w, int h)
    {
        return Rectangle.Intersect(new Rectangle(x, y, w, h), new Rectangle(Point.Empty, image.Size));
    }

    private static ThemeMode DetectSidebar(Bitmap image, double scale)
    {
        var levels = new List<int>();
        for (int logicalY = 42; logicalY < 160; logicalY += 12)
        {
            var y = Pixels(logicalY, scale);
            if (y < image.Height) levels.Add(Luminance(image.GetPixel(Pixels(10, scale), y)));
        }
        if (levels.Count == 0) return ThemeMode.Unknown;
        levels.Sort();
        int typical = levels[levels.Count / 2];
        if (typical < 90) return ThemeMode.Dark;
        if (typical > 138) return ThemeMode.Light;
        return ThemeMode.Unknown;
    }

    private static bool TryFindMenuIcon(Bitmap image, double scale, out Point location)
    {
        int x = Pixels(30, scale);
        int y = image.Height - Pixels(34, scale);
        location = new Point(x, y);
        int radius = Pixels(12, scale);
        if (!new Rectangle(Point.Empty, image.Size).Contains(new Rectangle(x - radius, y - radius, 2 * radius + 1, 2 * radius + 1)))
            return false;

        var rows = new List<int>();
        var lineInProgress = false;
        for (int row = y - radius; row <= y + radius; row++)
        {
            int background = Luminance(image.GetPixel(Pixels(12, scale), row));
            int mark = 0;
            for (int column = x - Pixels(7, scale); column <= x + Pixels(7, scale); column++)
            {
                if (Math.Abs(Luminance(image.GetPixel(column, row)) - background) >= 35) mark++;
            }
            bool occupied = mark >= Pixels(9, scale);
            if (occupied && !lineInProgress) rows.Add(row);
            lineInProgress = occupied;
        }

        for (int i = 0; i + 2 < rows.Count; i++)
        {
            int firstGap = rows[i + 1] - rows[i];
            int secondGap = rows[i + 2] - rows[i + 1];
            if (firstGap >= Pixels(3, scale) && firstGap <= Pixels(7, scale)
                && secondGap >= Pixels(3, scale) && secondGap <= Pixels(7, scale))
            {
                location = new Point(x, rows[i + 1]);
                return true;
            }
        }
        return false;
    }

    private static int Luminance(Color color)
    {
        return (color.R * 30 + color.G * 59 + color.B * 11) / 100;
    }

    private static double ScaleOf(IntPtr window)
    {
        var dpi = GetDpiForWindow(window);
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    private static int Pixels(int logical, double scale)
    {
        return (int)Math.Round(logical * scale);
    }

    private static List<IntPtr> VisibleWindows(uint pid)
    {
        var list = new List<IntPtr>();
        EnumWindows(delegate(IntPtr hwnd, IntPtr arg)
        {
            uint owner;
            GetWindowThreadProcessId(hwnd, out owner);
            if (pid == owner && IsWindowVisible(hwnd) && !IsIconic(hwnd)) list.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static bool QtWindow(IntPtr handle, bool popup)
    {
        var name = new StringBuilder(160);
        if (GetClassName(handle, name, name.Capacity) <= 0) return false;
        var value = name.ToString();
        if (!value.StartsWith("Qt", StringComparison.Ordinal)) return false;
        return value.IndexOf(popup ? "QWindowTool" : "QWindowIcon", StringComparison.Ordinal) >= 0;
    }

    private static bool ValidMainWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !IsWindowVisible(handle) || IsIconic(handle) || !QtWindow(handle, false))
            return false;
        uint pid;
        if (GetWindowThreadProcessId(handle, out pid) == 0) return false;
        try
        {
            using (var process = Process.GetProcessById((int)pid))
                return String.Equals(process.ProcessName, "Weixin", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static Bitmap Capture(IntPtr handle)
    {
        NativeRect bounds;
        if (!GetClientRect(handle, out bounds) || bounds.Right <= 0 || bounds.Bottom <= 0)
            throw new InvalidOperationException("微信窗口当前不可见。");
        var bitmap = new Bitmap(bounds.Right, bounds.Bottom, PixelFormat.Format32bppRgb);
        try
        {
            using (var drawing = Graphics.FromImage(bitmap))
            {
                var dc = drawing.GetHdc();
                try
                {
                    const uint ClientAndCompositorContent = 3;
                    if (!PrintWindow(handle, dc, ClientAndCompositorContent))
                        throw new InvalidOperationException("无法读取微信窗口画面。");
                }
                finally { drawing.ReleaseHdc(dc); }
            }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static void Click(IntPtr window, uint owner, Point point, Size expectedSize)
    {
        uint currentOwner;
        NativeRect current;
        GetWindowThreadProcessId(window, out currentOwner);
        if (currentOwner != owner || !IsWindowVisible(window) || IsIconic(window)
            || !GetClientRect(window, out current) || current.Right != expectedSize.Width
            || current.Bottom != expectedSize.Height || point.X < 0 || point.Y < 0
            || point.X >= current.Right || point.Y >= current.Bottom)
            throw new InvalidOperationException("微信窗口布局有变化，请重试。");

        var position = new IntPtr((point.Y << 16) | (point.X & 0xffff));
        if (!PostMessage(window, MouseMove, IntPtr.Zero, position)
            || !PostMessage(window, LeftButtonDown, new IntPtr(1), position)
            || !PostMessage(window, LeftButtonUp, IntPtr.Zero, position))
            throw new InvalidOperationException("微信未接受界面操作。");
    }

    private static void CloseOwned(IntPtr window, uint pid, HashSet<IntPtr> original)
    {
        uint owner;
        if (window != IntPtr.Zero && original != null && !original.Contains(window)
            && GetWindowThreadProcessId(window, out owner) != 0 && owner == pid)
            PostMessage(window, Close, IntPtr.Zero, IntPtr.Zero);
    }

    internal static bool SyncFrame(IntPtr mainWindow, ThemeMode mode)
    {
        return mode != ThemeMode.Unknown && ValidMainWindow(mainWindow) && ApplyFrame(mainWindow, mode);
    }

    internal static bool ApplyFrame(IntPtr window, ThemeMode mode)
    {
        bool dark = mode == ThemeMode.Dark;
        uint immersive = dark ? 1u : 0u;
        uint border = dark ? 0x292929u : DefaultColor;
        uint caption = dark ? 0x1e1e1eu : DefaultColor;
        uint text = dark ? 0xeeeeeeu : DefaultColor;
        var immersiveResult = DwmSetWindowAttribute(window, 20, ref immersive, 4);
        var borderResult = DwmSetWindowAttribute(window, 34, ref border, 4);
        var captionResult = DwmSetWindowAttribute(window, 35, ref caption, 4);
        var textResult = DwmSetWindowAttribute(window, 36, ref text, 4);
        return immersiveResult >= 0 && borderResult >= 0 && captionResult >= 0 && textResult >= 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { internal int X, Y; }
    private delegate bool EnumWindowCallback(IntPtr hwnd, IntPtr arg);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowCallback callback, IntPtr arg);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int metric);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int size);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, uint attribute, ref uint value, int size);
}

