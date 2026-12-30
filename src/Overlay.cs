using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

// Everything that is drawn: the trait banners, the AGE column, and the see-through window they are shown in.

namespace FantasyDraftHelper
{
    /// <summary>
    /// The development trait banners in the colours the game uses: 0 hidden (blue), 1 normal (bronze), 2 star (silver),
    /// 3 superstar (gold), 4 X-Factor (red). Painted once at start-up, so showing one only copies a few pixels.
    /// </summary>
    static class Banner
    {
        public const int Size = 40;

        static readonly int[][] art =
        {
            Paint(Color.FromArgb(50, 140, 198), '?', Color.White),
            Paint(Color.FromArgb(166, 106, 66), ' ', Color.White),
            Paint(Color.FromArgb(184, 188, 194), '*', Color.FromArgb(30, 32, 36)),
            Paint(Color.FromArgb(226, 170, 52), '*', Color.FromArgb(44, 30, 4)),
            Paint(Color.FromArgb(230, 26, 26), 'X', Color.White)
        };

        /// <summary>The pixels of a banner, or null when the trait is not known.</summary>
        public static int[] Art(int level) => level >= 0 && level < art.Length ? art[level] : null;

        /// <summary>Draws a pennant in the given colour with a mark on it: a cross, a star, a question mark or nothing.</summary>
        static int[] Paint(Color c, char mark, Color ink)
        {
            using (var bmp = new Bitmap(Size, Size, PixelFormat.Format32bppPArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                using (var fill = new SolidBrush(c))
                using (var rim = new Pen(Color.FromArgb(c.R * 5 / 9, c.G * 5 / 9, c.B * 5 / 9), 2f) { LineJoin = LineJoin.Round })
                using (var pen = new Pen(ink, 4.4f))
                using (var brush = new SolidBrush(ink))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    var shape = new[] { new PointF(11, 2), new PointF(29, 2), new PointF(38, 14), new PointF(20, 38), new PointF(2, 14) };
                    g.FillPolygon(fill, shape);
                    g.DrawPolygon(rim, shape);
                    if (mark == 'X')
                    {
                        g.DrawLine(pen, 13.5f, 8.5f, 26.5f, 23.5f);
                        g.DrawLine(pen, 26.5f, 8.5f, 13.5f, 23.5f);
                    }
                    if (mark == '*')
                    {
                        // A five-pointed star: ten corners, alternating between an outer and an inner circle.
                        var p = new PointF[10];
                        for (int i = 0; i < 10; i++)
                        {
                            double a = -Math.PI / 2 + i * Math.PI / 5, r = i % 2 == 0 ? 10 : 4.2;
                            p[i] = new PointF((float)(20 + r * Math.Cos(a)), (float)(16.5 + r * Math.Sin(a)));
                        }
                        g.FillPolygon(brush, p);
                    }
                    if (mark == '?')
                        using (var path = new GraphicsPath())
                        using (var font = new FontFamily("Segoe UI"))
                        using (var mid = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        {
                            path.AddString("?", font, (int)FontStyle.Bold, 25, new RectangleF(0, -1, Size, 36), mid);
                            g.FillPath(brush, path);
                        }
                }
                return Pixels(bmp);
            }
        }

        /// <summary>The pixels of a bitmap as numbers (alpha, red, green, blue).</summary>
        internal static int[] Pixels(Bitmap bmp)
        {
            var px = new int[bmp.Width * bmp.Height];
            var d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            Marshal.Copy(d.Scan0, px, 0, px.Length);
            bmp.UnlockBits(d);
            return px;
        }
    }

    /// <summary>Draws the trait banner and the AGE column, in the letters and spacing the game uses for POS, HT, WT and OVR.</summary>
    static class AgeColumn
    {
        // The age sits one column step left of POS, so it lines up with the columns the game draws. The banner sits left of it.
        public const int X = 950, W = 118; // position and width in the 1920x1080 layout
        const int TextX = 1012 - X, BannerX = 960 - X, BannerDy = 6;

        /// <summary>Height of one player's banner and age.</summary>
        public const int Tall = 56;
        /// <summary>A sprite begins this far above its row's label, so nothing is cut off at the top.</summary>
        public const int SpriteDy = -2;

        /// <summary>The whole column with all the given rows, enlarged to the size of the game's window.</summary>
        public static Bitmap Draw(IEnumerable<Row> rows, double scale, bool banners = true) => Picture(Pixels(rows, banners), DraftScreen.H, scale);

        /// <summary>One player's banner and age, drawn once and then only copied.</summary>
        public static int[] Sprite(Player p, double scale)
        {
            var all = Pixels(new[] { new Row { Y = -SpriteDy, Player = p } }, true);
            var one = new int[W * Tall];
            Array.Copy(all, 0, one, 0, one.Length);
            if (Math.Abs(scale - 1) < 0.001)
                return one;
            using (var bmp = Picture(one, Tall, scale))
                return Banner.Pixels(bmp);
        }

        /// <summary>Size of a length from the 1920x1080 layout on a screen of another size.</summary>
        public static int Scaled(int length, double scale) => Math.Max(1, (int)Math.Round(length * scale));

        static Bitmap Picture(int[] argb, int height, double scale)
        {
            var bmp = new Bitmap(W, height, PixelFormat.Format32bppPArgb);
            var d = bmp.LockBits(new Rectangle(0, 0, W, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            Marshal.Copy(argb, 0, d.Scan0, argb.Length);
            bmp.UnlockBits(d);
            if (Math.Abs(scale - 1) < 0.001)
                return bmp;
            var big = new Bitmap(Scaled(W, scale), Scaled(height, scale), PixelFormat.Format32bppPArgb);
            using (bmp)
            using (var g = Graphics.FromImage(big))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(bmp, 0, 0, big.Width, big.Height);
            }
            return big;
        }

        static int[] Pixels(IEnumerable<Row> rows, bool banners)
        {
            var argb = new int[W * DraftScreen.H];
            foreach (var r in rows)
            {
                // The small grey heading.
                int x = TextX;
                foreach (char c in "AGE")
                {
                    Stamp(argb, Glyphs.Label(c), x, r.Y, 204);
                    x += Glyphs.Label(c).W + (c == 'G' ? 2 : 1);
                }

                // The age below it, or a short dash when the player is not known.
                x = TextX;
                if (r.Player == null)
                {
                    for (int j = 12; j < 15; j++)
                        for (int i = 0; i < 10; i++)
                            Set(argb, x + i, r.Y + 25 + j, 160, 255);
                    continue;
                }
                foreach (char c in r.Player.Age.ToString())
                {
                    Stamp(argb, Glyphs.Value(c), x, r.Y + 25, 255);
                    x += Glyphs.Value(c).W + 2;
                }

                var art = banners ? Banner.Art(r.Player.Banner) : null;
                if (art == null)
                    continue;
                for (int j = 0; j < Banner.Size; j++)
                {
                    int y = r.Y + BannerDy + j;
                    if (y >= 0 && y < DraftScreen.H)
                        Array.Copy(art, j * Banner.Size, argb, y * W + BannerX, Banner.Size);
                }
            }
            return argb;
        }

        /// <summary>Puts one letter or digit in place.</summary>
        static void Stamp(int[] px, Glyph g, int x, int y, int grey)
        {
            for (int j = 0; j < g.H; j++)
                for (int i = 0; i < g.W; i++)
                    Set(px, x + i, y + j, grey, g.A[j * g.W + i]);
        }
        static void Set(int[] px, int x, int y, int grey, int alpha)
        {
            if (alpha == 0 || x < 0 || y < 0 || x >= W || y >= DraftScreen.H)
                return;
            int c = grey * alpha / 255; // Windows wants the colours already multiplied by the opacity
            px[y * W + x] = alpha << 24 | c << 16 | c << 8 | c;
        }
    }

    /// <summary>What the ages are shown on: the window over the game, or nothing but memory when testing.</summary>
    interface IStage
    {
        /// <summary>Shows a painted sheet at a position on the desktop.</summary>
        void Present(Sheet sheet, int x, int y);
        /// <summary>Makes everything invisible at once.</summary>
        void Blank();
        /// <summary>Puts the ages above the game again.</summary>
        void Raise();
        /// <summary>Runs something on the window's own thread.</summary>
        void Post(Action a);
        /// <summary>Time stamp of the last thing the mouse did.</summary>
        long MouseAt { get; }
        /// <summary>Mouse notices received so far.</summary>
        int Heard { get; }
        /// <summary>Whether everything goes at the turn of the mouse wheel.</summary>
        bool BlankOnWheel { get; set; }
    }

    /// <summary>
    /// The picture that is shown while the list is being followed. The window itself never moves; only what is painted on it
    /// does, to a sixteenth of a pixel, and it is cut off at the top and bottom exactly where the game cuts off its rows.
    /// </summary>
    sealed unsafe class Sheet : IDisposable
    {
        /// <summary>Size in pixels on the screen.</summary>
        public readonly int W, H;
        /// <summary>Windows' handle for the picture.</summary>
        public readonly IntPtr Dc;

        readonly double scale;     // screen pixels per pixel of the 1920x1080 layout
        readonly int tall;         // height of one sprite
        readonly IntPtr bits, bmp, old;
        readonly Dictionary<int, int[]> sprites = new Dictionary<int, int[]>();   // ready-drawn banners and ages
        Dictionary<Entry, int> strength = new Dictionary<Entry, int>();           // how far each age has faded in, up to 256
        long last = -1;                                                           // checksum of what was painted last

        public Sheet(double scale = 1)
        {
            this.scale = scale;
            W = AgeColumn.Scaled(AgeColumn.W, scale);
            H = AgeColumn.Scaled(DraftScreen.H, scale);
            tall = AgeColumn.Scaled(AgeColumn.Tall, scale);
            var bi = new Native.BITMAPINFO { Size = 40, Width = W, Height = -H, Planes = 1, BitCount = 32 };
            var screen = Native.GetDC(IntPtr.Zero);
            Dc = Native.CreateCompatibleDC(screen);
            bmp = Native.CreateDIBSection(screen, ref bi, 0, out bits, IntPtr.Zero, 0);
            Native.ReleaseDC(IntPtr.Zero, screen);
            old = Native.SelectObject(Dc, bmp);

            // Everything is drawn once beforehand, so that nothing has to be prepared while the list is moving.
            for (int age = 20; age <= 42; age++)
                for (int b = 0; b <= 4; b++)
                {
                    var p = new Player { Age = age, Trait = b == 0 ? 1 : b - 1, Years = b == 0 ? 0 : 1 };
                    sprites[Look(p)] = AgeColumn.Sprite(p, scale);
                }
            Paint(new List<Placed> { new Placed { Entry = new Entry { Player = new Player { Age = 25, Trait = 0 } }, Y = 10.5 } });
            Paint(new List<Placed>());
            Forget();
        }

        public void Dispose()
        {
            Native.SelectObject(Dc, old);
            Native.DeleteObject(bmp);
            Native.DeleteDC(Dc);
        }

        /// <summary>An age is still fading in.</summary>
        public bool Fading { get; private set; }

        /// <summary>Everything has been taken off the screen.</summary>
        public void Forget()
        {
            strength.Clear();
            last = -1;
            Fading = false;
        }

        /// <summary>Paints the ages. False when the picture would be the same as the one before.</summary>
        public bool Paint(List<Placed> plan)
        {
            var next = new Dictionary<Entry, int>();
            long sum = 17;
            bool fading = false;
            foreach (var p in plan)
            {
                int s;
                if (strength.TryGetValue(p.Entry, out s))
                    s = Math.Min(256, s + 64);
                else
                    s = p.Y < -20 || p.Y > DraftScreen.H - 75 ? 256 : 64; // rolls in with its row, or fades in quickly in the middle of the screen
                next[p.Entry] = s;
                fading |= s < 256;
                sum = sum * 1000003 + (long)(p.Y * 16) * 521 + s;
                sum = sum * 1000003 + Look(p.Entry.Player);
            }
            strength = next;
            Fading = fading;
            if (sum == last)
                return false;
            last = sum;

            int* px = (int*)bits;
            for (int i = 0; i < W * H; i++)
                px[i] = 0;
            foreach (var p in plan)
            {
                int key = Look(p.Entry.Player);
                int[] art;
                if (!sprites.TryGetValue(key, out art))
                    sprites[key] = art = AgeColumn.Sprite(p.Entry.Player, scale);

                // Heights between two pixel rows: every row becomes a mix of two neighbouring rows of the sprite.
                double y = (p.Y + AgeColumn.SpriteDy) * scale;
                int whole = (int)Math.Floor(y), part = (int)Math.Round((y - whole) * 256), s = next[p.Entry];
                uint a = (uint)((256 - part) * s >> 8), b = (uint)(part * s >> 8);
                fixed (int* src = art)
                    for (int j = 0; j <= tall; j++)
                    {
                        int row = whole + j;
                        if (row < 0 || row >= H)
                            continue;
                        int* here = j < tall ? src + j * W : null, above = j > 0 ? src + (j - 1) * W : null, to = px + row * W;
                        for (int i = 0; i < W; i++)
                        {
                            uint u = here == null ? 0 : (uint)here[i], v = above == null ? 0 : (uint)above[i];
                            if ((u | v) == 0)
                                continue;
                            // Two of the four colour channels at a time.
                            to[i] = (int)(((u & 0xFF00FF) * a + (v & 0xFF00FF) * b >> 8 & 0xFF00FF)
                                | ((u >> 8 & 0xFF00FF) * a + (v >> 8 & 0xFF00FF) * b & 0xFF00FF00));
                        }
                    }
            }
            return true;
        }

        /// <summary>Players with the same number share a sprite.</summary>
        static int Look(Player p) => p == null ? -1 : p.Age * 16 + p.Banner + 1;

        // For the self-checks.
        internal int[] Copy()
        {
            var o = new int[W * H];
            Marshal.Copy(bits, o, 0, o.Length);
            return o;
        }
    }

    /// <summary>
    /// Small see-through window holding just the added columns. It ignores the mouse, never takes keyboard focus
    /// (Madden minimises itself when it loses focus), and exists on screen only while the draft list does.
    /// While it is up it is told when the mouse is used, so the app knows that the list may move without the controller.
    /// </summary>
    sealed class OverlayWindow : Form, IStage
    {
        IntPtr handle;
        bool up, lit;          // up: the window exists on screen; lit: something is visible in it
        long wheelAt, mouseAt;
        readonly byte[] input = new byte[64];
        readonly object gate = new object();
        volatile bool blankOnWheel = true;

        /// <summary>Whether everything goes at the turn of the wheel. Not needed while the ages move along with the list.</summary>
        public bool BlankOnWheel
        {
            get => blankOnWheel;
            set => blankOnWheel = value;
        }
        /// <summary>Time stamp of the last thing the mouse did.</summary>
        public long MouseAt => Interlocked.Read(ref mouseAt);
        /// <summary>Time stamp of the last turn of the mouse wheel.</summary>
        public long WheelAt => Interlocked.Read(ref wheelAt);
        public bool Listening { get; private set; }
        /// <summary>Mouse notices received so far. Zero after real mouse use would mean Windows is not passing them on.</summary>
        public int Heard { get; private set; }

        public OverlayWindow()
        {
            Text = "Fantasy Draft Helper";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(1, 1);
            CreateHandle();
            handle = Handle;
            var screen = ScreenState;
            Native.RegisterPowerSettingNotification(handle, ref screen, 0);
            Native.RegisterSuspendResumeNotification(handle, 0);
        }

        // Windows' name for "the screen was turned on, dimmed or turned off".
        static readonly Guid ScreenState = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");

        /// <summary>Called when the PC goes to sleep. Modern PCs do that by turning the screen off first, so that counts as well.</summary>
        public Action GoingToSleep;
        /// <summary>For the self-checks: the last state of the screen Windows reported. 0 off, 1 on, 2 dimmed, -1 none yet.</summary>
        internal int Screen { get; private set; } = -1;

        void Power(int what, IntPtr data)
        {
            const int Suspend = 4, SettingChanged = 0x8013;
            bool sleep = what == Suspend;
            if (what == SettingChanged && (Guid)Marshal.PtrToStructure(data, typeof(Guid)) == ScreenState)
            {
                Screen = Marshal.ReadInt32(data, 20); // after the name (16 bytes) and the length of the value (4 bytes)
                sleep = Screen == 0;
            }
            if (sleep && GoingToSleep != null)
                GoingToSleep();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x80000      // WS_EX_LAYERED: see-through
                           | 0x20         // WS_EX_TRANSPARENT: clicks go to whatever is below
                           | 0x08000000   // WS_EX_NOACTIVATE: never takes the focus
                           | 0x80         // WS_EX_TOOLWINDOW: not in the taskbar or Alt+Tab
                           | 0x8;         // WS_EX_TOPMOST: above the game
                return p;
            }
        }
        protected override bool ShowWithoutActivation => true;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x21) // WM_MOUSEACTIVATE
            {
                m.Result = (IntPtr)3; // MA_NOACTIVATE
                return;
            }
            if (m.Msg == 0x218) // WM_POWERBROADCAST
                Power((int)m.WParam, m.LParam);
            if (m.Msg == 0xFF && WheelTurned(m.LParam)) // WM_INPUT
            {
                Interlocked.Exchange(ref wheelAt, Stopwatch.GetTimestamp());
                if (BlankOnWheel)
                    Blank();
            }
            base.WndProc(ref m);
        }

        /// <summary>Shows a finished picture. Used when the ages step aside while the list moves.</summary>
        public void Present(Bitmap bmp, int x, int y)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero), dc = Native.CreateCompatibleDC(screen), h = bmp.GetHbitmap(Color.FromArgb(0)), old = Native.SelectObject(dc, h);
            var size = new Native.SIZE { W = bmp.Width, H = bmp.Height };
            var src = new Native.POINT();
            var at = new Native.POINT { X = x, Y = y };
            var blend = new Native.BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
            Native.UpdateLayeredWindow(Handle, screen, ref at, ref size, dc, ref src, 0, ref blend, 2);
            Native.SelectObject(dc, old);
            Native.DeleteObject(h);
            Native.DeleteDC(dc);
            Native.ReleaseDC(IntPtr.Zero, screen);
            lit = true;
            if (!up)
            {
                up = true;
                Raise();
                Listen(true);
            }
        }

        /// <summary>Shows a painted sheet. May be called from the thread that follows the list, so that it never has to wait for this one.</summary>
        public void Present(Sheet sheet, int x, int y)
        {
            bool first;
            lock (gate)
            {
                var size = new Native.SIZE { W = sheet.W, H = sheet.H };
                var src = new Native.POINT();
                var at = new Native.POINT { X = x, Y = y };
                var blend = new Native.BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
                Native.UpdateLayeredWindow(handle, IntPtr.Zero, ref at, ref size, sheet.Dc, ref src, 0, ref blend, 2);
                lit = true;
                first = !up;
                up = true;
            }
            if (first)
                Post(() =>
                {
                    Raise();
                    Listen(true);
                });
        }

        /// <summary>Runs something on the window's own thread; quietly does nothing when the app is just closing.</summary>
        public void Post(Action a)
        {
            try
            {
                if (!IsDisposed)
                    BeginInvoke(a);
            }
            catch (InvalidOperationException) { }
        }

        /// <summary>Makes everything invisible at once. The window itself stays, so the game's picture isn't disturbed by it coming and going.</summary>
        public void Blank()
        {
            lock (gate)
            {
                if (!lit)
                    return;
                lit = false;
                var blend = new Native.BLENDFUNCTION { SourceConstantAlpha = 0, AlphaFormat = 1 };
                if (Native.SetLayeredBlend(handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref blend, 2))
                    return;
            }
            Post(Conceal);
        }

        /// <summary>Puts the columns above the game again without activating them.</summary>
        public void Raise()
        {
            if (up)
                Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x40); // topmost; keep size and place; don't activate; show
        }

        /// <summary>Removes the window from the screen.</summary>
        public void Conceal()
        {
            if (!up)
                return;
            Native.ShowWindow(Handle, 0);
            Listen(false);
            up = lit = false;
        }

        /// <summary>
        /// Windows' standard way for a background window to be told about the mouse ("raw input"). Nothing is
        /// intercepted, delayed or stored, and the app never sends any input itself.
        /// </summary>
        void Listen(bool on)
        {
            var d = new Native.RAWINPUTDEVICE { UsagePage = 1, Usage = 2, Flags = on ? 0x100u : 0x1u, Target = on ? Handle : IntPtr.Zero };
            bool ok = Native.RegisterRawInputDevices(ref d, 1, (uint)Marshal.SizeOf(d));
            Listening = on && ok;
            if (!ok)
                Log.Write("Mouse wheel notice not available (" + Marshal.GetLastWin32Error() + ")");
        }

        bool WheelTurned(IntPtr handle)
        {
            uint size = (uint)input.Length; // 24-byte header (type first), then the mouse record with its button flags at 28
            if (Native.GetRawInputData(handle, 0x10000003, input, ref size, 24) != 48 || BitConverter.ToInt32(input, 0) != 0)
                return false;
            Heard++;
            Interlocked.Exchange(ref mouseAt, Stopwatch.GetTimestamp());
            return (BitConverter.ToUInt16(input, 28) & 0x0400) != 0;
        }
    }
}
