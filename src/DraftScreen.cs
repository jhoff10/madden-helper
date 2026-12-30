using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Windows.Foundation;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

// Reading the draft list from a picture of the screen: where the rows are, their numbers, and whose names they show.

namespace FantasyDraftHelper
{
    /// <summary>One player row on the draft list. Coordinates are 1920x1080 reference pixels inside the list region.</summary>
    sealed class Row
    {
        public int Y;               // top of the row's "POS" label
        public int Ovr = -1, Weight = -1;
        public string Id;           // fingerprint of the drawn name plus the two numbers
        public string Text;         // what the text recogniser saw, when it had to be asked
        public Player Player;
        public bool Covered;        // no name visible, for example because a menu is open over it
    }

    /// <summary>The shape of one letter or digit: its size, and how strongly each pixel is covered (0 to 255).</summary>
    sealed class Glyph
    {
        public int W, H;
        public byte[] A;
    }

    /// <summary>
    /// The few letters and digits the app has to recognise and draw, kept in glyphs.txt, which is built into the app.
    /// One per line: name, width, height, pixels. "L" stands for the small letters of the headings, "V" for the digits.
    /// </summary>
    static class Glyphs
    {
        static readonly Dictionary<string, Glyph> map = Load();

        static Dictionary<string, Glyph> Load()
        {
            var m = new Dictionary<string, Glyph>();
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("glyphs"))
            using (var r = new StreamReader(s))
                for (string l; (l = r.ReadLine()) != null;)
                {
                    var p = l.Split(' ');
                    if (p.Length != 4)
                        continue;
                    m[p[0]] = new Glyph { W = int.Parse(p[1]), H = int.Parse(p[2]), A = Convert.FromBase64String(p[3]) };
                }
            return m;
        }

        public static Glyph Value(char c) => map["V" + c];
        public static Glyph Label(char c) => map["L" + c];
    }

    /// <summary>
    /// Understands the fantasy draft list: where the rows are and which numbers they show. A picture is an array of
    /// brightness values, W times H, of the part of the 1920x1080 layout that holds the list.
    ///
    /// If a game update moves things around on this screen, the numbers at the top of this class are what to change.
    /// </summary>
    static class DraftScreen
    {
        // Part of the 1920x1080 layout that holds the names and the POS / HT / WT / OVR columns.
        public const int X0 = 608, Y0 = 196, W = 752, H = 716;
        // Left edges of the columns and of the name, and how far the numbers are below their headings.
        const int PosX = 1089 - X0, WeightX = 1243 - X0, OvrX = 1322 - X0, NameX = 616 - X0, NameW = AgeColumn.X - 616, ValueDy = 25;
        // Narrow strip used to check cheaply whether the list is on screen at all.
        public const int ProbeX = 1085, ProbeW = 32;
        const int Bright = 118; // halfway between the row background and the label grey

        /// <summary>
        /// The game runs at another size than 1920x1080, so pictures were resized and the digits look a little softer.
        /// They are then compared less strictly, but have to be clearly more like one digit than like any other.
        /// </summary>
        public static bool Resized;

        // The headings "POS" and "OVR" as patterns of bright and dark pixels. They are how a row is found.
        static readonly bool[,] PosMask = Word("POS", 0, 8, 18), OvrMask = Word("OVR", 0, 9, 18);

        /// <summary>Puts letters together to a pattern, each at the given distance from the left.</summary>
        internal static bool[,] Word(string s, params int[] at)
        {
            var last = Glyphs.Label(s[s.Length - 1]);
            var m = new bool[at[at.Length - 1] + last.W, last.H];
            for (int i = 0; i < s.Length; i++)
            {
                var g = Glyphs.Label(s[i]);
                for (int y = 0; y < g.H; y++)
                    for (int x = 0; x < g.W; x++)
                        if (g.A[y * g.W + x] > 127)
                            m[at[i] + x, y] = true;
            }
            return m;
        }

        /// <summary>Whether a pattern is at this exact place in the picture. One pixel in eight may differ.</summary>
        internal static bool IsAt(byte[] lum, int stride, int height, int x, int y, bool[,] mask)
        {
            int w = mask.GetLength(0), h = mask.GetLength(1), limit = w * h / 8, bad = 0;
            if (x < 0 || y < 0 || x + w > stride || y + h > height)
                return false;
            // The first letter's left stem rejects almost every position immediately.
            int stem = 0;
            for (int i = 2; i < h - 2; i++)
                if (lum[(y + i) * stride + x] > Bright)
                    stem++;
            if (stem < h - 6)
                return false;
            for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                    if ((lum[(y + j) * stride + x + i] > Bright) != mask[i, j] && ++bad > limit)
                        return false;
            return true;
        }

        /// <summary>Like IsAt, but the pattern may be a pixel off in any direction.</summary>
        static bool Near(byte[] lum, int stride, int height, int x, int y, bool[,] mask)
        {
            for (int dy = 0; dy <= 1; dy++)
                for (int dx = 0; dx <= 1; dx++)
                    foreach (int sy in dy == 0 ? new[] { 0 } : new[] { 1, -1 })
                        foreach (int sx in dx == 0 ? new[] { 0 } : new[] { 1, -1 })
                            if (IsAt(lum, stride, height, x + sx, y + sy, mask))
                                return true;
            return false;
        }

        /// <summary>True when at least one "POS" label is visible in the narrow probe strip.</summary>
        public static bool ProbeHit(byte[] strip)
        {
            for (int y = 0; y + 56 <= H; y++)
                for (int dx = -1; dx <= 1; dx++)
                    if (IsAt(strip, ProbeW, H, X0 + PosX - ProbeX + dx, y, PosMask))
                        return true;
            return false;
        }

        /// <summary>All rows in the picture, with their numbers.</summary>
        public static List<Row> FindRows(byte[] lum)
        {
            var rows = new List<Row>();
            for (int y = 0; y + 56 <= H; y++)
            {
                bool pos = false;
                for (int dx = -1; dx <= 1 && !pos; dx++)
                    pos = IsAt(lum, W, H, PosX + dx, y, PosMask);
                if (!pos || !Near(lum, W, H, OvrX, y, OvrMask))
                    continue; // both labels must be there, so menus drawn over the list hide the age too
                var r = new Row { Y = y, Ovr = Number(lum, OvrX, y + ValueDy, 2), Weight = Number(lum, WeightX, y + ValueDy, 3) };
                r.Id = NamePrint(lum, y) + ":" + r.Ovr + ":" + r.Weight;
                rows.Add(r);
                y += 60; // the next row cannot be closer than that
            }
            return rows;
        }

        // ---- the same rows, for following them while they move ----

        /// <summary>Distance between two rows.</summary>
        public const int Pitch = 118;

        /// <summary>Heights of all rows whose POS and OVR labels are visible.</summary>
        public static List<int> FindLabels(byte[] lum)
        {
            var at = new List<int>();
            for (int y = 0; y + 56 <= H; y++)
            {
                bool pos = false;
                for (int dx = -1; dx <= 1 && !pos; dx++)
                    pos = IsAt(lum, W, H, PosX + dx, y, PosMask);
                if (pos && Near(lum, W, H, OvrX, y, OvrMask))
                {
                    at.Add(y);
                    y += 60;
                }
            }
            return at;
        }

        /// <summary>The numbers and the fingerprint of the name on one row.</summary>
        public static Row Describe(byte[] lum, int y)
        {
            var r = new Row { Y = y, Ovr = Number(lum, OvrX, y + ValueDy, 2), Weight = Number(lum, WeightX, y + ValueDy, 3) };
            r.Id = NamePrint(lum, y) + ":" + r.Ovr + ":" + r.Weight;
            return r;
        }

        /// <summary>Exact height of a row, to a small fraction of a pixel, from the centre of brightness of its POS and OVR labels.</summary>
        public static double Centre(byte[] lum, int y)
        {
            double sum = 0, weight = 0;
            int from = Math.Max(0, y - 4), to = Math.Min(H, y + 22);
            foreach (int x0 in new[] { PosX, OvrX })
            {
                int back = 255;
                for (int j = from; j < to; j++)
                    back = Math.Min(back, lum[j * W + x0 - 3]);
                for (int j = from; j < to; j++)
                    for (int x = x0 - 2; x < x0 + 28; x++)
                    {
                        int v = lum[j * W + x] - back;
                        if (v < 6)
                            continue;
                        sum += v * (j - y);
                        weight += v;
                    }
            }
            return weight == 0 ? y : y + sum / weight - 7.15; // 7.15: where that centre lies within the label
        }

        static readonly bool[,] AgeMask = Word("GE", 0, Glyphs.Label('G').W + 2);

        /// <summary>Whether one of the app's own ages is visible at this height, to see how soon a drawing reaches the screen.</summary>
        public static bool AgeAt(byte[] lum, double y)
        {
            int at = (int)Math.Round(y);
            for (int d = -1; d <= 1; d++)
                if (IsAt(lum, W, H, 1012 - X0 + Glyphs.Label('A').W + 1, at + d, AgeMask))
                    return true;
            return false;
        }

        /// <summary>Which of these rows has the white box of the selected player around it; -1 if none.</summary>
        public static int Boxed(byte[] lum, List<int> at)
        {
            int half = -1;
            for (int i = 0; i < at.Count; i++)
            {
                bool above = Line(lum, at[i] - 37, at[i] - 30), below = Line(lum, at[i] + 80, at[i] + 89);
                if (above && below)
                    return i;
                if (above && at[i] + 89 > H || below && at[i] < 37)
                    half = i; // the other half of the box is beyond the edge of the list
            }
            return half;
        }

        /// <summary>A white line across the whole width of a row, checked at three points.</summary>
        static bool Line(byte[] lum, int from, int to)
        {
            for (int y = Math.Max(0, from); y < Math.Min(H, to); y++)
                if (lum[y * W + 100] > 200 && lum[y * W + 467] > 200 && lum[y * W + 700] > 200)
                    return true;
            return false;
        }

        /// <summary>
        /// True when a row's name, labels and numbers look the same in both pictures. Moving by a fraction of a pixel
        /// already counts as different; a highlight switched on or off behind the text does not.
        /// </summary>
        public static bool SameText(byte[] a, byte[] b, int y)
        {
            int n = 0;
            for (int j = Math.Max(0, y - 2); j < Math.Min(H, y + 52); j++)
            {
                if (j < y + 27)
                    n += Changed(a, b, j * W + NameX, NameW);
                n += Changed(a, b, j * W + PosX - 4, W - PosX + 4);
                if (n > 10)
                    return false;
            }
            return true;
        }

        /// <summary>How many of these pixels are clearly different in the two pictures.</summary>
        static int Changed(byte[] a, byte[] b, int at, int count)
        {
            int n = 0;
            for (int i = at; i < at + count; i++)
            {
                int d = a[i] - b[i];
                if (d > 40 || d < -40)
                    n++;
            }
            return n;
        }

        /// <summary>Whether there is any bright text where the row's name should be. The shortest names have several hundred such pixels.</summary>
        public static bool HasName(byte[] lum, int y)
        {
            int n = 0;
            for (int j = Math.Max(0, y); j < Math.Min(H, y + 26); j++)
                for (int i = NameX; i < NameX + NameW; i++)
                    if (lum[j * W + i] > 200)
                        n++;
            return n >= 150;
        }

        /// <summary>
        /// A fingerprint of the drawn name (FNV-1a over its bright and dark pixels). The same name always gives the same
        /// print, so each one has to go through text recognition only once.
        /// </summary>
        static string NamePrint(byte[] lum, int y)
        {
            ulong h = 14695981039346656037UL;
            int n = 0;
            byte acc = 0;
            for (int j = Math.Max(0, y - 2); j < y + 27; j++)
                for (int i = NameX; i < NameX + NameW; i++)
                {
                    acc = (byte)(acc << 1 | (lum[j * W + i] > 140 ? 1 : 0));
                    if (++n % 8 == 0)
                    {
                        h = (h ^ acc) * 1099511628211UL;
                        acc = 0;
                    }
                }
            return h.ToString("x16");
        }

        /// <summary>Reads a number by comparing it with the digit shapes. -1 when it is not clearly readable.</summary>
        internal static int Number(byte[] lum, int x, int y, int maxDigits)
        {
            foreach (int dy in new[] { 0, 1, -1 }) // the row may be a pixel higher or lower than expected
            {
                int v = 0, n = 0, cx = Ink(lum, x - 3, x + 4, y + dy);
                while (cx >= 0 && n < maxDigits)
                {
                    // Which digit fits best here, and well enough?
                    int best = -1, at = cx;
                    double err = 1, second = 1;
                    for (int d = 0; d < 10; d++)
                    {
                        double e = 1;
                        int here = cx;
                        for (int dx = 0; dx <= (Resized ? 2 : 0); dx++) // softer edges make a digit seem to begin early
                        {
                            double there = Diff(lum, cx + dx, y + dy, Glyphs.Value((char)('0' + d)));
                            if (there < e)
                            {
                                e = there;
                                here = cx + dx;
                            }
                        }
                        if (e < err)
                        {
                            second = err;
                            err = e;
                            best = d;
                            at = here;
                        }
                        else if (e < second)
                            second = e;
                    }
                    if (err >= 0.10 && !(Resized && err < 0.20 && second - err > 0.06))
                        best = -1;
                    cx = at;
                    if (best < 0)
                    {
                        n = 0;
                        break;
                    }
                    v = v * 10 + best;
                    n++;
                    cx += Glyphs.Value((char)('0' + best)).W;
                    cx = Ink(lum, cx, cx + 4, y + dy);
                }
                if (n > 0)
                    return v;
            }
            return -1;
        }

        /// <summary>The first column from the left that has something drawn in it.</summary>
        static int Ink(byte[] lum, int from, int to, int y)
        {
            if (y < 0 || y + 26 > H)
                return -1;
            for (int x = Math.Max(0, from); x < to && x < W; x++)
                for (int j = 0; j < 26; j++)
                    if (lum[(y + j) * W + x] > 70)
                        return x;
            return -1;
        }

        /// <summary>How different the picture is from a digit at this place: 0 the same, 1 completely different.</summary>
        static double Diff(byte[] lum, int x, int y, Glyph g)
        {
            if (y < 0 || y + g.H > H || x + g.W + 1 > W)
                return 1;
            long sum = 0;
            for (int j = 0; j < g.H; j++)
            {
                for (int i = 0; i < g.W; i++)
                    sum += Math.Abs(Math.Max(0, lum[(y + j) * W + x + i] - 32) * 255 / 223 - g.A[j * g.W + i]);
                sum += Math.Max(0, lum[(y + j) * W + x + g.W] - 32); // the column after the digit has to be empty
            }
            return sum / 255.0 / (g.H * (g.W + 1));
        }

        /// <summary>Enlarged, stacked picture of the given rows' names, ready for text recognition.</summary>
        public static byte[] NameSheet(byte[] lum, IList<Row> rows, int scale, bool invert, out int width, out int height, out int band)
        {
            const int top = 5, tall = 36, pad = 12;
            width = NameW * scale + pad * 2;
            band = tall * scale + pad;
            height = band * rows.Count + pad;
            var px = new byte[width * height * 4];
            for (int i = 0; i < px.Length; i++)
                px[i] = i % 4 == 3 || invert ? (byte)255 : (byte)0; // empty background; every fourth value is the opacity
            for (int r = 0; r < rows.Count; r++)
                for (int j = 0; j < tall * scale; j++)
                    for (int i = 0; i < NameW * scale; i++)
                    {
                        // Blend the four nearest pixels, then stretch the contrast.
                        double sx = (i + 0.5) / scale - 0.5, sy = (j + 0.5) / scale - 0.5;
                        int x = (int)Math.Floor(sx), y = (int)Math.Floor(sy);
                        double fx = sx - x, fy = sy - y;
                        int line = rows[r].Y - top + y;
                        double v = (At(lum, line, x) * (1 - fx) + At(lum, line, x + 1) * fx) * (1 - fy)
                                 + (At(lum, line + 1, x) * (1 - fx) + At(lum, line + 1, x + 1) * fx) * fy;
                        v = Math.Max(0, Math.Min(255, (v - 40) * 255 / 215));
                        byte b = (byte)(invert ? 255 - v : v);
                        int o = ((pad + r * band + j) * width + pad + i) * 4;
                        px[o] = px[o + 1] = px[o + 2] = b;
                    }
            return px;
        }

        static double At(byte[] lum, int y, int x)
        {
            x = NameX + Math.Max(0, Math.Min(NameW - 1, x));
            return y < 0 || y >= H ? 0 : lum[y * W + x];
        }
    }

    /// <summary>Reads names with the text recognition that is built into Windows. It works offline; nothing leaves the PC.</summary>
    sealed class NameReader
    {
        readonly OcrEngine engine = OcrEngine.TryCreateFromLanguage(new Language("en-US")) ?? OcrEngine.TryCreateFromUserProfileLanguages();
        public bool Available => engine != null;

        /// <summary>Fills in the Text of the given rows.</summary>
        public void Read(byte[] lum, IList<Row> rows, int scale, bool invert)
        {
            // A name on its own is sometimes overlooked completely ("DENZEL WARD" always was), so a short list is repeated.
            var lines = new List<Row>(rows);
            while (lines.Count < 4)
                lines.AddRange(rows);
            int w, h, band;
            var px = DraftScreen.NameSheet(lum, lines, scale, invert, out w, out h, out band);
            var text = new string[lines.Count];
            using (var writer = new DataWriter())
            {
                writer.WriteBytes(px);
                using (var bmp = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied))
                    // Words come back in any order: sort them from left to right, and by the line they are on.
                    foreach (var word in Wait(engine.RecognizeAsync(bmp)).Lines.SelectMany(l => l.Words).OrderBy(x => x.BoundingRect.X))
                    {
                        int i = (int)((word.BoundingRect.Y + word.BoundingRect.Height / 2 - 12) / band);
                        if (i >= 0 && i < lines.Count)
                            text[i] = (text[i] + " " + word.Text).Trim();
                    }
            }
            foreach (var r in rows)
                r.Text = Enumerable.Range(0, lines.Count).Where(i => lines[i] == r).Select(i => text[i] ?? "").OrderByDescending(t => t.Length).First(); // the most complete reading
        }

        /// <summary>Waits for the answer, since this already runs on a thread of its own.</summary>
        static OcrResult Wait(IAsyncOperation<OcrResult> op)
        {
            using (var done = new ManualResetEvent(false))
            {
                op.Completed = (o, s) => done.Set();
                done.WaitOne();
                return op.GetResults();
            }
        }
    }

    /// <summary>Rows in, players out. Remembers every name it has already worked out.</summary>
    sealed class Identifier
    {
        readonly NameReader reader = new NameReader();
        readonly Dictionary<string, Player[]> known = new Dictionary<string, Player[]>(); // one answer per source
        Matcher[] sources = new Matcher[0]; // usually one, see SaveData.Load
        int[] agree = new int[0];           // how often each of them agreed with the numbers on screen

        public bool CanRead => reader.Available;

        /// <summary>Takes the lists of players that names are looked up in.</summary>
        public void Use(List<List<Player>> lists)
        {
            sources = lists.Select(l => new Matcher(l)).ToArray();
            agree = new int[sources.Length];
            known.Clear();
        }

        /// <summary>Fills in the Player of the given rows, or leaves it empty where nobody fits.</summary>
        public void Identify(byte[] lum, List<Row> rows)
        {
            if (sources.Length == 0)
                return;
            foreach (var r in rows)
                r.Covered = !DraftScreen.HasName(lum, r.Y);
            var open = rows.Where(r => !r.Covered && !known.ContainsKey(r.Id)).ToList();
            // First pass is fast; whatever it can't place gets a bigger, then an inverted, second look.
            foreach (var pass in new[] { new { scale = 2, invert = false }, new { scale = 3, invert = false }, new { scale = 2, invert = true } })
            {
                if (open.Count == 0 || !CanRead)
                    break;
                reader.Read(lum, open, pass.scale, pass.invert);
                foreach (var r in open.ToList())
                {
                    var found = sources.Select(m => m.Find(r.Text, r.Ovr, r.Weight)).ToArray();
                    if (found.All(p => p == null))
                        continue;
                    // With two sources, count which one keeps agreeing with the overalls on screen.
                    for (int i = 0; i < found.Length; i++)
                        if (found[i] != null && found[i].Ovr == r.Ovr)
                            agree[i]++;
                    if (known.Count > 20000)
                        known.Clear();
                    known[r.Id] = found;
                    open.Remove(r);
                }
            }
            foreach (var r in open)
            {
                known[r.Id] = new Player[sources.Length];
                Log.Write("No match for \"" + r.Text + "\" ovr " + r.Ovr + " wt " + r.Weight);
            }
            int use = Array.IndexOf(agree, agree.Max());
            foreach (var r in rows)
            {
                Player[] found;
                r.Player = known.TryGetValue(r.Id, out found) ? found[use] : null;
            }
        }
    }
}
