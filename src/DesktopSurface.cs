using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FarmDesk
{
    internal sealed class DesktopSurface
    {
        private const uint MouseDown = 0x0002, MouseUp = 0x0004, MouseWheel = 0x0800;
        private const uint KeyUp = 0x0002;
        public const int FrameWidth = 960, FrameHeight = 540;
        private readonly IntPtr handle;
        private readonly IntPtr manager;
        private readonly int processId;
        private IntPtr renderWindow;
        private FarmCalibration viewportProfile;
        private VisualRegion gameViewport;
        private Size viewportClientSize;

        public DesktopSurface(PlayerInstance player, IntPtr manager = default(IntPtr))
        {
            if (player == null || player.Handle == IntPtr.Zero) throw new CycleStop("Окно Android ещё не готово.");
            handle = player.Handle;
            processId = player.ProcessId;
            this.manager = manager;
        }

        public async Task ActivateAsync(CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            ValidateHandle();
            IntPtr root = RootOf(handle);
            if (IsIconic(root)) ShowWindow(root, 9);
            SetForegroundWindow(root);
            for (int attempt = 0; attempt < 8; attempt++)
            {
                if (IsForeground()) return;
                await Task.Delay(110, stop).ConfigureAwait(false);
            }
            throw new CycleStop("Выведи окно этого экземпляра BlueStacks на передний план.");
        }

        public Bitmap CaptureClient()
        {
            Rectangle client = ForegroundClient();
            return CopyScreen(client);
        }

        internal VisualRegion DetectGameViewport(FarmCalibration profile)
        {
            Rectangle bounds = ForegroundClient();
            Rectangle? rendered = RenderBounds(bounds);
            if (rendered.HasValue)
            {
                Rectangle area = rendered.Value;
                area.Offset(-bounds.Left, -bounds.Top);
                return RememberViewport(profile, VisualRegion.FromRectangle(area, bounds.Width, bounds.Height), bounds.Size);
            }
            VisualRegion found;
            VisualRegion previous = gameViewport ?? profile.Viewport;
            if (previous != null)
            {
                Rectangle preferred = previous.ToRectangle(bounds.Width, bounds.Height);
                if (IsGameRectangle(preferred))
                {
                    preferred.Offset(bounds.Location);
                    using (Bitmap frame = CaptureRegion(preferred))
                        if (GameMarkers(profile).Any(marker => ScreenVision.Matches(frame, marker, 17)))
                            return RememberViewport(profile, previous, bounds.Size);
                }
            }
            using (Bitmap client = CopyScreen(bounds))
                found = FindGameViewport(client, GameMarkers(profile));
            return found == null ? null : RememberViewport(profile, found, bounds.Size);
        }

        private Rectangle? RenderBounds(Rectangle client)
        {
            Rectangle area;
            if (TryRenderBounds(renderWindow, client, out area)) return area;
            renderWindow = FindRenderer(handle, processId);
            return TryRenderBounds(renderWindow, client, out area) ? area : (Rectangle?)null;
        }

        internal static IntPtr FindRenderer(IntPtr player, int ownerProcess)
        {
            IntPtr renderer = IntPtr.Zero;
            var name = new StringBuilder(128);
            EnumChildWindows(player, delegate(IntPtr window, IntPtr unused)
            {
                uint owner;
                GetWindowThreadProcessId(window, out owner);
                if (owner != ownerProcess || !IsWindowVisible(window)) return true;
                name.Clear();
                GetClassName(window, name, name.Capacity);
                if (name.ToString() != "BlueStacksApp") return true;
                renderer = window;
                return false;
            }, IntPtr.Zero);
            return renderer;
        }

        private bool TryRenderBounds(IntPtr window, Rectangle client, out Rectangle area)
        {
            area = Rectangle.Empty;
            if (window == IntPtr.Zero || !IsWindowVisible(window) || !IsChild(handle, window)) return false;
            uint owner;
            GetWindowThreadProcessId(window, out owner);
            NativeRect bounds;
            NativePoint origin = new NativePoint();
            if (owner != processId || !GetClientRect(window, out bounds) || !ClientToScreen(window, ref origin))
                return false;
            area = new Rectangle(origin.X, origin.Y, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
            return client.Contains(area) && IsGameRectangle(area);
        }

        private static VisualMarker[] GameMarkers(FarmCalibration profile)
        {
            return new[] { "farm", "farmEnvelope", "shop", "listing", "full", "newspaper" }
                .Where(profile.Markers.ContainsKey).Select(key => profile.Markers[key])
                .Where(marker => marker != null && marker.Region != null && marker.Rgb != null && marker.Rgb.Length == 64)
                .ToArray();
        }

        private VisualRegion RememberViewport(FarmCalibration profile, VisualRegion viewport, Size clientSize)
        {
            viewportProfile = profile;
            gameViewport = viewport;
            viewportClientSize = clientSize;
            return viewport;
        }

        private static bool IsGameRectangle(Rectangle rectangle)
        {
            return rectangle.Width >= 240 && rectangle.Height >= 150 &&
                Math.Abs(rectangle.Width / (double)rectangle.Height - 16.0 / 9) < 0.045;
        }

        internal static VisualRegion FindGameViewport(Bitmap client, VisualMarker[] markers)
        {
            if (markers.Length == 0) return null;
            int top = -1, bottom = -1;
            for (int y = 0; y < client.Height; y++)
            {
                int colorful = 0;
                for (int column = 0; column < 20; column++)
                {
                    Color pixel = client.GetPixel(client.Width * (28 + column * 2) / 100, y);
                    int highest = Math.Max(pixel.R, Math.Max(pixel.G, pixel.B));
                    int lowest = Math.Min(pixel.R, Math.Min(pixel.G, pixel.B));
                    if (highest >= 70 && highest - lowest > 32) colorful++;
                }
                if (colorful < 11) continue;
                if (top < 0) top = y;
                bottom = y + 1;
            }
            if (top < 0 || bottom - top < 150) return null;

            double best = 14;
            VisualRegion viewport = null;
            byte[] pixels = ScreenVision.CopyPixels(client);
            var clientBounds = new Rectangle(Point.Empty, client.Size);
            Rectangle[] references = markers.Select(marker => marker.Region.ToRectangle(FrameWidth, FrameHeight)).ToArray();
            for (int y = Math.Max(0, top - 5); y <= top + 5; y++)
                for (int end = bottom - 5; end <= Math.Min(client.Height, bottom + 5); end++)
                {
                    int height = end - y;
                    int width = (int)Math.Round(height * 16.0 / 9);
                    if (!IsGameRectangle(new Rectangle(0, 0, width, height))) continue;
                    double edgePenalty = (Math.Abs(y - top) + Math.Abs(end - bottom)) * 0.5;
                    if (edgePenalty >= best) continue;
                    for (int index = 0; index < markers.Length; index++)
                    {
                        Rectangle reference = references[index];
                        var icon = new Rectangle((int)Math.Round(reference.X * width / (double)FrameWidth),
                            y + (int)Math.Round(reference.Y * height / (double)FrameHeight),
                            Math.Max(1, (int)Math.Round(reference.Width * width / (double)FrameWidth)),
                            Math.Max(1, (int)Math.Round(reference.Height * height / (double)FrameHeight)));
                        var search = new ScreenVision.PixelSearch(pixels, client.Width * 3, markers[index], icon.Size);
                        int firstX = icon.X;
                        for (int x = 0; x <= client.Width - width; x++)
                        {
                            icon.X = firstX + x;
                            if (!clientBounds.Contains(icon)) continue;
                            double score = search.Distance(icon, best - edgePenalty) + edgePenalty;
                            if (score >= best) continue;
                            best = score;
                            viewport = VisualRegion.FromRectangle(new Rectangle(x, y, width, height), client.Width, client.Height);
                        }
                    }
                }
            return viewport;
        }

        public Bitmap Capture(VisualRegion crop)
        {
            return CaptureRegion(View(crop));
        }

        private Bitmap CaptureRegion(Rectangle viewport)
        {
            using (Bitmap original = CopyScreen(viewport))
            {
                var output = new Bitmap(FrameWidth, FrameHeight, PixelFormat.Format24bppRgb);
                using (Graphics graphics = Graphics.FromImage(output))
                {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    graphics.DrawImage(original, new Rectangle(0, 0, FrameWidth, FrameHeight));
                }
                return output;
            }
        }

        public async Task TapAsync(VisualRegion crop, Point point, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            Rectangle viewport = View(crop);
            MoveVerified(viewport, Map(viewport, point));
            SendButton(MouseDown);
            try { await Task.Delay(75, stop).ConfigureAwait(false); }
            finally { SendButton(MouseUp); }
        }

        internal void MovePointer(VisualRegion crop, Point point)
        {
            Rectangle viewport = View(crop);
            MoveVerified(viewport, Map(viewport, point));
        }

        internal async Task ZoomOutAsync(VisualRegion viewport, ZoomControl control, int steps, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            var center = new Point(FrameWidth / 2, FrameHeight / 2);
            MovePointer(viewport, center);
            await RequireKeyboardFocus(stop).ConfigureAwait(false);
            if (control == ZoomControl.DownArrow)
            {
                const uint extended = 0x0001;
                SendKey(0x28, extended);
                try { await Task.Delay(350 * steps, stop).ConfigureAwait(false); }
                finally { SendKey(0x28, extended | KeyUp); }
                await Task.Delay(470, stop).ConfigureAwait(false);
                return;
            }

            SendKey(0x11, 0);
            try
            {
                await Task.Delay(45, stop).ConfigureAwait(false);
                for (int step = 0; step < steps; step++)
                {
                    VerifyPoint(Map(View(viewport), center));
                    Send(new Input
                    {
                        Kind = 0,
                        Data = new InputData { Mouse = new MouseInput { Flags = MouseWheel, Data = unchecked((uint)-120) } }
                    });
                    await Task.Delay(180, stop).ConfigureAwait(false);
                }
            }
            finally { SendKey(0x11, KeyUp); }
            await Task.Delay(470, stop).ConfigureAwait(false);
        }

        private async Task RequireKeyboardFocus(CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            ValidateHandle();
            IntPtr target = RootOf(handle);
            if (RootOf(GetForegroundWindow()) == target) return;
            SetForegroundWindow(target);
            await Task.Delay(110, stop).ConfigureAwait(false);
            if (RootOf(GetForegroundWindow()) != target) throw new CycleStop("BlueStacks не получил фокус для отдаления камеры.");
        }

        internal async Task ToggleGameControlsAsync(CancellationToken stop)
        {
            await RequireKeyboardFocus(stop).ConfigureAwait(false);
            SendKey(0x11, 0);
            try
            {
                SendKey(0x10, 0);
                try
                {
                    SendKey(0x79, 0);
                    try { await Task.Delay(80, stop).ConfigureAwait(false); }
                    finally { SendKey(0x79, KeyUp); }
                }
                finally { SendKey(0x10, KeyUp); }
            }
            finally { SendKey(0x11, KeyUp); }
        }

        public async Task DragAsync(VisualRegion crop, Point[] route, CancellationToken stop)
        {
            if (route.Length < 2) throw new ArgumentException("Жест требует начальной и конечной точек.");
            stop.ThrowIfCancellationRequested();
            Rectangle viewport = View(crop);
            Point start = Map(viewport, route[0]);
            MoveVerified(viewport, start);
            SendButton(MouseDown);
            try
            {
                await Task.Delay(130, stop).ConfigureAwait(false);
                for (int index = 1; index < route.Length; index++)
                {
                    Point from = Map(viewport, route[index - 1]);
                    Point to = Map(viewport, route[index]);
                    int steps = Math.Max(5, Math.Min(36, (int)(Distance(from, to) / 12)));
                    for (int step = 1; step <= steps; step++)
                    {
                        stop.ThrowIfCancellationRequested();
                        if (View(crop) != viewport) throw new CycleStop("Окно переместилось во время жеста.");
                        var next = new Point(from.X + (to.X - from.X) * step / steps, from.Y + (to.Y - from.Y) * step / steps);
                        MoveVerified(viewport, next);
                        await Task.Delay(17, stop).ConfigureAwait(false);
                    }
                    await Task.Delay(26, stop).ConfigureAwait(false);
                }
            }
            finally { SendButton(MouseUp); }
        }

        private Bitmap CopyScreen(Rectangle area)
        {
            if (area.Width < 240 || area.Height < 150)
                throw new CycleStop("Слишком малая видимая область Android.");
            Point[] checkPoints =
            {
                new Point(area.Left + 5, area.Top + 5),
                new Point(area.Right - 5, area.Top + 5),
                new Point(area.Left + 5, area.Bottom - 5),
                new Point(area.Right - 5, area.Bottom - 5),
                new Point(area.Left + area.Width / 2, area.Top + area.Height / 2)
            };
            foreach (Point point in checkPoints) VerifyPoint(point);
            var bitmap = new Bitmap(area.Width, area.Height, PixelFormat.Format24bppRgb);
            try
            {
                using (Graphics graphics = Graphics.FromImage(bitmap))
                    graphics.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
                if (!IsForeground()) throw new CycleStop("Фокус ушёл из BlueStacks во время захвата.");
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        private Rectangle View(VisualRegion crop)
        {
            Rectangle client = ForegroundClient();
            if (viewportProfile != null)
            {
                Rectangle native;
                if (TryRenderBounds(renderWindow, client, out native)) return native;
                if (client.Size != viewportClientSize)
                {
                    if (DetectGameViewport(viewportProfile) == null)
                        throw new CycleStop("Размер окна изменился. Игровая область пока не распознана.");
                    client = ForegroundClient();
                    if (client.Size != viewportClientSize)
                        throw new CycleStop("Дождись окончания изменения размера окна BlueStacks.");
                }
                crop = gameViewport;
            }
            Rectangle view = crop.ToRectangle(client.Width, client.Height);
            view.Offset(client.Location);
            return view;
        }

        private Rectangle ForegroundClient()
        {
            if (!IsForeground()) throw new CycleStop("Окно Android потеряло фокус.");
            return ClientBounds();
        }

        internal Rectangle ClientBounds()
        {
            ValidateHandle();
            NativeRect bounds;
            NativePoint origin = new NativePoint();
            if (!GetClientRect(handle, out bounds) || !ClientToScreen(handle, ref origin))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Границы окна Android недоступны.");
            return new Rectangle(origin.X, origin.Y, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
        }

        private void ValidateHandle()
        {
            uint owner;
            GetWindowThreadProcessId(handle, out owner);
            if (owner != processId || !IsWindowVisible(handle)) throw new CycleStop("Окно выбранного экземпляра закрылось.");
        }

        internal bool IsForeground()
        {
            IntPtr root = RootOf(handle);
            IntPtr active = RootOf(GetForegroundWindow());
            return root != IntPtr.Zero && (active == root ||
                (manager != IntPtr.Zero && active == manager && GetWindow(handle, 4) == manager));
        }
        private static IntPtr RootOf(IntPtr window) { return GetAncestor(window, 2); }

        private void MoveVerified(Rectangle area, Point point)
        {
            if (!area.Contains(point)) throw new CycleStop("Точка ввода вышла из области Android.");
            VerifyPoint(point);
            if (!SetCursorPos(point.X, point.Y)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Не удалось переместить указатель.");
        }

        private void VerifyPoint(Point point)
        {
            IntPtr hit = WindowFromPoint(new NativePoint { X = point.X, Y = point.Y });
            if (!IsForeground() || (hit != handle && !IsChild(handle, hit)))
                throw new CycleStop("Область Android перекрыта или окно потеряло фокус.");
        }

        private static Point Map(Rectangle area, Point point)
        {
            if (point.X < 0 || point.X >= FrameWidth || point.Y < 0 || point.Y >= FrameHeight)
                throw new CycleStop("Калибровка содержит точку за границей Android.");
            return new Point(area.Left + point.X * area.Width / FrameWidth, area.Top + point.Y * area.Height / FrameHeight);
        }

        private static double Distance(Point first, Point last)
        {
            return Math.Sqrt(Math.Pow(last.X - first.X, 2) + Math.Pow(last.Y - first.Y, 2));
        }

        private static void SendButton(uint flags)
        {
            Send(new Input { Kind = 0, Data = new InputData { Mouse = new MouseInput { Flags = flags } } });
        }

        private static void SendKey(ushort key, uint flags)
        {
            Send(new Input { Kind = 1, Data = new InputData { Keyboard = new KeyboardInput { Key = key, Flags = flags } } });
        }

        private static void Send(Input input)
        {
            if (SendInput(1, new[] { input }, Marshal.SizeOf(typeof(Input))) != 1)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows не приняла ввод BlueStacks.");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }

        private delegate bool WindowVisitor(IntPtr window, IntPtr state);

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputData
        {
            [FieldOffset(0)] public MouseInput Mouse;
            [FieldOffset(0)] public KeyboardInput Keyboard;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input { public uint Kind; public InputData Data; }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetClientRect(IntPtr window, out NativeRect bounds);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr window, WindowVisitor visitor, IntPtr state);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll")]
        private static extern bool IsChild(IntPtr parent, IntPtr child);
        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(NativePoint point);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint count, Input[] input, int size);
    }
}
