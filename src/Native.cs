using System;
using System.IO;
using System.Runtime.InteropServices;

// The Windows functions the app calls directly, plus three small helpers built on them: where the game's picture is on
// the screen, a plain screenshot of one part of it, and the log file.

namespace FantasyDraftHelper
{
    /// <summary>
    /// Windows functions and the structures they need. Note what is not here: nothing that opens the game's process,
    /// reads its memory, or sends it input.
    /// </summary>
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X, Y;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE
        {
            public int W, H;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int L, T, R, B;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTDEVICE
        {
            public ushort UsagePage, Usage;
            public uint Flags;
            public IntPtr Target;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFO
        {
            public int Size, Width, Height;
            public short Planes, BitCount;
            public int Compression, SizeImage, XPels, YPels, Used, Important, Color;
        }

        // ---- finding the game's window and placing the app's own ----
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "FindWindowW")]
        public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")]
        public static extern bool ClientToScreen(IntPtr h, ref POINT p);
        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);

        // ---- keeping the PC from going to sleep by itself ----
        [DllImport("kernel32.dll")]
        public static extern uint SetThreadExecutionState(uint flags);

        // ---- being told that the PC goes to sleep or turns its screen off ----
        [DllImport("user32.dll")]
        public static extern IntPtr RegisterPowerSettingNotification(IntPtr window, ref Guid setting, int flags);
        [DllImport("user32.dll")]
        public static extern IntPtr RegisterSuspendResumeNotification(IntPtr window, int flags);

        // ---- see-through windows ----
        [DllImport("user32.dll")]
        public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT at, ref SIZE size, IntPtr src, ref POINT srcAt, int key, ref BLENDFUNCTION blend, int flags);
        // The same function, called with empty values to change nothing but the opacity.
        [DllImport("user32.dll", EntryPoint = "UpdateLayeredWindow")]
        public static extern bool SetLayeredBlend(IntPtr h, IntPtr dst, IntPtr at, IntPtr size, IntPtr src, IntPtr srcAt, int key, ref BLENDFUNCTION blend, int flags);

        // ---- being told that the mouse was used ----
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterRawInputDevices(ref RAWINPUTDEVICE d, uint count, uint size);
        [DllImport("user32.dll")]
        public static extern uint GetRawInputData(IntPtr input, uint command, byte[] data, ref uint size, uint headerSize);

        // ---- pictures in memory and copying from the screen ----
        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")]
        public static extern bool BitBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, uint rop);
        [DllImport("gdi32.dll")]
        public static extern bool StretchBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, int sw, int sh, uint rop);
        [DllImport("gdi32.dll")]
        public static extern int SetStretchBltMode(IntPtr dc, int mode);
    }

    /// <summary>
    /// Where the game's picture sits on the desktop. All positions in this app are given in a 1920x1080 layout; this
    /// converts them to real pixels, whatever the size of the game's window and whichever monitor it is on.
    /// </summary>
    struct GameView
    {
        public double Scale;  // real pixels per pixel of the layout
        public int Left, Top; // where the layout begins on the desktop

        public static bool TryGet(IntPtr game, out GameView v)
        {
            v = new GameView();
            Native.RECT c;
            if (!Native.GetClientRect(game, out c) || c.R < 640 || c.B < 360)
                return false;
            var o = new Native.POINT();
            Native.ClientToScreen(game, ref o);
            // If the window is wider or taller than 16:9, the layout is taken to be centred in it.
            v.Scale = Math.Min(c.R / 1920.0, c.B / 1080.0);
            v.Left = o.X + (int)Math.Round((c.R - 1920 * v.Scale) / 2);
            v.Top = o.Y + (int)Math.Round((c.B - 1080 * v.Scale) / 2);
            return true;
        }

        public int X(double reference) => Left + (int)Math.Round(reference * Scale);
        public int Y(double reference) => Top + (int)Math.Round(reference * Scale);
    }

    /// <summary>Copies one fixed part of the screen, the same way a screenshot tool does, as brightness values (0 to 255).</summary>
    sealed class ScreenReader : IDisposable
    {
        readonly int x, y, w, h; // in the 1920x1080 layout
        readonly IntPtr dc, bmp, bits, old;
        public readonly byte[] Lum;

        public ScreenReader(int x, int y, int w, int h)
        {
            this.x = x;
            this.y = y;
            this.w = w;
            this.h = h;
            Lum = new byte[w * h];
            var bi = new Native.BITMAPINFO { Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32 };
            var screen = Native.GetDC(IntPtr.Zero);
            dc = Native.CreateCompatibleDC(screen);
            bmp = Native.CreateDIBSection(screen, ref bi, 0, out bits, IntPtr.Zero, 0);
            Native.ReleaseDC(IntPtr.Zero, screen);
            old = Native.SelectObject(dc, bmp);
            Native.SetStretchBltMode(dc, 4); // HALFTONE: average the pixels when shrinking
        }

        public unsafe bool Read(GameView v)
        {
            const uint Copy = 0x00CC0020; // SRCCOPY
            var screen = Native.GetDC(IntPtr.Zero);
            int sx = v.X(x), sy = v.Y(y), sw = v.X(x + w) - sx, sh = v.Y(y + h) - sy;
            bool ok = sw == w && sh == h
                ? Native.BitBlt(dc, 0, 0, w, h, screen, sx, sy, Copy)
                : Native.StretchBlt(dc, 0, 0, w, h, screen, sx, sy, sw, sh, Copy);
            Native.ReleaseDC(IntPtr.Zero, screen);
            if (ok)
            {
                byte* p = (byte*)bits + 1; // green says enough about the brightness of white and grey text
                for (int i = 0; i < Lum.Length; i++)
                    Lum[i] = p[i * 4];
            }
            return ok;
        }

        public void Dispose()
        {
            Native.SelectObject(dc, old);
            Native.DeleteObject(bmp);
            Native.DeleteDC(dc);
        }
    }

    /// <summary>FantasyDraftHelper.log next to the app. Does nothing if that folder cannot be written to.</summary>
    static class Log
    {
        static readonly string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FantasyDraftHelper.log");
        static readonly string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        static readonly object gate = new object();
        /// <summary>For the self-checks: takes the lines instead of the file.</summary>
        public static Action<string> Echo = null;

        public static void Write(string s)
        {
            // People post their logs when they ask for help, so the user name in folder names is left out.
            if (home.Length > 3)
                s = s.Replace(home, "(user folder)");
            if (Echo != null)
            {
                Echo(s);
                return;
            }
            lock (gate)
                try
                {
                    if (File.Exists(path) && new FileInfo(path).Length > 200000)
                        File.Delete(path); // start over rather than grow for ever
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss  ") + s + Environment.NewLine);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
        }
    }
}
