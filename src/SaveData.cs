using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

// Reading players from Madden's own save files. Nothing is ever written to them.

namespace FantasyDraftHelper
{
    /// <summary>A player as found in a roster or franchise save.</summary>
    sealed class Player
    {
        public string Name;
        public string Key;      // letters only, upper case
        public int Age, Ovr, Weight, Height;
        public int Trait = -1;  // development trait: 0 normal, 1 star, 2 superstar, 3 X-Factor; -1 unknown
        public int Years;       // seasons played, 0 for a rookie

        /// <summary>
        /// What the game shows: 0 hidden, 1 normal, 2 star, 3 superstar, 4 X-Factor. A rookie with a better than normal
        /// trait is shown as hidden, exactly as in the game, so nothing is given away.
        /// </summary>
        public int Banner => Trait < 0 ? -1 : Trait > 0 && Years == 0 ? 0 : Math.Min(Trait, 3) + 1;

        // For the log and the self-checks.
        static readonly string[] names = { "hidden", "normal", "star", "superstar", "X-Factor" };
        public override string ToString() => Name + " (age " + Age + ", " + (Banner < 0 ? "trait unknown" : names[Banner]) + ", ovr " + Ovr + ", " + Weight + " lb)";
    }

    /// <summary>
    /// Reads names, ages and development traits from the local Madden save folder. Files are opened read-only and shared, so the
    /// game can keep writing to them.
    ///
    /// Two kinds of file matter: ROSTER-* (the players as EA delivers them) and CAREER-* (franchises, in which players
    /// have grown older and may have been edited).
    /// </summary>
    static class SaveData
    {
        const int WeightBase = 160; // both file types store weight as pounds over 160

        /// <summary>
        /// Madden NFL 27\saves in the user's documents. Windows knows where those are, even if they were moved to another
        /// drive or to OneDrive. If the saves are not there, the other usual places are tried.
        /// </summary>
        public static string Folder
        {
            get
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string cloud = Environment.GetEnvironmentVariable("OneDrive");
                var places = new List<string> { Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Path.Combine(home, "Documents") };
                if (!string.IsNullOrEmpty(cloud))
                    places.Add(Path.Combine(cloud, "Documents"));
                var folders = places.Select(p => Path.Combine(p, "Madden NFL 27", "saves")).ToList();
                return folders.FirstOrDefault(f => Directory.Exists(f) && Directory.EnumerateFiles(f, "ROSTER-*").Any()) ?? folders[0];
            }
        }

        /// <summary>Matching files in that folder, newest first.</summary>
        internal static List<FileInfo> Files(string pattern)
        {
            var d = new DirectoryInfo(Folder);
            return d.Exists ? d.GetFiles(pattern).OrderByDescending(f => f.LastWriteTimeUtc).ToList() : new List<FileInfo>();
        }

        /// <summary>Changes when a different roster or franchise should be read. Routine autosaves don't count: ages stay put.</summary>
        public static string Stamp()
        {
            var rosters = Files("ROSTER-*").Select(f => f.Name + f.LastWriteTimeUtc.Ticks);
            return string.Join("|", rosters.Concat(Files("CAREER-*").Take(1).Select(f => f.Name)));
        }

        /// <summary>True while the game may still be busy with a file we want. Reading then could get in its way.</summary>
        public static bool JustWritten()
        {
            return Files("ROSTER-*").Concat(Files("CAREER-*").Take(1)).Any(f => Math.Abs((DateTime.UtcNow - f.LastWriteTimeUtc).TotalSeconds) < 4);
        }

        /// <summary>
        /// Usually one list. Two (newest franchise, then roster) when they disagree about ages, which means the newest
        /// save is in a later season and may or may not be the franchise on screen; the caller decides from what it sees.
        /// </summary>
        public static List<List<Player>> Load(out string summary)
        {
            var rosters = new List<KeyValuePair<string, List<Player>>>();
            foreach (var f in Files("ROSTER-*"))
                try
                {
                    rosters.Add(new KeyValuePair<string, List<Player>>(f.Name, ReadRoster(Unpack(f.FullName))));
                }
                catch (Exception e) { Log.Write("Could not read " + f.Name + ": " + e.Message); }
            if (rosters.Count == 0)
            {
                summary = "No roster file found in " + Folder;
                return new List<List<Player>>();
            }

            // The newest franchise save, compared with every roster to find the one it was started from.
            var best = rosters[0];
            var career = Files("CAREER-*").FirstOrDefault();
            if (career != null)
                try
                {
                    var data = Unpack(career.FullName);
                    List<Player> chosen = null;
                    double top = -1;
                    foreach (var r in rosters)
                    {
                        double agree;
                        var list = ReadFranchise(data, r.Value, out agree);
                        if (list != null && agree > top)
                        {
                            top = agree;
                            chosen = list;
                            best = r;
                        }
                    }
                    if (chosen != null && top >= 0.9)
                    {
                        // Ages agree: use the franchise, and the roster for anybody who is missing from it.
                        var known = new HashSet<string>(chosen.Select(p => p.Key));
                        var extra = best.Value.Where(p => !known.Contains(p.Key)).ToList();
                        summary = chosen.Count + " players from " + career.Name + ", " + extra.Count + " more from " + best.Key;
                        return new List<List<Player>> { chosen.Concat(extra).ToList() };
                    }
                    if (chosen != null)
                    {
                        summary = chosen.Count + " players from " + career.Name + " (later season), " + best.Value.Count + " from " + best.Key;
                        return new List<List<Player>> { chosen, best.Value };
                    }
                    Log.Write(career.Name + " has an unfamiliar layout, using the roster only");
                }
                catch (Exception e) { Log.Write("Could not read " + career.Name + ": " + e.Message); }
            summary = best.Value.Count + " players from " + best.Key;
            return new List<List<Player>> { best.Value };
        }

        /// <summary>
        /// Opens a save file and unpacks its contents. Layout: "FBCHUNKS", version (2 bytes), header size, data size and
        /// packed size (4 bytes each), the header, then the data as a zlib stream.
        /// </summary>
        internal static byte[] Unpack(string path)
        {
            byte[] raw;
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                raw = new byte[f.Length];
                int n = 0, r;
                while (n < raw.Length && (r = f.Read(raw, n, raw.Length - n)) > 0)
                    n += r;
            }
            if (raw.Length < 32 || Encoding.ASCII.GetString(raw, 0, 8) != "FBCHUNKS")
                throw new InvalidDataException("not a Madden save");
            int start = 18 + BitConverter.ToInt32(raw, 10);
            using (var ms = new MemoryStream(raw, start + 2, raw.Length - start - 2)) // skip the 2-byte zlib header
            using (var z = new DeflateStream(ms, CompressionMode.Decompress))
            using (var o = new MemoryStream())
            {
                z.CopyTo(o);
                return o.ToArray();
            }
        }

        /// <summary>A name reduced to its plain letters in upper case, so that accents, dots and spaces make no difference.</summary>
        public static string KeyOf(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s.Normalize(NormalizationForm.FormD))
            {
                char u = char.ToUpperInvariant(c);
                if (u >= 'A' && u <= 'Z')
                    sb.Append(u);
            }
            return sb.ToString();
        }

        static Player Make(string first, string last, int age, int ovr, int weight, int height, int trait, int years)
        {
            var name = (first + " " + last).Trim();
            return new Player
            {
                Name = name, Key = KeyOf(name), Age = age, Ovr = ovr, Weight = weight + WeightBase, Height = height, Trait = trait, Years = years
            };
        }

        // ---- Roster: EA's tagged "TDF" format. Every value has a name of four letters, packed into 3 bytes, and a 1-byte type. ----

        internal static List<Player> ReadRoster(byte[] b)
        {
            var list = new List<Player>();
            var r = new Tdf(b);
            r.OnPlayer = d => list.Add(Make(
                S(d, "PFNA"), S(d, "PLNA"),                             // first and last name
                I(d, "PAGE"), I(d, "POVR"), I(d, "PWGT"), I(d, "PHGT"), // age, overall, weight, height
                I(d, "PROL"), I(d, "PYRP")));                           // development trait, years as a professional
            r.ReadAll();
            if (list.Count < 500)
                throw new InvalidDataException("only " + list.Count + " players found");
            return list;
        }

        // A number or a text from a player's record; 0 or empty when it is not there.
        static int I(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v is long ? (int)(long)v : 0;
        }
        static string S(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) ? v as string ?? "" : "";
        }

        /// <summary>Walks through a TDF file from beginning to end and hands over every player record on the way.</summary>
        sealed class Tdf
        {
            readonly byte[] b;
            int p; // position in the file
            public Action<Dictionary<string, object>> OnPlayer;

            public Tdf(byte[] data)
            {
                b = data;
            }

            public void ReadAll()
            {
                while (p < b.Length)
                {
                    var tag = Tag();
                    Value(b[p++], tag);
                }
            }

            /// <summary>Four letters of 6 bits each.</summary>
            string Tag()
            {
                int v = (b[p] << 16) | (b[p + 1] << 8) | b[p + 2];
                p += 3;
                var c = new char[4];
                for (int i = 0; i < 4; i++)
                    c[i] = (char)(((v >> (18 - 6 * i)) & 0x3F) + 32);
                return new string(c);
            }

            /// <summary>A whole number of any length: 6 bits and the sign in the first byte, 7 in each one after it, as long as the top bit is set.</summary>
            long VarInt()
            {
                byte x = b[p++];
                bool neg = (x & 0x40) != 0;
                long v = x & 0x3F;
                int s = 6;
                while ((x & 0x80) != 0)
                {
                    x = b[p++];
                    v |= (long)(x & 0x7F) << s;
                    s += 7;
                }
                return neg ? -v : v;
            }

            object Value(int type, string tag)
            {
                switch (type)
                {
                    case 0:  // number
                    case 11: // time
                        return VarInt();
                    case 1: // text
                        {
                            int n = (int)VarInt();
                            var s = Encoding.UTF8.GetString(b, p, Math.Max(0, n - 1));
                            p += n;
                            return s;
                        }
                    case 2: // raw data
                        {
                            int n = (int)VarInt();
                            p += n;
                            return null;
                        }
                    case 3: // record: named values up to a zero byte
                        {
                            var d = new Dictionary<string, object>();
                            while (b[p] != 0)
                            {
                                var t = Tag();
                                d[t] = Value(b[p++], t);
                            }
                            p++;
                            return d;
                        }
                    case 4: // list; the one called PLAY holds the players
                        {
                            int et = b[p++], n = (int)VarInt();
                            for (int i = 0; i < n; i++)
                            {
                                var v = Value(et, tag);
                                if (tag == "PLAY" && v is Dictionary<string, object>)
                                    OnPlayer((Dictionary<string, object>)v);
                            }
                            return null;
                        }
                    case 5: // table of keys and values
                        {
                            int kt = b[p++], vt = b[p++], n = (int)VarInt();
                            for (int i = 0; i < n; i++)
                            {
                                Value(kt, "");
                                Value(vt, "");
                            }
                            return null;
                        }
                    case 10: // decimal number
                        p += 4;
                        return null;
                    default:
                        throw new InvalidDataException("unknown field type " + type);
                }
            }
        }

        // ---- Franchise save: many tables of packed bits, without any description of what is where. Find the Player table,
        //      then find out which bits hold the age, overall, weight and height by comparing with the roster, where those
        //      are known. That way a game update that moves fields around doesn't silently break ages. ----

        /// <summary>Four bytes as a number, highest first.</summary>
        internal static uint U(byte[] b, int o) => (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]);

        /// <summary>
        /// The players of a franchise, or null when its layout is not understood. ageAgreement: the share of players who
        /// are as old as in the roster; low when the franchise is some seasons in.
        /// </summary>
        internal static List<Player> ReadFranchise(byte[] b, List<Player> roster, out double ageAgreement)
        {
            ageAgreement = 0;
            int t = FindPlayerTable(b);
            if (t < 0)
                return null;

            // The table's header: where its texts begin, its size, words per record, records, fields per record, its own length.
            int h = t + 0xC8, table1 = (int)U(b, h + 4), total = (int)U(b, h + 8), words = (int)U(b, h + 12);
            int cap = (int)U(b, h + 16), members = (int)U(b, h + 20), hdr = (int)U(b, h + 24);
            if (words < 8 || words > 1000 || cap < 100 || cap > 50000 || members < 8 || members > 5000 || h + (long)total > b.Length)
                return null;
            int rec0 = h + hdr * 4, recSize = words * 4, str0 = h + table1, per = (total - table1) / cap;
            const int FirstAt = 0, LastAt = 43; // first and last name within a record's texts

            // Players whose name exists only once in the roster can be paired up safely.
            var single = roster.GroupBy(p => p.Key).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());
            var pairs = new List<KeyValuePair<int, Player>>();
            var names = new string[cap][];
            for (int i = 0; i < cap; i++)
            {
                int s = str0 + i * per;
                if (s + per > b.Length)
                    break;
                string first = Z(b, s + FirstAt, 17), last = Z(b, s + LastAt, 21);
                if (last.Length == 0)
                    continue;
                names[i] = new[] { first, last };
                Player m;
                if (single.TryGetValue(KeyOf(first + last), out m))
                    pairs.Add(new KeyValuePair<int, Player>(i, m));
            }
            if (pairs.Count < roster.Count / 2)
                return null;

            // Where each field begins, in bits. Its length follows from the beginning of the next one.
            var off = new int[members];
            for (int i = 0; i < members; i++)
                off[i] = (int)U(b, h + 32 + i * 4);
            Array.Sort(off);
            var fields = new List<int[]>();
            for (int i = 0; i < members; i++)
            {
                int len = (i + 1 < members ? off[i + 1] : recSize * 8) - off[i];
                if (len >= 2 && len <= 8 && off[i] / 32 < words)
                    fields.Add(new[] { off[i], len });
            }
            Func<int, int[], int> get = (rec, f) => (int)((U(b, rec0 + rec * recSize + f[0] / 32 * 4) >> (f[0] % 32)) & ((1u << f[1]) - 1));
            // The field that has the wanted value for the most players, and for what share of them.
            Func<Func<Player, int>, KeyValuePair<int[], double>> locate = want =>
            {
                int[] bestF = null;
                int bestN = -1;
                foreach (var f in fields)
                {
                    if (f[1] < 5)
                        continue;
                    int n = 0;
                    foreach (var x in pairs)
                        if (get(x.Key, f) == want(x.Value))
                            n++;
                    if (n > bestN)
                    {
                        bestN = n;
                        bestF = f;
                    }
                }
                return new KeyValuePair<int[], double>(bestF, bestN / (double)pairs.Count);
            };
            var age = locate(p => p.Age);
            var ovr = locate(p => p.Ovr);
            var wt = locate(p => p.Weight - WeightBase);
            var ht = locate(p => p.Height);
            ageAgreement = age.Value;

            // N seasons in, everybody is N years older than the roster says and overalls have drifted.
            int later = 0;
            for (int years = 1; years <= 12 && age.Value < 0.9; years++)
            {
                int n = years;
                var a = locate(p => p.Age + n);
                if (a.Value > age.Value)
                {
                    age = a;
                    later = n;
                }
            }
            if (ovr.Value < 0.6)
                ovr = Closest(fields, pairs, get);
            if (age.Value < 0.9 || ovr.Key == null || wt.Value < 0.8)
                return null;

            // Four in five players are "normal", so the trait field has to fit those and the others equally well.
            var plain = pairs.Where(x => x.Value.Trait == 0).ToList();
            var special = pairs.Where(x => x.Value.Trait > 0).ToList();
            int[] trait = null;
            double fit = 0.6;
            foreach (var f in fields)
                if (f[1] <= 4 && special.Count > 0)
                {
                    double s = Math.Min(
                        plain.Count(x => get(x.Key, f) == 0) / (double)plain.Count,
                        special.Count(x => get(x.Key, f) == x.Value.Trait) / (double)special.Count);
                    if (s > fit)
                    {
                        fit = s;
                        trait = f;
                    }
                }
            var pro = locate(p => p.Years + later);
            if (pro.Value < 0.9)
                pro = new KeyValuePair<int[], double>(null, 0);
            if (trait == null || pro.Key == null)
                Log.Write("Traits not found in the franchise save, using the roster's");

            // Everything is known now: read all records.
            bool own = trait != null && pro.Key != null;
            var list = new List<Player>();
            for (int i = 0; i < cap; i++)
            {
                if (names[i] == null)
                    continue;
                int a = get(i, age.Key);
                if (a < 18 || a > 55)
                    continue; // an unused record
                Player known;
                single.TryGetValue(KeyOf(names[i][0] + names[i][1]), out known);
                list.Add(Make(names[i][0], names[i][1], a, get(i, ovr.Key), get(i, wt.Key), get(i, ht.Key),
                    own ? get(i, trait) : known != null ? known.Trait : -1,
                    own ? get(i, pro.Key) : known != null ? known.Years : 1));
            }
            return list;
        }

        /// <summary>The 7-bit field that is closest to the roster's overalls, for franchises in which they have changed.</summary>
        static KeyValuePair<int[], double> Closest(List<int[]> fields, List<KeyValuePair<int, Player>> pairs, Func<int, int[], int> get)
        {
            int[] best = null;
            double low = double.MaxValue;
            foreach (var f in fields)
            {
                if (f[1] != 7)
                    continue;
                double sum = 0;
                foreach (var x in pairs)
                    sum += Math.Abs(get(x.Key, f) - x.Value.Ovr);
                if (sum < low)
                {
                    low = sum;
                    best = f;
                }
            }
            return new KeyValuePair<int[], double>(low / pairs.Count < 8 ? best : null, 1);
        }

        /// <summary>Position of the Player table: its name, padded with zeros to 128 bytes, followed by the table's fixed id.</summary>
        internal static int FindPlayerTable(byte[] b)
        {
            for (int i = 1; i + 0x200 < b.Length; i++)
            {
                if (b[i] != 'P' || b[i + 1] != 'l' || b[i + 2] != 'a' || b[i + 3] != 'y' || b[i + 4] != 'e' || b[i + 5] != 'r' || b[i + 6] != 0)
                    continue;
                if (U(b, i + 0x84) == 0x60237D16 && U(b, i + 0xC8) == 0x42534654)
                    return i;
            }
            return -1;
        }

        /// <summary>A text that ends at the first zero byte.</summary>
        internal static string Z(byte[] b, int o, int max)
        {
            int e = o;
            while (e < o + max && e < b.Length && b[e] != 0)
                e++;
            return Encoding.UTF8.GetString(b, o, e - o);
        }
    }
}
