using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FantasyDraftHelper
{
    /// <summary>Where the pictures come from: the screen, or a recording when testing.</summary>
    interface IPictures : IDisposable
    {
        /// <summary>Starts watching the part of the desktop given in physical pixels. False when that is not possible at the moment.</summary>
        bool Open(int x, int y, int w, int h);

        /// <summary>
        /// Waits for the next picture and puts the brightness of the watched part into lum, brought to the size of the
        /// 1920x1080 layout. 1: new picture; 0: nothing changed on screen in that time; -1: the session has ended, call Open again.
        /// </summary>
        int Next(int waitMs, byte[] lum);

        /// <summary>Pictures shown since the last one that was looked at: 1 means none was missed.</summary>
        int Passed { get; }
        /// <summary>When the picture was handed to the screen, on the same clock as Stopwatch.</summary>
        long PresentedAt { get; }
        /// <summary>Time between two pictures, in milliseconds.</summary>
        double RefreshMs { get; }
    }

    /// <summary>
    /// Every picture Windows puts on the screen, as soon as it is composed ("desktop duplication", the method screen
    /// recorders use). It only looks at the finished screen picture; the game itself is not touched.
    ///
    /// Windows offers this as COM interfaces. To do without any extra library, their methods are called directly by their
    /// position in the interface's function table, which is what the numbers in square brackets are.
    /// </summary>
    sealed unsafe class Capture : IPictures
    {
        [DllImport("d3d11.dll")]
        static extern int D3D11CreateDevice(IntPtr adapter, int type, IntPtr module, uint flags, IntPtr levels, uint count, uint sdk, out IntPtr device, out int level, out IntPtr context);
        [DllImport("dxgi.dll")]
        static extern int CreateDXGIFactory1(ref Guid id, out IntPtr factory);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplaySettingsW")]
        static extern bool EnumDisplaySettings(string device, int mode, byte[] settings);

        static readonly Guid Factory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        static readonly Guid Output1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        static readonly Guid Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        const int Timeout = unchecked((int)0x887A0027);
        const uint Bgra = 87; // DXGI_FORMAT_B8G8R8A8_UNORM

        [StructLayout(LayoutKind.Sequential)]
        struct FrameInfo
        {
            public long LastPresent, LastMouse;
            public uint Accumulated;
            public int Coalesced, Masked, PointerX, PointerY, PointerVisible;
            public uint MetaSize, ShapeSize;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct TextureDesc
        {
            public uint Width, Height, Mips, Array, Format, Samples, Quality, Usage, Bind, Cpu, Misc;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Mapped
        {
            public byte* Data;
            public uint RowPitch, DepthPitch;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Box
        {
            public uint Left, Top, Front, Right, Bottom, Back;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct OutputDesc
        {
            public fixed ushort Name[32]; // letters, but .NET refuses to pass a structure with "char" to a COM function
            public Native.RECT Area;
            public int Attached, Rotation;
            public IntPtr Monitor;
        }

        IntPtr device, context, duplication, staging;
        bool fresh;       // the first picture counts even if nothing on it is new
        int x, y, w, h;   // the watched part, in pixels of the monitor it is on
        Shrink shrink;

        public int Passed { get; private set; }
        public long PresentedAt { get; private set; }
        public double RefreshMs { get; private set; } = Follower.FrameMs;

        static IntPtr* Table(IntPtr o) => *(IntPtr**)o;
        static void Free(ref IntPtr o)
        {
            if (o == IntPtr.Zero)
                return;
            Marshal.Release(o);
            o = IntPtr.Zero;
        }

        public bool Open(int x, int y, int w, int h)
        {
            Close();
            Guid id = Factory1;
            IntPtr factory, adapter = IntPtr.Zero, output = IntPtr.Zero;
            if (CreateDXGIFactory1(ref id, out factory) < 0)
                return false;
            try
            {
                // Find the monitor that shows this part, on whichever graphics card it is connected to.
                for (uint a = 0; ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)Table(factory)[12])(factory, a, out adapter) >= 0; a++)
                {
                    for (uint o = 0; ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)Table(adapter)[7])(adapter, o, out output) >= 0; o++)
                    {
                        OutputDesc d;
                        ((delegate* unmanaged[Stdcall]<IntPtr, OutputDesc*, int>)Table(output)[7])(output, &d);
                        if (d.Rotation <= 1 && x >= d.Area.L && y >= d.Area.T && x + w <= d.Area.R && y + h <= d.Area.B)
                        {
                            this.x = x - d.Area.L;
                            this.y = y - d.Area.T;
                            this.w = w;
                            this.h = h;
                            RefreshMs = RefreshOf(new string((char*)d.Name));
                            return Duplicate(adapter, output);
                        }
                        Free(ref output);
                    }
                    Free(ref adapter);
                }
                return false;
            }
            finally
            {
                Free(ref output);
                Free(ref adapter);
                Free(ref factory);
            }
        }

        bool Duplicate(IntPtr adapter, IntPtr output)
        {
            int level;
            IntPtr output1 = IntPtr.Zero;
            Guid id = Output1;
            try
            {
                if (D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out device, out level, out context) < 0)
                    return false;
                if (Marshal.QueryInterface(output, ref id, out output1) < 0)
                    return false;
                fresh = true;
                return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)Table(output1)[22])(output1, device, out duplication) >= 0;
            }
            finally { Free(ref output1); }
        }

        /// <summary>Refresh rate the monitor is set to. 59 stands for 59.94, which is treated as 60.</summary>
        static double RefreshOf(string monitor)
        {
            var settings = new byte[220]; // DEVMODEW: its own size is at 68, the frequency at 184
            settings[68] = 220;
            int hz = EnumDisplaySettings(monitor, -1, settings) ? BitConverter.ToInt32(settings, 184) : 0;
            return hz < 24 || Math.Abs(hz - 60) <= 1 ? Follower.FrameMs : 1000.0 / hz;
        }

        public int Next(int waitMs, byte[] lum)
        {
            if (duplication == IntPtr.Zero)
                return -1;
            FrameInfo info;
            IntPtr resource, texture = IntPtr.Zero;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, FrameInfo*, out IntPtr, int>)Table(duplication)[8])(duplication, (uint)waitMs, &info, out resource);
            if (hr == Timeout)
                return 0;
            if (hr < 0)
                return -1;
            try
            {
                if (info.LastPresent == 0 && !fresh)
                    return 0; // only the mouse pointer moved
                Passed = (int)info.Accumulated;
                PresentedAt = info.LastPresent != 0 ? info.LastPresent : Stopwatch.GetTimestamp();
                fresh = false;

                Guid id = Texture2D;
                if (Marshal.QueryInterface(resource, ref id, out texture) < 0)
                    return -1;
                TextureDesc d;
                ((delegate* unmanaged[Stdcall]<IntPtr, TextureDesc*, void>)Table(texture)[10])(texture, &d);
                if (d.Format != Bgra || x + w > d.Width || y + h > d.Height)
                    return -1;

                // Copy just the watched part to memory the processor can read.
                if (staging == IntPtr.Zero)
                {
                    d.Width = (uint)w;
                    d.Height = (uint)h;
                    d.Mips = d.Array = d.Samples = 1;
                    d.Quality = 0;
                    d.Usage = 3;       // staging
                    d.Bind = 0;
                    d.Cpu = 0x20000;   // readable
                    d.Misc = 0;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, TextureDesc*, IntPtr, out IntPtr, int>)Table(device)[5])(device, &d, IntPtr.Zero, out staging) < 0)
                        return -1;
                }
                var box = new Box { Left = (uint)x, Top = (uint)y, Right = (uint)(x + w), Bottom = (uint)(y + h), Back = 1 };
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, uint, IntPtr, uint, Box*, void>)Table(context)[46])(context, staging, 0, 0, 0, 0, texture, 0, &box);
                Mapped m;
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, uint, Mapped*, int>)Table(context)[14])(context, staging, 0, 1, 0, &m) < 0)
                    return -1;
                if (shrink == null || !shrink.Fits(w, h))
                    shrink = new Shrink(w, h, DraftScreen.W, DraftScreen.H);
                shrink.Run(m.Data, (int)m.RowPitch, lum);
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Table(context)[15])(context, staging, 0);
                return 1;
            }
            finally
            {
                Free(ref texture);
                Free(ref resource);
                ((delegate* unmanaged[Stdcall]<IntPtr, int>)Table(duplication)[14])(duplication);
            }
        }

        void Close()
        {
            Free(ref staging);
            Free(ref duplication);
            Free(ref context);
            Free(ref device);
        }
        public void Dispose() => Close();
    }

    /// <summary>
    /// Brings a picture of any size to the size of the 1920x1080 layout, as brightness values (the green channel). Every
    /// new pixel is the average of the area it covers; when enlarging, it is blended from its two neighbours.
    /// </summary>
    sealed unsafe class Shrink
    {
        readonly int w, h, toW, toH;
        readonly int[] fromX, fromY;     // first source pixel for each new one
        readonly int[][] shareX, shareY; // and the shares of it and its successors, adding up to 256
        readonly int[] line, sum;

        public Shrink(int w, int h, int toW, int toH)
        {
            this.w = w;
            this.h = h;
            this.toW = toW;
            this.toH = toH;
            Plan(w, toW, out fromX, out shareX);
            Plan(h, toH, out fromY, out shareY);
            line = new int[toW];
            sum = new int[toW];
        }

        public bool Fits(int w, int h) => this.w == w && this.h == h;

        static void Plan(int from, int to, out int[] first, out int[][] share)
        {
            double scale = from / (double)to;
            first = new int[to];
            share = new int[to][];
            for (int i = 0; i < to; i++)
            {
                double width = Math.Max(1, scale), middle = (i + 0.5) * scale, a = Math.Max(0, middle - width / 2), b = Math.Min(from, middle + width / 2);
                int lo = Math.Min(from - 1, (int)Math.Floor(a + 1e-6)), hi = Math.Max(lo + 1, Math.Min(from, (int)Math.Ceiling(b - 1e-6)));
                first[i] = lo;
                share[i] = new int[hi - lo];
                int left = 256;
                for (int k = lo; k < hi - 1; k++)
                {
                    share[i][k - lo] = (int)Math.Round(256 * (Math.Min(b, k + 1) - Math.Max(a, k)) / (b - a));
                    left -= share[i][k - lo];
                }
                share[i][hi - lo - 1] = left;
            }
        }

        public void Run(byte* data, int pitch, byte[] lum)
        {
            byte* green = data + 1;
            if (w == toW && h == toH)
            {
                for (int j = 0; j < h; j++)
                {
                    byte* p = green + (long)j * pitch;
                    int o = j * w;
                    for (int i = 0; i < w; i++)
                        lum[o + i] = p[i * 4];
                }
                return;
            }
            int done = -1; // the source line that is in "line" at the moment
            for (int j = 0; j < toH; j++)
            {
                Array.Clear(sum, 0, toW);
                var down = shareY[j];
                for (int k = 0; k < down.Length; k++)
                {
                    int row = fromY[j] + k;
                    if (row != done)
                    {
                        Squeeze(green + (long)row * pitch);
                        done = row;
                    }
                    int part = down[k];
                    for (int i = 0; i < toW; i++)
                        sum[i] += line[i] * part;
                }
                int o = j * toW;
                for (int i = 0; i < toW; i++)
                    lum[o + i] = (byte)(sum[i] >> 16);
            }
        }

        void Squeeze(byte* p)
        {
            for (int i = 0; i < toW; i++)
            {
                var part = shareX[i];
                byte* q = p + fromX[i] * 4;
                int v = 0;
                for (int k = 0; k < part.Length; k++)
                    v += q[k * 4] * part[k];
                line[i] = v;
            }
        }
    }
}
