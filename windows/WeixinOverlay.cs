using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class WeixinOverlay
{
    [STAThread]
    private static void Main()
    {
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        bool ownsInstance;
        using (var instance = new Mutex(true, @"Local\Codex.WeixinOverlay", out ownsInstance))
        {
            if (!ownsInstance) return;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var overlay = new ToolbarOverlay())
                Application.Run(overlay);
        }
    }

    private sealed class ToolbarOverlay : ApplicationContext
    {
        private readonly System.Windows.Forms.Timer timer;
        private readonly OverlayButton left, right, theme;
        private readonly NotifyIcon tray;
        private readonly ToolTip tips;
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly WindowsFormsSynchronizationContext uiContext = new WindowsFormsSynchronizationContext();
        private readonly Native.WinEventCallback windowEvent;
        private readonly Native.MouseHookCallback menuMouseEvent;
        private ContextMenuStrip microphoneMenu;
        private MicrophoneTestDialog microphoneTest;
        private IntPtr menuMouseHook;
        private Target target;
        private bool changingTheme, interactiveMove, capturePending, exiting;
        private Rectangle lastBounds;
        private Size layoutSize;
        private uint lastDpi, layoutDpi;
        private int geometryVersion;
        private IntPtr locationHook, moveSizeHook;
        private WeixinTheme.ThemeMode themeMode;
        private IntPtr knownThemeWindow;
        private IntPtr frameWindow;
        private WeixinTheme.ThemeMode frameMode;
        private long nextCapture, nextSearch, settleAt;

        internal ToolbarOverlay()
        {
            left = new OverlayButton(ButtonKind.Arrow, "选择麦克风");
            right = new OverlayButton(ButtonKind.Arrow, "选择语音消息麦克风");
            theme = new OverlayButton(ButtonKind.Sun, "切换白天和夜间模式");
            left.Pressed += delegate { OpenMicrophoneMenu(left); };
            right.Pressed += delegate { OpenMicrophoneMenu(right); };
            theme.Pressed += delegate { ToggleTheme(); };
            tips = new ToolTip { InitialDelay = 550 };
            tips.SetToolTip(left, "选择麦克风");
            tips.SetToolTip(right, "选择语音消息麦克风");
            tips.SetToolTip(theme, "切换白天和夜间模式");

            var trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("退出微信浮层", null, delegate { ExitThread(); });
            tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "微信窗口助手",
                ContextMenuStrip = trayMenu, Visible = true };
            windowEvent = HandleWindowEvent;
            menuMouseEvent = HandleMenuMouse;
            timer = new System.Windows.Forms.Timer { Interval = 130 };
            timer.Tick += delegate { UpdateOverlay(); };
            timer.Start();
        }

        private void UpdateOverlay()
        {
            if (exiting || changingTheme) return;
            var now = elapsed.ElapsedMilliseconds;
            if ((target == null || !target.IsAlive) && now >= nextSearch)
            {
                nextSearch = now + 1000;
                Watch(Target.Find());
            }

            Rectangle bounds;
            if (!TryTrackWindow(now, out bounds))
            {
                if (timer.Interval != 130) timer.Interval = 130;
                return;
            }
            if (timer.Interval != 16) timer.Interval = 16;

            if (microphoneMenu == null && !interactiveMove && !capturePending &&
                now >= settleAt && now >= nextCapture)
                CaptureAnchors(target, bounds, lastDpi, now);
        }

        private void Watch(Target window)
        {
            StopWatching();
            target = window;
            interactiveMove = false;
            lastBounds = Rectangle.Empty;
            layoutSize = Size.Empty;
            layoutDpi = 0;
            nextCapture = 0;
            settleAt = 0;
            geometryVersion++;
            HideButtons();
            if (window == null) return;

            locationHook = Native.SetWinEventHook(Native.LocationChange, Native.LocationChange,
                IntPtr.Zero, windowEvent, (uint)window.ProcessId, 0, 0);
            moveSizeHook = Native.SetWinEventHook(Native.MoveSizeStart, Native.MoveSizeEnd,
                IntPtr.Zero, windowEvent, (uint)window.ProcessId, 0, 0);
        }

        private void StopWatching()
        {
            if (locationHook != IntPtr.Zero) Native.UnhookWinEvent(locationHook);
            if (moveSizeHook != IntPtr.Zero) Native.UnhookWinEvent(moveSizeHook);
            locationHook = moveSizeHook = IntPtr.Zero;
        }

        private void HandleWindowEvent(IntPtr hook, uint kind, IntPtr window,
            int objectId, int childId, uint threadId, uint eventTime)
        {
            if (exiting || changingTheme || target == null || target.Window != window ||
                (kind == Native.LocationChange && (objectId != 0 || childId != 0)))
                return;

            long now = elapsed.ElapsedMilliseconds;
            if (kind == Native.MoveSizeStart || kind == Native.MoveSizeEnd)
            {
                interactiveMove = kind == Native.MoveSizeStart;
                settleAt = now + 96;
                geometryVersion++;
            }

            Rectangle unused;
            TryTrackWindow(now, out unused);
        }

        private bool TryTrackWindow(long now, out Rectangle bounds)
        {
            if (target == null || !target.IsForeground || !target.TryBounds(out bounds))
            {
                bounds = Rectangle.Empty;
                if (!lastBounds.IsEmpty)
                {
                    lastBounds = Rectangle.Empty;
                    interactiveMove = false;
                    nextCapture = 0;
                    geometryVersion++;
                    HideButtons();
                }
                return false;
            }

            uint dpi = target.Dpi;
            if (bounds == lastBounds && dpi == lastDpi) return true;
            bool changed = !lastBounds.IsEmpty;
            lastBounds = bounds;
            lastDpi = dpi;
            geometryVersion++;
            if (microphoneMenu != null) microphoneMenu.Close(ToolStripDropDownCloseReason.AppFocusChange);
            if (changed)
            {
                settleAt = now + 96;
                nextCapture = settleAt;
            }

            if (bounds.Size == layoutSize && dpi == layoutDpi)
                MoveButtons(bounds);
            else
                HideButtons();

            return true;
        }

        private void MoveButtons(Rectangle bounds)
        {
            if (!left.Visible && !right.Visible && !theme.Visible) return;
            var batch = Native.BeginDeferWindowPos(3);
            if (batch != IntPtr.Zero &&
                left.QueuePosition(bounds.Location, ref batch) &&
                right.QueuePosition(bounds.Location, ref batch) &&
                theme.QueuePosition(bounds.Location, ref batch) &&
                Native.EndDeferWindowPos(batch))
                return;

            left.MoveTo(bounds.Location);
            right.MoveTo(bounds.Location);
            theme.MoveTo(bounds.Location);
        }

        private void CaptureAnchors(Target observed, Rectangle bounds, uint dpi, long now)
        {
            capturePending = true;
            nextCapture = now + 420;
            int version = geometryVersion;
            double scale = dpi / 144.0;
            ThreadPool.QueueUserWorkItem(delegate
            {
                WeixinAnchors hits = null;
                try
                {
                    if (observed.IsForeground)
                    using (var title = Capture(bounds, bounds.Right - Scale(380, scale), bounds.Top,
                        Scale(380, scale), Scale(62, scale)))
                    using (var composer = Capture(bounds, bounds.Left, bounds.Bottom - Scale(121, scale),
                        bounds.Width, Scale(121, scale)))
                    {
                        hits = WeixinAnchors.Find(title.Image, title.Offset, composer.Image, composer.Offset,
                            bounds.Size, scale);
                    }
                }
                catch (ExternalException) { }

                try { uiContext.Post(delegate { ApplyAnchors(observed, bounds, dpi, version, hits); }, null); }
                catch (InvalidOperationException) { }
            });
        }

        private void ApplyAnchors(Target observed, Rectangle bounds, uint dpi, int version, WeixinAnchors hits)
        {
            capturePending = false;
            Rectangle actual;
            if (exiting || changingTheme || interactiveMove || microphoneMenu != null || version != geometryVersion ||
                target != observed || !observed.IsForeground || !observed.TryBounds(out actual) ||
                actual != bounds || observed.Dpi != dpi)
                return;
            if (hits == null)
            {
                HideButtons();
                return;
            }

            if (hits.RightVoice.HasValue)
            {
                themeMode = hits.Dark ? WeixinTheme.ThemeMode.Dark : WeixinTheme.ThemeMode.Light;
                knownThemeWindow = observed.Window;
            }
            else if (hits.Pin.HasValue && knownThemeWindow != observed.Window)
            {
                themeMode = WeixinTheme.Detect(observed.Window);
                knownThemeWindow = observed.Window;
            }

            if (themeMode != WeixinTheme.ThemeMode.Unknown &&
                (frameWindow != observed.Window || frameMode != themeMode))
            {
                WeixinTheme.SyncFrame(observed.Window, themeMode);
                frameWindow = observed.Window;
                frameMode = themeMode;
            }

            layoutSize = bounds.Size;
            layoutDpi = dpi;
            double scale = dpi / 144.0;
            ShowButton(left, hits.LeftMic, hits.LeftSurface, bounds, observed, 25, 0, 24, 26, scale);
            ShowButton(right, hits.RightVoice, hits.RightSurface, bounds, observed, 23, 0, 18, 26, scale);
            theme.SetKind(themeMode == WeixinTheme.ThemeMode.Dark ? ButtonKind.Moon : ButtonKind.Sun);
            ShowButton(theme, hits.Pin, hits.TitleSurface, bounds, observed, -42, 0, 30, 29, scale);
        }

        private static Frame Capture(Rectangle owner, int x, int y, int width, int height)
        {
            var rect = Rectangle.Intersect(owner, new Rectangle(x, y, width, height));
            rect.Intersect(SystemInformation.VirtualScreen);
            if (rect.Width <= 0 || rect.Height <= 0) return new Frame(null, Point.Empty);
            var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format24bppRgb);
            try
            {
                using (var graphics = Graphics.FromImage(bitmap))
                    graphics.CopyFromScreen(rect.Location, Point.Empty, rect.Size, CopyPixelOperation.SourceCopy);
                return new Frame(bitmap, new Point(rect.Left - owner.Left, rect.Top - owner.Top));
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        private sealed class Frame : IDisposable
        {
            internal readonly Bitmap Image;
            internal readonly Point Offset;

            internal Frame(Bitmap image, Point offset) { Image = image; Offset = offset; }
            public void Dispose() { if (Image != null) Image.Dispose(); }
        }

        private static int Scale(int value, double scale) { return WeixinAnchors.Round(value * scale); }

        private static void ShowButton(OverlayButton button, Point? anchor, Color surface,
            Rectangle parent, Target target, int offsetX, int offsetY, int width, int height, double scale)
        {
            if (!anchor.HasValue || surface.IsEmpty)
            {
                button.Hide();
                return;
            }
            var center = new Point(parent.Left + anchor.Value.X + Scale(offsetX, scale),
                parent.Top + anchor.Value.Y + Scale(offsetY, scale));
            var over = Native.WindowFromPhysicalPoint(center);
            var root = over == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(over, 2);
            if (root != target.Window && (!button.Visible || root != button.Handle))
            {
                button.Hide();
                return;
            }
            int w = Math.Max(12, Scale(width, scale));
            int h = Math.Max(15, Scale(height, scale));
            var box = new Rectangle(center.X - w / 2, center.Y - h / 2, w, h);
            if (!parent.Contains(box))
            {
                button.Hide();
                return;
            }
            button.Place(target.Window, box, parent.Location, surface);
        }

        private void HideButtons()
        {
            left.Hide();
            right.Hide();
            theme.Hide();
        }

        private void OpenMicrophoneMenu(OverlayButton source)
        {
            if (target == null || !target.IsAlive || microphoneMenu != null) return;
            int pid = target.ProcessId;
            try
            {
                var devices = WeixinAudio.GetDevices();
                var selected = WeixinAudio.ReadSelection(pid);
                string current = selected[0];
                bool allRolesAgree = selected.All(id => String.Equals(id, current, StringComparison.OrdinalIgnoreCase));
                var menu = new ContextMenuStrip
                {
                    Renderer = new MicrophoneMenuRenderer(themeMode == WeixinTheme.ThemeMode.Dark),
                    AccessibleName = "微信麦克风设备",
                    ShowImageMargin = false,
                    ShowCheckMargin = true,
                    Font = new Font("Microsoft YaHei UI", 9F)
                };
                AddDevice(menu, "跟随 Windows 默认麦克风", null, allRolesAgree ? current : null,
                    allRolesAgree, pid);
                if (devices.Count > 0) menu.Items.Add(new ToolStripSeparator());
                foreach (var device in devices)
                    AddDevice(menu, device.Name, device.Id, current, allRolesAgree, pid);
                var test = new ToolStripMenuItem("试音当前麦克风…");
                test.Click += delegate
                {
                    var anchor = source.Bounds;
                    uiContext.Post(delegate { ShowMicrophoneTest(pid, anchor); }, null);
                };
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(test);
                menu.Closed += delegate
                {
                    StopMenuMouseHook();
                    microphoneMenu = null;
                    nextCapture = 0;
                    BeginDispose(menu);
                };
                microphoneMenu = menu;
                geometryVersion++;
                menu.Show(source, new Point(source.Width, source.Height / 2), ToolStripDropDownDirection.AboveLeft);
                if (ReferenceEquals(microphoneMenu, menu) && menu.Visible)
                    menuMouseHook = Native.SetWindowsHookEx(Native.LowLevelMouse, menuMouseEvent,
                        Native.GetModuleHandle(null), 0);
            }
            catch (Exception error)
            {
                StopMenuMouseHook();
                if (microphoneMenu != null) microphoneMenu.Dispose();
                microphoneMenu = null;
                Warn("无法读取微信的麦克风。 " + error.Message);
            }
        }

        private void ShowMicrophoneTest(int processId, Rectangle anchor)
        {
            if (exiting) return;
            if (microphoneTest != null)
            {
                microphoneTest.Activate();
                return;
            }

            var dialog = new MicrophoneTestDialog(processId, anchor, themeMode == WeixinTheme.ThemeMode.Dark);
            microphoneTest = dialog;
            dialog.FormClosed += delegate { microphoneTest = null; };
            dialog.Show();
        }

        private IntPtr HandleMenuMouse(int code, IntPtr message, IntPtr data)
        {
            long input = message.ToInt64();
            var menu = microphoneMenu;
            var owner = target;
            if (code == 0 && !exiting && menu != null && owner != null && data != IntPtr.Zero &&
                (input == Native.LeftButtonDown || input == Native.RightButtonDown))
            {
                // MSLLHOOKSTRUCT starts with the click's screen-space POINT.
                var point = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, sizeof(int)));
                if (!menu.Bounds.Contains(point))
                {
                    try
                    {
                        uiContext.Post(delegate
                        {
                            if (exiting || !ReferenceEquals(microphoneMenu, menu) || !menu.Visible ||
                                target != owner || !owner.IsAlive) return;
                            var window = Native.WindowFromPhysicalPoint(point);
                            if (window != IntPtr.Zero && Native.GetAncestor(window, 2) == owner.Window)
                                menu.Close(ToolStripDropDownCloseReason.AppClicked);
                        }, null);
                    }
                    catch (InvalidOperationException) { }
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        private void StopMenuMouseHook()
        {
            if (menuMouseHook == IntPtr.Zero) return;
            Native.UnhookWindowsHookEx(menuMouseHook);
            menuMouseHook = IntPtr.Zero;
        }

        private void BeginDispose(ContextMenuStrip menu)
        {
            if (left.IsHandleCreated && !left.IsDisposed)
                left.BeginInvoke((Action)delegate { menu.Dispose(); });
            else menu.Dispose();
        }

        private void AddDevice(ContextMenuStrip menu, string name, string endpoint, string current,
            bool allRolesAgree, int pid)
        {
            var item = new ToolStripMenuItem(name)
            {
                Checked = allRolesAgree && String.Equals(current, endpoint, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += delegate
            {
                try
                {
                    if (target == null || !target.IsAlive || target.ProcessId != pid)
                        throw new InvalidOperationException("微信窗口已更换，请重新选择。");
                    WeixinAudio.Apply(pid, endpoint);
                    tips.SetToolTip(left, "麦克风  " + name);
                    tips.SetToolTip(right, "麦克风  " + name);
                }
                catch (Exception error) { Warn("无法更换麦克风。 " + error.Message); }
            };
            menu.Items.Add(item);
        }

        private void ToggleTheme()
        {
            if (changingTheme || target == null || !target.IsForeground) return;
            var window = target.Window;
            changingTheme = true;
            geometryVersion++;
            HideButtons();
            var worker = new Thread(delegate()
            {
                try
                {
                    var result = WeixinTheme.Toggle(window);
                    CompleteTheme(delegate
                    {
                        if (!result.Success) Warn(result.Message);
                        else themeMode = result.Mode;
                    });
                }
                catch (Exception error) { CompleteTheme(delegate { Warn(error.Message); }); }
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }

        private void CompleteTheme(Action report)
        {
            if (theme.IsDisposed || !theme.IsHandleCreated) return;
            try
            {
                theme.BeginInvoke((Action)delegate
                {
                    if (theme.IsDisposed) return;
                    changingTheme = false;
                    report();
                    nextCapture = 0;
                    knownThemeWindow = IntPtr.Zero;
                    UpdateOverlay();
                });
            }
            catch (InvalidOperationException) { }
        }

        private void Warn(string message)
        {
            tray.ShowBalloonTip(5000, "微信窗口助手", message, ToolTipIcon.Warning);
        }

        protected override void ExitThreadCore()
        {
            exiting = true;
            StopWatching();
            StopMenuMouseHook();
            timer.Stop();
            if (microphoneTest != null) microphoneTest.Dispose();
            microphoneTest = null;
            tray.Visible = false;
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopWatching();
                StopMenuMouseHook();
                timer.Dispose();
                if (microphoneTest != null) microphoneTest.Dispose();
                uiContext.Dispose();
                if (microphoneMenu != null) microphoneMenu.Dispose();
                var trayMenu = tray.ContextMenuStrip;
                tray.Dispose();
                trayMenu.Dispose();
                tips.Dispose();
                left.Dispose();
                right.Dispose();
                theme.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class MicrophoneTestDialog : Form
    {
        private readonly int processId;
        private readonly Rectangle anchor;
        private readonly bool dark;
        private readonly Label device;
        private readonly Label status;
        private readonly ProgressBar meter;
        private CancellationTokenSource testCancellation;

        internal MicrophoneTestDialog(int processId, Rectangle anchor, bool dark)
        {
            this.processId = processId;
            this.anchor = anchor;
            this.dark = dark && !SystemInformation.HighContrast;
            Text = "麦克风试音";
            StartPosition = FormStartPosition.Manual;
            Location = anchor.Location;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(370, 165);
            if (this.dark)
            {
                BackColor = Color.FromArgb(35, 38, 36);
                ForeColor = Color.FromArgb(227, 236, 229);
            }

            device = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, Text = "正在确定试音设备…" };
            status = new Label { Dock = DockStyle.Fill, Text = "正在准备试音…" };
            meter = new ProgressBar { Dock = DockStyle.Fill, Maximum = 100, AccessibleName = "麦克风输入电平" };
            var close = new Button { Text = "关闭", AutoSize = true, Anchor = AnchorStyles.Right };
            if (this.dark)
            {
                close.FlatStyle = FlatStyle.Flat;
                close.BackColor = Color.FromArgb(52, 64, 57);
            }
            close.Click += delegate { Close(); };
            CancelButton = close;

            var body = new TableLayoutPanel { ColumnCount = 1, RowCount = 4, Dock = DockStyle.Fill,
                Padding = new Padding(14, 12, 14, 10) };
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            body.Controls.Add(device, 0, 0);
            body.Controls.Add(status, 0, 1);
            body.Controls.Add(meter, 0, 2);
            body.Controls.Add(close, 0, 3);
            Controls.Add(body);
            Shown += RunTest;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            var area = Screen.FromRectangle(anchor).WorkingArea;
            Location = new Point(
                Math.Max(area.Left, Math.Min(anchor.Right - Width, area.Right - Width)),
                Math.Max(area.Top, Math.Min(anchor.Top - Height - 8, area.Bottom - Height)));
            if (dark) WeixinTheme.ApplyFrame(Handle, WeixinTheme.ThemeMode.Dark);
        }

        private async void RunTest(object sender, EventArgs args)
        {
            var cancellation = new CancellationTokenSource();
            testCancellation = cancellation;
            var token = cancellation.Token;
            float peak = 0;
            IProgress<string> showDevice = new Progress<string>(name =>
            {
                if (IsDisposed || token.IsCancellationRequested || testCancellation == null) return;
                device.Text = "试音设备  " + name;
            });
            IProgress<float> showLevel = new Progress<float>(level =>
            {
                if (!IsDisposed && !token.IsCancellationRequested && testCancellation != null)
                {
                    meter.Value = LevelPercent(level);
                    status.Text = "试音中，请说句话。";
                }
            });
            try
            {
                await Task.Run(() => WeixinAudio.TestMicrophone(processId, token, showDevice.Report, level =>
                {
                    peak = Math.Max(peak, level);
                    showLevel.Report(level);
                }), token);
                if (IsDisposed || token.IsCancellationRequested) return;
                meter.Value = LevelPercent(peak);
                status.Text = meter.Value > 0 ? "检测到输入，峰值 " + meter.Value + "%。" :
                    "未检测到明显输入，请检查静音或选择其他设备。";
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!IsDisposed && !token.IsCancellationRequested)
                {
                    if (device.Text == "正在确定试音设备…") device.Text = "无法开始试音";
                    status.Text = error.Message;
                    meter.Value = 0;
                }
            }
            finally
            {
                testCancellation = null;
                cancellation.Dispose();
                if (!IsDisposed && token.IsCancellationRequested) Close();
            }
        }

        private static int LevelPercent(float level)
        {
            return (int)Math.Round(Math.Max(0, Math.Min(1, level)) * 100);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (!e.Cancel && testCancellation != null && e.CloseReason == CloseReason.UserClosing)
            {
                testCancellation.Cancel();
                status.Text = "正在结束试音…";
                e.Cancel = true;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && testCancellation != null) testCancellation.Cancel();
            base.Dispose(disposing);
        }
    }

    private enum ButtonKind { Arrow, Sun, Moon }

    private sealed class OverlayButton : Form
    {
        private Color surface, ink;
        private ButtonKind kind;
        private bool hover;
        private bool pressedInside;
        private IntPtr owner;
        private Point offset;

        internal OverlayButton(ButtonKind kind, string title)
        {
            this.kind = kind;
            Text = title;
            AccessibleName = title;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000080;
                return parameters;
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x21)
            {
                message.Result = new IntPtr(3);
                return;
            }
            base.WndProc(ref message);
        }

        internal void SetKind(ButtonKind value)
        {
            if (kind == value) return;
            kind = value;
            Invalidate();
        }

        internal void Place(IntPtr parent, Rectangle box, Point parentOrigin, Color background)
        {
            if (owner != parent)
            {
                Native.SetWindowLongPtr(Handle, -8, parent);
                owner = parent;
            }
            if (surface != background)
            {
                surface = background;
                ink = Color.FromArgb(surface.R + surface.G + surface.B > 420 ? 54 : 225,
                    surface.R + surface.G + surface.B > 420 ? 62 : 230,
                    surface.R + surface.G + surface.B > 420 ? 57 : 225);
                Invalidate();
            }
            offset = new Point(box.X - parentOrigin.X, box.Y - parentOrigin.Y);
            if (Bounds != box) Bounds = box;
            if (!Visible) Show();
        }

        internal bool QueuePosition(Point windowOrigin, ref IntPtr batch)
        {
            if (!Visible) return true;
            batch = Native.DeferWindowPos(batch, Handle, IntPtr.Zero,
                windowOrigin.X + offset.X, windowOrigin.Y + offset.Y, 0, 0, Native.TranslateFlags);
            return batch != IntPtr.Zero;
        }

        internal void MoveTo(Point windowOrigin)
        {
            if (Visible)
                Native.SetWindowPos(Handle, IntPtr.Zero, windowOrigin.X + offset.X, windowOrigin.Y + offset.Y,
                    0, 0, Native.TranslateFlags);
        }

        internal event EventHandler Pressed;

        protected override void OnMouseDown(MouseEventArgs e)
        {
            pressedInside = e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location);
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            bool raise = pressedInside && e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location);
            pressedInside = false;
            base.OnMouseUp(e);
            var handler = Pressed;
            if (raise && handler != null) handler(this, EventArgs.Empty);
        }

        protected override void OnMouseEnter(EventArgs e)
        { hover = true; Invalidate(); base.OnMouseEnter(e); }

        protected override void OnMouseLeave(EventArgs e)
        { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(surface);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = Math.Min(Height / 26F, Width / 18F);
            var center = new PointF(Width / 2F, Height / 2F);
            if (hover)
            {
                Color accent = surface.R + surface.G + surface.B > 420
                    ? Color.FromArgb(205, 234, 218) : Color.FromArgb(53, 83, 68);
                using (var brush = new SolidBrush(accent))
                    e.Graphics.FillEllipse(brush, 0, (Height - Width) / 2F, Width, Width);
            }
            using (var pen = new Pen(ink, Math.Max(1F, 1.75F * scale)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                if (kind == ButtonKind.Arrow)
                {
                    e.Graphics.DrawLines(pen, new[] { new PointF(center.X - 4 * scale, center.Y - 2 * scale),
                        new PointF(center.X, center.Y + 2 * scale), new PointF(center.X + 4 * scale, center.Y - 2 * scale) });
                }
                else if (kind == ButtonKind.Sun)
                {
                    float radius = 4.4F * scale;
                    e.Graphics.DrawEllipse(pen, center.X - radius, center.Y - radius, 2 * radius, 2 * radius);
                    for (int i = 0; i < 8; i++)
                    {
                        double angle = i * Math.PI / 4;
                        float dx = (float)Math.Cos(angle) * scale, dy = (float)Math.Sin(angle) * scale;
                        e.Graphics.DrawLine(pen, center.X + dx * 7, center.Y + dy * 7,
                            center.X + dx * 9, center.Y + dy * 9);
                    }
                }
                else
                {
                    float radius = 8 * scale;
                    var moon = new RectangleF(center.X - radius, center.Y - radius, 2 * radius, 2 * radius);
                    e.Graphics.DrawArc(pen, moon, 40, 238);
                    using (var path = new GraphicsPath())
                    {
                        path.AddBezier(new PointF(center.X + 1.1F * scale, center.Y - 7.9F * scale),
                            new PointF(center.X - 4.3F * scale, center.Y - 0.8F * scale),
                            new PointF(center.X - 0.4F * scale, center.Y + 8.1F * scale),
                            new PointF(center.X + 6.1F * scale, center.Y + 5.1F * scale));
                        e.Graphics.DrawPath(pen, path);
                    }
                }
            }
        }
    }

    private sealed class MenuPalette : ProfessionalColorTable
    {
        private readonly bool dark;
        internal MenuPalette(bool dark) { this.dark = dark; UseSystemColors = false; }
        private Color Background { get { return dark ? Color.FromArgb(35, 38, 36) : Color.FromArgb(250, 252, 250); } }
        private Color Line { get { return dark ? Color.FromArgb(76, 84, 79) : Color.FromArgb(210, 222, 214); } }
        private Color Selected { get { return dark ? Color.FromArgb(52, 80, 66) : Color.FromArgb(224, 242, 231); } }
        public override Color ToolStripDropDownBackground { get { return Background; } }
        public override Color ImageMarginGradientBegin { get { return Background; } }
        public override Color ImageMarginGradientMiddle { get { return Background; } }
        public override Color ImageMarginGradientEnd { get { return Background; } }
        public override Color MenuItemSelected { get { return Selected; } }
        public override Color MenuBorder { get { return Line; } }
        public override Color MenuItemBorder { get { return Selected; } }
        public override Color SeparatorDark { get { return Line; } }
        public override Color SeparatorLight { get { return Background; } }
        public override Color CheckBackground { get { return Selected; } }
        public override Color CheckSelectedBackground { get { return Selected; } }
    }

    private sealed class MicrophoneMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly Color foreground;
        internal MicrophoneMenuRenderer(bool dark) : base(new MenuPalette(dark))
        {
            foreground = dark ? Color.FromArgb(227, 236, 229) : Color.FromArgb(30, 50, 38);
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = foreground;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            if (r.Width < 4 || r.Height < 4) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(foreground, Math.Max(1.5F, r.Width / 9F)))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                e.Graphics.DrawLines(pen, new[] { new PointF(r.Left + r.Width * 0.28F, r.Top + r.Height * 0.51F),
                    new PointF(r.Left + r.Width * 0.44F, r.Top + r.Height * 0.67F),
                    new PointF(r.Left + r.Width * 0.75F, r.Top + r.Height * 0.32F) });
            }
        }
    }

    private sealed class Target
    {
        internal readonly IntPtr Window;
        internal readonly int ProcessId;
        private Target(IntPtr window, int pid) { Window = window; ProcessId = pid; }
        internal bool IsAlive
        {
            get
            {
                int pid;
                return Native.IsWindow(Window) && Native.GetWindowThreadProcessId(Window, out pid) != 0 && pid == ProcessId;
            }
        }
        internal bool IsForeground { get { return IsAlive && Native.GetForegroundWindow() == Window; } }
        internal uint Dpi { get { var value = Native.GetDpiForWindow(Window); return value == 0 ? 144u : value; } }

        internal bool TryBounds(out Rectangle bounds)
        {
            Native.Rect rect;
            if (IsAlive && Native.IsWindowVisible(Window) && !Native.IsIconic(Window) && Native.GetWindowRect(Window, out rect))
            {
                bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                return bounds.Width > 0 && bounds.Height > 0 && bounds.Width < 12000 && bounds.Height < 9000;
            }
            bounds = Rectangle.Empty;
            return false;
        }

        internal static Target Find()
        {
            var candidates = new System.Collections.Generic.HashSet<int>();
            foreach (var process in Process.GetProcessesByName("Weixin"))
            using (process)
            {
                try
                {
                    if (String.Equals(process.MainModule.FileVersionInfo.CompanyName,
                        "Tencent", StringComparison.OrdinalIgnoreCase))
                        candidates.Add(process.Id);
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            Target match = null;
            var focused = Native.GetForegroundWindow();
            Native.EnumWindows(delegate(IntPtr window, IntPtr state)
            {
                if (!Native.IsWindowVisible(window) || Native.GetWindow(window, 4) != IntPtr.Zero) return true;
                int pid;
                Native.GetWindowThreadProcessId(window, out pid);
                if (!candidates.Contains(pid)) return true;
                var title = new System.Text.StringBuilder(24);
                Native.GetWindowText(window, title, title.Capacity);
                var name = title.ToString();
                if (name != "微信" && name != "Weixin" && name != "WeChat") return true;
                if (match == null || window == focused) match = new Target(window, pid);
                return window != focused;
            }, IntPtr.Zero);
            return match;
        }
    }

    private static class Native
    {
        internal const uint MoveSizeStart = 0x000a, MoveSizeEnd = 0x000b, LocationChange = 0x800b;
        internal const uint TranslateFlags = 0x0001 | 0x0004 | 0x0010 | 0x0200;
        internal const int LowLevelMouse = 14, LeftButtonDown = 0x0201, RightButtonDown = 0x0204;

        internal delegate IntPtr MouseHookCallback(int code, IntPtr message, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr SetWindowsHookEx(int type, MouseHookCallback callback, IntPtr module, uint threadId);
        [DllImport("user32.dll")]
        internal static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")]
        internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr GetModuleHandle(string module);

        internal delegate void WinEventCallback(IntPtr hook, uint kind, IntPtr window, int objectId,
            int childId, uint threadId, uint eventTime);

        [DllImport("user32.dll")]
        internal static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module,
            WinEventCallback callback, uint processId, uint threadId, uint flags);
        [DllImport("user32.dll")]
        internal static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")]
        internal static extern IntPtr BeginDeferWindowPos(int count);
        [DllImport("user32.dll")]
        internal static extern IntPtr DeferWindowPos(IntPtr batch, IntPtr window, IntPtr insertAfter,
            int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")]
        internal static extern bool EndDeferWindowPos(IntPtr batch);
        [DllImport("user32.dll")]
        internal static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y,
            int width, int height, uint flags);

        internal delegate bool WindowVisitor(IntPtr window, IntPtr state);

        [DllImport("user32.dll")]
        internal static extern bool EnumWindows(WindowVisitor visitor, IntPtr state);
        [DllImport("user32.dll")]
        internal static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int GetWindowText(IntPtr window, System.Text.StringBuilder caption, int capacity);

        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect { internal int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        internal static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")]
        internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        internal static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")]
        internal static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")]
        internal static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")]
        internal static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")]
        internal static extern bool GetWindowRect(IntPtr window, out Rect rectangle);
        [DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
        [DllImport("user32.dll")]
        internal static extern IntPtr WindowFromPhysicalPoint(Point point);
        [DllImport("user32.dll")]
        internal static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        internal static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
    }
}






