using System;
using System.Collections.Generic;
using System.Linq;

namespace FantasyDraftHelper
{
    /// <summary>
    /// Turns recognised text plus the overall and weight shown on the same row into one roster player.
    /// Returns null rather than guessing when the evidence doesn't single somebody out.
    /// </summary>
    sealed class Matcher
    {
        readonly List<Player> all;
        readonly Dictionary<string, List<Player>> byKey;

        public Matcher(List<Player> players)
        {
            all = players.Where(p => p.Key.Length > 1).ToList();
            byKey = all.GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.ToList());
        }

        public int Count => all.Count;

        /// <summary>The player with this name, overall and weight (-1 where a number could not be read), or null.</summary>
        public Player Find(string text, int ovr, int weight)
        {
            string key = Clean(text);
            if (key.Length < 3)
                return null;

            // The normal case: the name was read perfectly.
            List<Player> same;
            if (byKey.TryGetValue(key, out same))
                return Pick(same, ovr, weight);

            // Misread or partly read name: the numbers on the row narrow 3,000+ players to a handful.
            if (ovr > 0 && weight > 0)
            {
                var close = all.Where(p => p.Weight == weight && p.Ovr == ovr)
                    .Select(p => new { p, s = Similarity(key, p.Key) }).OrderByDescending(x => x.s).ToList();
                // At least half right, and clearly better than the runner-up.
                if (close.Count > 0 && close[0].s >= 0.5 && (close.Count == 1 || close[0].s - close[1].s >= 0.15))
                    return close[0].p;
            }

            // Numbers unreadable or different: accept only a near-exact, unique name.
            int limit = Math.Max(1, key.Length / 7), best = limit + 1;
            var hits = new List<Player>();
            foreach (var kv in byKey)
            {
                if (Math.Abs(kv.Key.Length - key.Length) > limit)
                    continue;
                int d = Distance(key, kv.Key, best);
                if (d > limit)
                    continue;
                if (d < best)
                {
                    best = d;
                    hits.Clear();
                }
                if (d == best)
                    hits.AddRange(kv.Value);
            }
            return hits.Count == 0 ? null : Pick(hits, ovr, weight);
        }

        /// <summary>Several players of the same name: let the numbers decide. If they can't, any will do as long as all look the same on screen.</summary>
        static Player Pick(List<Player> c, int ovr, int weight)
        {
            if (c.Count == 1)
                return c[0];
            foreach (var test in new Func<Player, bool>[] { p => p.Weight == weight && p.Ovr == ovr, p => p.Weight == weight, p => p.Ovr == ovr })
            {
                var m = c.Where(test).ToList();
                if (m.Count > 0 && m.All(p => Alike(p, m[0])))
                    return m[0];
            }
            return c.All(p => Alike(p, c[0])) ? c[0] : null;
        }

        static bool Alike(Player a, Player b) => a.Age == b.Age && a.Banner == b.Banner;

        /// <summary>
        /// Undoes typical misreadings. The game writes names in capitals only, so a lower-case L is always a misread I
        /// ("III" comes back as "Ill"), and digits are letters.
        /// </summary>
        static string Clean(string s)
        {
            const string read = "l01|!58624", meant = "IOIIISBGZA";
            for (int i = 0; i < read.Length; i++)
                s = s.Replace(read[i], meant[i]);
            return SaveData.KeyOf(s);
        }

        /// <summary>From 0 to 1. Rewards a cleanly read part of a name ("GIBBS" for JAHMYR GIBBS) as well as a slightly wrong whole.</summary>
        static double Similarity(string read, string key)
        {
            double whole = 1 - Distance(read, key, 99) / (double)Math.Max(read.Length, key.Length);
            double part = read.Length >= 3 && (key.StartsWith(read) || read.Length >= 4 && key.Contains(read)) ? 0.5 + 0.5 * read.Length / key.Length : 0;
            return Math.Max(whole, part);
        }

        /// <summary>How many letters have to be changed, added or left out to get from one to the other (Levenshtein). Gives up beyond stopAt.</summary>
        static int Distance(string a, string b, int stopAt)
        {
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++)
                prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                int low = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    cur[j] = Math.Min(Math.Min(prev[j], cur[j - 1]) + 1, prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                    if (cur[j] < low)
                        low = cur[j];
                }
                if (low > stopAt)
                    return low;
                var t = prev;
                prev = cur;
                cur = t;
            }
            return prev[b.Length];
        }
    }
}
