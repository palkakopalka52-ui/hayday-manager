using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FarmDesk
{
    internal sealed class GameWindowHost : FrameworkElement
    {
        private const int ExtendedStyle = -20, WindowOwner = -8;
        private const long AppWindow = 0x00040000;
        // Keep BlueStacks' Qt window from rewriting the requested geometry.
        private const uint KeepZOrder = 0x0004, PositionFlags = 0x0010 | 0x0200 | 0x0400;
        private const uint FrameChanged = 0x0020, KeepSizeAndPosition = 0x0003;
        private IntPtr renderer, originalOwner, originalRegion;
        private long originalStyle;
        private Placement originalPlacement;
        private PlayerInstance player;

        internal PlayerInstance Player { get { return player; } }

        internal GameWindowHost()
        {
            SizeChanged += delegate { Fit(); };
        }

        internal bool Attach(PlayerInstance target)
        {
            var source = PresentationSource.FromVisual(this) as HwndSource;
            if (source == null || target == null || !OwnsWindow(target) || !IsWindowVisible(target.Handle)) return false;
            if (player != null && player.Handle == target.Handle) { Fit(); return true; }
            Detach();

            IntPtr game = DesktopSurface.FindRenderer(target.Handle, target.ProcessId);
            if (game == IntPtr.Zero || GetAncestor(target.Handle, 2) != target.Handle) return false;
            var placement = new Placement { Length = Marshal.SizeOf(typeof(Placement)) };
            if (!GetWindowPlacement(target.Handle, ref placement)) throw new Win32Exception(Marshal.GetLastWin32Error());
            originalPlacement = placement;
            originalOwner = GetWindow(target.Handle, 4);
            originalStyle = GetWindowLongPtr(target.Handle, ExtendedStyle).ToInt64();
            originalRegion = CreateRectRgn(0, 0, 0, 0);
            if (originalRegion == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (GetWindowRgn(target.Handle, originalRegion) == 0)
            {
                DeleteObject(originalRegion);
                originalRegion = IntPtr.Zero;
            }

            player = target;
            renderer = game;
            try
            {
                if (placement.ShowCommand == 2 || placement.ShowCommand == 3) ShowWindow(target.Handle, 4);
                // The game takes mouse input only while BlueStacks keeps its own top-level window.
                SetValue(target.Handle, WindowOwner, source.Handle);
                SetValue(target.Handle, ExtendedStyle, new IntPtr(originalStyle & ~AppWindow));
                if (!SetWindowPos(target.Handle, IntPtr.Zero, 0, 0, 0, 0, PositionFlags | FrameChanged | KeepSizeAndPosition))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                Fit();
                return true;
            }
            catch { Detach(); throw; }
        }

        internal void Detach()
        {
            if (player == null) return;
            IntPtr window = player.Handle;
            if (OwnsWindow(player))
            {
                SetValue(window, WindowOwner, IsWindow(originalOwner) ? originalOwner : IntPtr.Zero);
                SetValue(window, ExtendedStyle, new IntPtr(originalStyle));
                if (SetWindowRgn(window, originalRegion, true) != 0) originalRegion = IntPtr.Zero;
                SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, PositionFlags | KeepZOrder | FrameChanged | KeepSizeAndPosition);
                SetWindowPlacement(window, ref originalPlacement);
            }
            if (originalRegion != IntPtr.Zero) DeleteObject(originalRegion);
            originalRegion = IntPtr.Zero;
            player = null;
            renderer = IntPtr.Zero;
        }

        internal void Fit()
        {
            if (player == null || !OwnsWindow(player) || !IsVisible) return;
            var source = PresentationSource.FromVisual(this) as HwndSource;
            if (source == null || IsIconic(source.Handle)) return;
            if (!IsChild(player.Handle, renderer)) renderer = DesktopSurface.FindRenderer(player.Handle, player.ProcessId);
            NativeRect game, outer;
            PointNative gameOrigin = new PointNative();
            if (renderer == IntPtr.Zero || !GetWindowRect(player.Handle, out outer) ||
                !GetClientRect(renderer, out game) || !ClientToScreen(renderer, ref gameOrigin)) return;

            Point first = PointToScreen(new Point());
            Point last = PointToScreen(new Point(ActualWidth, ActualHeight));
            int left = (int)Math.Round(first.X), top = (int)Math.Round(first.Y);
            int right = (int)Math.Round(last.X), bottom = (int)Math.Round(last.Y);
            if (right <= left || bottom <= top || game.Width == 0 || game.Height == 0) return;

            int x = left + outer.Left - gameOrigin.X, y = top + outer.Top - gameOrigin.Y;
            int width = right - left + outer.Width - game.Width;
            int height = bottom - top + outer.Height - game.Height;
            if (outer.Left != x || outer.Top != y || outer.Width != width || outer.Height != height)
            {
                if (!SetWindowPos(player.Handle, IntPtr.Zero, x, y, width, height, PositionFlags | KeepZOrder)) return;
                gameOrigin = new PointNative();
                if (!GetWindowRect(player.Handle, out outer) || !GetClientRect(renderer, out game) ||
                    !ClientToScreen(renderer, ref gameOrigin)) return;
            }

            var clip = new NativeRect
            {
                Left = Math.Max(left, gameOrigin.X) - outer.Left,
                Top = Math.Max(top, gameOrigin.Y) - outer.Top,
                Right = Math.Min(right, gameOrigin.X + game.Width) - outer.Left,
                Bottom = Math.Min(bottom, gameOrigin.Y + game.Height) - outer.Top
            };
            NativeRect current;
            if (clip.Width <= 0 || clip.Height <= 0 ||
                (GetWindowRgnBox(player.Handle, out current) == 2 && clip.Left == current.Left && clip.Top == current.Top &&
                    clip.Right == current.Right && clip.Bottom == current.Bottom)) return;
            IntPtr region = CreateRectRgn(clip.Left, clip.Top, clip.Right, clip.Bottom);
            if (region != IntPtr.Zero && SetWindowRgn(player.Handle, region, true) == 0) DeleteObject(region);
        }

        internal static bool OwnsWindow(PlayerInstance target)
        {
            uint process;
            return GetWindowThreadProcessId(target.Handle, out process) != 0 && process == target.ProcessId;
        }

        private static void SetValue(IntPtr window, int index, IntPtr value)
        {
            ClearLastError(0);
            IntPtr previous = SetWindowLongPtr(window, index, value);
            int error = Marshal.GetLastWin32Error();
            if (previous == IntPtr.Zero && error != 0) throw new Win32Exception(error);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PointNative { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left, Top, Right, Bottom;
            public int Width { get { return Right - Left; } }
            public int Height { get { return Bottom - Top; } }
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Placement
        {
            public int Length, Flags, ShowCommand;
            public PointNative Min, Max;
            public NativeRect Normal;
        }

        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
        [DllImport("kernel32.dll", EntryPoint = "SetLastError")] private static extern void ClearLastError(uint error);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out NativeRect rectangle);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref PointNative point);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowPlacement(IntPtr window, ref Placement placement);
        [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr window, ref Placement placement);
        [DllImport("user32.dll")] private static extern int GetWindowRgn(IntPtr window, IntPtr region);
        [DllImport("user32.dll")] private static extern int GetWindowRgnBox(IntPtr window, out NativeRect rectangle);
        [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr item);
    }
}
