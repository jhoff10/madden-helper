using System;
using System.Collections.Generic;
using System.Linq;

namespace FantasyDraftHelper
{
    /// <summary>One place on the draft list, and what is known about the player on it.</summary>
    sealed class Entry
    {
        public Player Player;
        public int Ovr = -1, Weight = -1; // the numbers on the row, used to notice that somebody else is there now
        public bool Known;                // reading is finished, with or without a match
        public bool Covered;              // no name visible, for example because a menu is open over the row
        public bool Asked;                // the name is being read at the moment
        public bool Checked;              // the numbers were compared since the row last came into view
        public int Missing, Tries, Odd;   // pictures in which the row was not found / not readable / showed other numbers

        /// <summary>A copy for a row that is not in view yet. Its numbers are checked as soon as it is.</summary>
        public Entry Again() => new Entry { Player = Player, Ovr = Ovr, Weight = Weight, Known = true };
    }

    /// <summary>An age to draw: which one, and the height of its row's label in the next picture.</summary>
    struct Placed
    {
        public Entry Entry;
        public double Y;
    }

    /// <summary>Rows whose names have to be read. A helper thread answers later, so following the list never has to wait.</summary>
    sealed class Question
    {
        public byte[] Lum;      // the picture
        public List<Row> Rows;  // the rows to read in it
        public List<int> Index; // which places on the list those are
        public int Round;       // answers from an earlier round are ignored
    }

    /// <summary>
    /// Follows the list picture by picture and says where every age belongs in the next one.
    ///
    /// The game moves the list by whole rows, always along the same curve. With the controller, the white box around the
    /// selected row jumps one picture before the list starts to move. That is enough to draw each age where its row is
    /// going to be. The mouse gives no such sign, so there the ages set off one picture late and catch up on the way.
    ///
    /// Smoothness comes first: the ages have a glide of their own that never jumps. When the game itself stutters they are
    /// not pulled along with it but drift back into step over the next few pictures. Only when the list does something
    /// that cannot be followed (another filter, a menu) is nothing shown until it is still again.
    ///
    /// Units: heights are pixels of the 1920x1080 layout. Progress along the curve is counted in "frames" of 1/60 s,
    /// whatever the refresh rate of the screen; Unit says how many of those pass per picture.
    /// </summary>
    sealed class Follower
    {
        /// <summary>Distance between two rows.</summary>
        public const int Pitch = DraftScreen.Pitch;
        /// <summary>One frame of the curve, in milliseconds.</summary>
        public const double FrameMs = 1000 / 60.0;

        const int H = DraftScreen.H;
        const int BoxY = 371;  // label height of the selected row when the list is at rest
        const int TopY = 39;   // label height of the first row at the very top of the list
        const int RestY = 17;  // label height of the first visible row at rest anywhere else

        const double Steps = 30, Power = 4.75; // length and shape of the curve, measured from a recording of the game
        const double Close = 1.3;  // up to this many pixels off counts as "on the curve"
        const double Small = 10;   // up to this much is tolerated as a hiccup of the game
        const double Loose = 26;   // up to this much is tolerated for a few pictures only
        const double Drift = 0.25; // how quickly the ages catch up, in frames per frame

        /// <summary>Share of a scroll step (0 to 1) that is done this many frames after the box jumped.</summary>
        public static double Curve(double n) => n <= 0 ? 0 : n >= Steps ? 1 : 1 - Math.Pow(1 - n / Steps, Power);

        /// <summary>One movement of the list: from where, how far, and since when.</summary>
        struct Course
        {
            public double From, Distance, Began;
            public double Shift; // correction in frames when the game turns out to be a little early or late
            public bool Moving;
            public double Goal => From + Distance;
        }

        // ---- the players ----
        readonly Action<Question> ask;
        readonly Dictionary<int, Entry> list = new Dictionary<int, Entry>(); // by place, counted from wherever following began
        readonly HashSet<int> changed = new HashSet<int>();                  // places whose text changed and has to be read again
        readonly Dictionary<Player, Entry> after = new Dictionary<Player, Entry>();  // who comes after whom, as seen so far
        readonly Dictionary<Player, Entry> before = new Dictionary<Player, Entry>(); // and who comes before whom
        bool trusted; // that remembered order fits the list on screen
        int round;

        // ---- the movement of the list ----
        readonly byte[] still = new byte[DraftScreen.W * H]; // the list as it looked at rest
        bool haveStill, locked, guessed;                     // guessed: the current course was worked out from the movement alone
        Course course, prior;                                // prior: the course before the last guess
        double scroll, priorScroll;                          // how far the list is scrolled now
        double zero;                                         // label height of place 0 at scroll 0
        double top = double.NaN, bottom = double.NaN;        // ends of the list, once they have been seen
        double lastOff, lastOffset, lastBox = double.NaN, lastFirst = double.NaN, lastTime, pictures;
        int calm, creep, stuck, rough;                       // for how many pictures something has been going on
        readonly List<KeyValuePair<double, List<double>>> trail = new List<KeyValuePair<double, List<double>>>(); // the last few pictures: when, and where the rows were

        // ---- the glide of the ages themselves ----
        double glideFrom, glideDistance, glideBegan, lead, pace;
        int far;

        /// <summary>Time between two pictures of the screen, in milliseconds.</summary>
        public readonly double Refresh;
        /// <summary>Frames of the curve per picture: 1 on a 60 Hz screen, 0.5 at 120 Hz.</summary>
        public readonly double Unit;

        /// <summary>The list is being followed.</summary>
        public bool Locked => locked;
        public bool Moving => locked && course.Moving;
        /// <summary>Rows found in the newest picture.</summary>
        public int Labels { get; private set; }
        /// <summary>How often following had to be given up, and why the last time.</summary>
        public int Lost { get; private set; }
        public string Why { get; private set; }
        /// <summary>Scroll steps announced by the selection box so far.</summary>
        public int Begun { get; private set; }
        /// <summary>How many pictures after the newest one a drawing appears on screen.</summary>
        public int Ahead = 1;
        /// <summary>How far the ages were from their rows in the newest picture.</summary>
        public double Misfit { get; private set; }

        public Follower(Action<Question> ask, double refreshMs = FrameMs)
        {
            this.ask = ask;
            Refresh = refreshMs;
            Unit = refreshMs / FrameMs;
        }

        /// <summary>Stop showing anything until the list can be followed again.</summary>
        public void Unlock(string why)
        {
            if (locked)
            {
                Lost++;
                Why = why;
            }
            locked = haveStill = trusted = guessed = false;
            course = new Course();
            calm = far = 0;
            pace = 0;
            list.Clear();
            changed.Clear();
            round++;
            top = bottom = double.NaN;
        }

        /// <summary>The list has gone from the screen.</summary>
        public void Reset()
        {
            Unlock("left");
            lastBox = lastFirst = double.NaN;
            Labels = 0;
            trail.Clear();
        }

        /// <summary>Other players were loaded: read all names again. What is on screen stays there meanwhile.</summary>
        public void Reread()
        {
            round++;
            after.Clear();
            before.Clear();
            trusted = false;
            foreach (int k in list.Keys.ToList())
            {
                var e = list[k];
                if (!InView(k) || !e.Known)
                {
                    list.Remove(k);
                    continue;
                }
                e.Asked = false;
                changed.Add(k);
            }
        }

        // ---- where things are at a given time ----

        // Times are rounded to whole pictures first, which takes out the jitter of the clock.
        double FramesAt(double time) => Math.Round((time - course.Began) / Refresh) * Unit + course.Shift;
        double ScrollAt(double n) => course.From + course.Distance * Curve(n);
        double GlideFrames(double time) => Math.Round((time - glideBegan) / Refresh) * Unit + lead;
        double GlideAt(double time) => course.Moving ? glideFrom + glideDistance * Curve(GlideFrames(time)) : scroll;

        /// <summary>How long something may go on, given in pictures at 60 Hz.</summary>
        double For(double count) => count / Unit;

        /// <summary>
        /// Takes the newest picture, which was shown at the given time (ms). mouse: the mouse was used just now, so the
        /// box may move without the list, and the list without the box.
        /// </summary>
        public void See(byte[] lum, double time, bool mouse)
        {
            var at = DraftScreen.FindLabels(lum);
            Labels = at.Count;
            if (at.Count == 0)
            {
                lastTime = time;
                if (locked)
                    Unlock("no rows");
                lastBox = lastFirst = double.NaN;
                trail.Clear();
                return;
            }

            // Where exactly are the rows, and has the selection box just jumped to a neighbouring one?
            var y = at.Select(a => DraftScreen.Centre(lum, a)).ToList();
            int boxed = DraftScreen.Boxed(lum, at);
            double box = boxed < 0 ? double.NaN : y[boxed];
            if (Repeated(y, box, time))
                return;
            pictures = Math.Max(1, Math.Round((time - lastTime) / Refresh));
            lastTime = time;
            double jump = Math.Abs(box - lastBox);
            bool cue = !mouse && jump > 60 && jump < 200 && pictures * Unit < 5;
            lastBox = box;
            trail.Add(new KeyValuePair<double, List<double>>(time, y));
            if (trail.Count > For(7))
                trail.RemoveAt(0);

            bool begun = false;
            if (locked && cue && Math.Abs(Off(y, course.Moving ? ScrollAt(FramesAt(time)) : scroll)) > Close)
                begun = Overlooked(y, time, box, false); // the step began in a picture that was missed
            if (locked && !begun)
                Compare(lum, at, y, time, cue, mouse);
            if (!locked)
            {
                Search(lum, y, cue);
                if (!locked)
                    return;
            }
            if (cue)
                Begun++;
            if (cue && !begun)
                Begin(box, time);

            // If the ages are behind or ahead of the list, let them catch up a little with every picture.
            if (course.Moving)
                lead += Math.Max(-Drift * Unit, Math.Min(Drift * Unit, FramesAt(time) - GlideFrames(time)));
            if (Graceful(y, time, mouse || guessed))
                Read(lum, at, y);
        }

        /// <summary>
        /// On a fast screen the game may not have a new picture ready every time, so that the list seems to stop for a
        /// moment. Such a repeated picture says nothing about the movement and is skipped, while the ages glide on.
        /// </summary>
        bool Repeated(List<double> y, double box, double time)
        {
            if (Unit > 0.9 || !Moving || trail.Count == 0 || time - lastTime > 2.5 * FrameMs || !box.Equals(lastBox))
                return false;
            var before = trail[trail.Count - 1].Value;
            return before.Count == y.Count && !y.Where((v, i) => Math.Abs(v - before[i]) > 0.02).Any();
        }

        /// <summary>
        /// The last word before anything is drawn: the ages may glide, or they may go. They never lunge, turn round
        /// without the list, or stay out of place.
        /// </summary>
        bool Graceful(List<double> y, double time, bool unsure)
        {
            double next = course.Moving ? (GlideAt(time + Refresh) - GlideAt(time)) / Unit : 0; // pixels per frame
            double change = Math.Abs(next - pace);
            bool turning = pace * next < -9 && Math.Abs(next) > 3;
            bool wild = Math.Abs(next) > 60 || unsure && (change > 45 || turning);
            pace = next;
            Misfit = Math.Abs(Off(y, GlideAt(time)));
            far = Misfit > 30 ? far + 1 : 0;
            if (!wild && far < For(4))
                return true;
            Unlock(wild ? "too fast to follow" : "too far off");
            lastFirst = y[0];
            return false;
        }

        /// <summary>Not following yet: start when the list has been still for a moment, or right away when the box announces a step.</summary>
        void Search(byte[] lum, List<double> y, bool cue)
        {
            double moved = Wrap(y[0] - lastFirst);
            lastFirst = y[0];
            calm = Math.Abs(moved) < 0.3 ? calm + 1 : 0;
            if (calm < For(4) && !cue)
                return;
            locked = true;
            course = new Course();
            scroll = 0;
            zero = Middle(y.Select(v => v - Pitch * Math.Round((v - y[0]) / Pitch)));
            lastOff = 0;
            creep = stuck = rough = 0;
            if (!cue)
                Settle(lum);
        }

        /// <summary>The list is at rest: remember how it looks, and whether this is its very top.</summary>
        void Settle(byte[] lum)
        {
            if (Math.Abs(Wrap(zero - scroll - TopY)) < 1.6)
                top = scroll;
            Buffer.BlockCopy(lum, 0, still, 0, still.Length);
            haveStill = true;
        }

        /// <summary>Keeps a destination within the ends of the list, as far as they are known.</summary>
        double Rest(double s)
        {
            if (!double.IsNaN(top))
                s = Math.Max(top, s);
            if (!double.IsNaN(bottom))
                s = Math.Min(bottom, s);
            return s;
        }

        /// <summary>The box has moved to another row: the list follows from the next picture on, until that row sits on the fixed line.</summary>
        void Begin(double box, double time)
        {
            double target = Rest(zero + Pitch * Math.Round((box + scroll - zero) / Pitch) - BoxY);
            if (Math.Abs(target - scroll) < 1.5)
                return;
            guessed = false;
            Set(scroll, target, time, time);
        }

        /// <summary>The list is on its way to a new place, and the ages set off for it from wherever they are now: never a jump.</summary>
        void Set(double from, double goal, double began, double time)
        {
            glideFrom = GlideAt(time);
            glideDistance = goal - glideFrom;
            glideBegan = time;
            lead = (1 - Ahead) * Unit;
            course = new Course { From = from, Distance = goal - from, Began = began, Moving = true };
            lastOff = 0;
            stuck = rough = 0;
            haveStill = false;
            scroll = ScrollAt(FramesAt(time));
        }

        /// <summary>
        /// The list has set off without being announced. From how far it has come, work out when it started and where it is
        /// going: try the possible starts and destinations, and keep the one that explains the last few pictures best.
        /// </summary>
        bool Overlooked(List<double> y, double time, double box, bool mouse)
        {
            var was = course;
            double rested = scroll;
            bool again = guessed && course.Moving && FramesAt(time) <= 5;
            if (again)
            {
                was = prior; // the first guess was wrong: think again from the state before it
                rested = priorScroll;
            }

            double least = 3, start = 0, goal = 0;
            int late = 0;
            double most = again ? FramesAt(time) / Unit + 1 : Math.Min(For(4), pictures + (mouse ? 0 : -1)); // pictures since the start, at most
            int reach = mouse ? 4 : 1;                                                                       // rows per step, at most
            for (int j = 1; j <= most; j++)
            {
                double began = time - j * Refresh;
                double s = was.Moving ? was.From + was.Distance * Curve(Math.Round((began - was.Began) / Refresh) * Unit + was.Shift) : rested;
                double target = was.Moving ? was.Goal : rested;
                double even = target + Wrap(zero - target - RestY); // the regular resting place there; differs only at the very top of the list
                for (int row = -reach; row <= reach; row++)
                    for (int end = 0; end < 2; end++) // 1: the very top of the list, where the rows sit lower
                    {
                        if (row == 0 && !mouse || end == 1 && (row > 0 || !double.IsNaN(top)))
                            continue;
                        double rest = Rest(even + row * Pitch - (end == 1 ? TopY - RestY : 0));
                        if (Math.Abs(rest - s) < 1.5)
                            continue;

                        double worst = 0;
                        foreach (var p in trail)
                        {
                            double n = Math.Round((p.Key - began) / Refresh);
                            if (n >= 1)
                                worst = Math.Max(worst, Math.Abs(Off(p.Value, s + (rest - s) * Curve(n * Unit))));
                        }
                        if (worst > Close * 1.5)
                            continue;

                        // With the controller, the box has to be on the row that is on its way to the fixed line.
                        double now = s + (rest - s) * Curve(j * Unit);
                        if (!mouse && Math.Abs(zero + Pitch * Math.Round((rest + BoxY - zero) / Pitch) - now - box) > 8)
                            continue;

                        double cost = worst + 0.25 * Math.Abs(row) + 0.4 * end + 0.2 * (j - 1) * Unit; // when in doubt, the simplest explanation
                        if (cost < least)
                        {
                            least = cost;
                            start = s;
                            goal = rest;
                            late = j;
                        }
                    }
            }
            if (late == 0)
                return false;
            if (!again)
            {
                prior = course;
                priorScroll = scroll;
            }
            Set(start, goal, time - late * Refresh, time);
            guessed = true;
            return true;
        }

        /// <summary>
        /// Does the picture show what the curve says? Small irregularities of the game (a picture repeated, a picture
        /// skipped) are allowed for.
        /// </summary>
        void Compare(byte[] lum, List<int> at, List<double> y, double time, bool cue, bool mouse)
        {
            if (!course.Moving)
            {
                CompareAtRest(lum, at, y, time, cue, mouse);
                return;
            }

            // Is the list where it should be now, or where it should be a picture or two earlier or later?
            double n = FramesAt(time), best = 0, least = double.MaxValue;
            for (int step = 0; step <= Math.Ceiling(For(2)); step++)
                foreach (int k in step == 0 ? new[] { 0 } : new[] { -step, step })
                {
                    double r = Math.Abs(Off(y, ScrollAt(n + k * Unit)));
                    if (r < least - 0.6)
                    {
                        least = r;
                        best = k * Unit;
                    }
                }

            if (least > Close)
            {
                double shorter = course.Goal + Pitch - (TopY - RestY); // near the very top a step is shorter than a row
                if (course.Distance < 0 && n <= 4 && Math.Abs(Off(y, course.From + (shorter - course.From) * Curve(n))) < Close)
                {
                    course.Distance = shorter - course.From;
                    glideDistance = shorter - glideFrom;
                    top = shorter;
                    best = 0;
                }
                else if (mouse && Overlooked(y, time, double.NaN, true))
                    return;
                else if (least <= Small || least <= Loose && ++rough <= For(4))
                {
                    Land(n, n, null); // a hiccup: keep gliding
                    return;
                }
                else
                {
                    Unlock("off the curve by " + least.ToString("0.0"));
                    lastFirst = y[0];
                    return;
                }
            }
            else
                rough = 0;

            // The box jumped but the list stays where it was: this is the end of the list. Glide back.
            if (n >= 2 && n < 8 && Math.Abs(course.Distance) > 20 && Math.Abs(Off(y, course.From)) < 0.4)
            {
                if (++stuck >= For(3))
                {
                    double here = course.From;
                    if (!mouse && course.Distance > 0)
                        bottom = here;
                    else if (!mouse)
                        top = here;
                    scroll = here;
                    Set(here, here, time, time);
                    return;
                }
            }
            else
                stuck = 0;

            // Early or late twice in a row is no hiccup any more: move the clock.
            if (best != 0 && best == lastOff)
            {
                course.Shift += best;
                n += best;
                best = 0;
            }
            lastOff = best;
            Land(n, n + best, lum);
        }

        void CompareAtRest(byte[] lum, List<int> at, List<double> y, double time, bool cue, bool mouse)
        {
            double r = Off(y, scroll);
            if (Math.Abs(r) > Close)
            {
                if (mouse && Overlooked(y, time, double.NaN, true))
                    return;
                if (Math.Abs(r) > Small || rough > 0 && Math.Abs(r - lastOffset) > 0.5)
                {
                    Unlock("moved by itself");
                    lastFirst = y[0];
                    return;
                }
                lastOffset = r;
                if (++rough > For(2))
                    Set(scroll, scroll - r, time, time); // the list landed a little beside: glide over
                return;
            }
            rough = 0;

            // A steady fraction of a pixel is just the game's rounding: get used to it.
            creep = Math.Abs(r) > 0.3 ? creep + 1 : 0;
            if (creep > 10)
            {
                zero += r;
                creep = 0;
            }

            // Rows whose text is different now are read again.
            if (haveStill && !cue)
                foreach (int a in at)
                    if (!DraftScreen.SameText(still, lum, a))
                        changed.Add((int)Math.Round((a + scroll - zero) / Pitch));
            if ((!haveStill || changed.Count > 0) && !cue)
                Settle(lum);
        }

        /// <summary>Notes how far the list has come, and ends the movement when the curve is done.</summary>
        void Land(double n, double shown, byte[] lum)
        {
            scroll = ScrollAt(shown);
            if (n < Steps)
                return;
            scroll = course.Goal;
            course.Moving = guessed = false;
            rough = 0;
            if (lum != null)
                Settle(lum);
        }

        /// <summary>How far the rows are from where they should be if the list were scrolled this far.</summary>
        double Off(List<double> y, double s) => Middle(y.Select(v => Wrap(v + s - zero)));
        /// <summary>Distance to the nearest whole number of rows.</summary>
        static double Wrap(double d) => d - Pitch * Math.Round(d / Pitch);
        static double Middle(IEnumerable<double> v)
        {
            var l = v.OrderBy(x => x).ToList();
            return l[l.Count / 2];
        }
        bool InView(int index)
        {
            double y = zero + Pitch * index - scroll;
            return y >= -20 && y <= H - 20;
        }

        // ---- who is on the rows ----

        /// <summary>Which players are on the rows in view? Rows already known are checked by their numbers, new ones are handed to the reader.</summary>
        void Read(byte[] lum, List<int> at, List<double> y)
        {
            var q = new Question { Rows = new List<Row>(), Index = new List<int>(), Round = round };
            var seen = new HashSet<int>();
            for (int i = 0; i < at.Count; i++)
            {
                int index = (int)Math.Round((y[i] + scroll - zero) / Pitch);
                seen.Add(index);
                Entry e;
                if (!list.TryGetValue(index, out e))
                    list[index] = e = new Entry();
                e.Missing = 0;
                bool blurred = Math.Abs(y[i] - Math.Round(y[i])) > 0.2; // between two pixel rows, numbers are harder to read
                if (e.Asked || e.Known && e.Checked && course.Moving && blurred)
                    continue;

                var r = DraftScreen.Describe(lum, at[i]);
                bool numbers = r.Ovr > 0 && r.Weight > 0, same = numbers && r.Ovr == e.Ovr && r.Weight == e.Weight;
                if (changed.Remove(index) && e.Known && same)
                {
                    e.Asked = true; // read again, and keep showing it meanwhile
                    q.Rows.Add(r);
                    q.Index.Add(index);
                    continue;
                }
                if (e.Known)
                {
                    if (!numbers || e.Ovr < 0)
                        continue;
                    if (same)
                    {
                        e.Checked = true;
                        e.Odd = 0;
                        continue;
                    }
                    if (++e.Odd < 2)
                        continue;
                    if (e.Checked)
                    {
                        Unlock("other numbers"); // this row was right a moment ago, so the rows were counted wrongly
                        return;
                    }
                    list[index] = e = new Entry(); // a remembered neighbour who is no longer there, for example because he was drafted
                }
                if (!numbers && course.Moving && e.Tries++ < For(6))
                    continue; // still rolling in
                e.Asked = true;
                e.Ovr = r.Ovr;
                e.Weight = r.Weight;
                q.Rows.Add(r);
                q.Index.Add(index);
            }

            foreach (var p in list)
            {
                if (!InView(p.Key))
                    p.Value.Checked = false;
                double here = zero + Pitch * p.Key - scroll;
                if (here > 4 && here < H - 60 && !seen.Contains(p.Key))
                    p.Value.Missing++;
            }
            Neighbours();
            if (q.Rows.Count == 0)
                return;
            q.Lum = (byte[])lum.Clone();
            ask(q);
        }

        /// <summary>The reader is done with a question.</summary>
        public void Answer(Question q)
        {
            if (q.Round != round)
                return;
            bool differs = false;
            for (int i = 0; i < q.Rows.Count; i++)
            {
                Entry e;
                var r = q.Rows[i];
                if (!list.TryGetValue(q.Index[i], out e))
                    continue;
                if (e.Known && e.Player != r.Player)
                    differs = true;
                e.Asked = false;
                e.Known = true;
                e.Player = r.Player;
                e.Covered = r.Covered;
                e.Ovr = r.Ovr;
                e.Weight = r.Weight;
                e.Checked = e.Ovr > 0 && e.Weight > 0;
            }
            if (differs)
            {
                // The list has changed, so the players beyond the edges may no longer be right.
                trusted = false;
                foreach (int k in list.Keys.Where(k => !InView(k)).ToList())
                    list.Remove(k);
            }
            Neighbours();
        }

        /// <summary>Remembers who follows whom, and has the players just above and below the screen ready before they come into view.</summary>
        void Neighbours()
        {
            var view = list.Where(p => p.Value.Known && p.Value.Checked && p.Value.Player != null && InView(p.Key)).OrderBy(p => p.Key).ToList();
            if (view.Count < 3)
                return;
            var pairs = Enumerable.Range(1, view.Count - 1).Where(i => view[i].Key == view[i - 1].Key + 1)
                .Select(i => new { A = view[i - 1].Value, B = view[i].Value }).ToList();
            if (!trusted)
            {
                // Is this the list whose order is remembered, or is it filtered or sorted differently now?
                // Players drafted in the meantime may be missing from it, so up to three in between are skipped.
                int fits = 0, clash = 0;
                foreach (var p in pairs)
                {
                    var x = p.A;
                    bool found = false;
                    for (int hop = 0; hop < 4 && !found && after.TryGetValue(x.Player, out x); hop++)
                        found = x.Player == p.B.Player;
                    if (found)
                        fits++;
                    else if (after.ContainsKey(p.A.Player) || before.ContainsKey(p.B.Player))
                        clash++;
                }
                if (clash > 0 || fits < 2)
                {
                    after.Clear();
                    before.Clear();
                }
                trusted = true;
            }
            foreach (var p in pairs)
            {
                Entry x;
                if (after.TryGetValue(p.A.Player, out x) && x.Player == p.B.Player && x.Ovr == p.B.Ovr)
                    continue;
                after[p.A.Player] = p.B.Again();
                before[p.B.Player] = p.A.Again();
            }
            Queue(view.Last(), after, 1);
            Queue(view[0], before, -1);
        }

        /// <summary>Puts remembered players on the places beyond one edge of the screen.</summary>
        void Queue(KeyValuePair<int, Entry> edge, Dictionary<Player, Entry> next, int way)
        {
            var player = edge.Value.Player;
            Entry e, x;
            for (int i = 1; i <= 7 && next.TryGetValue(player, out e); i++)
            {
                int k = edge.Key + way * i;
                if (!list.TryGetValue(k, out x))
                    list[k] = x = e.Again();
                if (x.Player == null || !x.Known)
                    return;
                player = x.Player;
            }
        }

        /// <summary>Every age that belongs on screen in the picture shown at that time.</summary>
        public List<Placed> PlaceAt(double time)
        {
            var o = new List<Placed>();
            if (!locked)
                return o;
            double s = GlideAt(time);
            foreach (var p in list)
            {
                var e = p.Value;
                double y = zero + Pitch * p.Key - s;
                y = course.Moving ? Math.Round(y * 16) / 16 : Math.Round(y * 2) / 2; // sharp at rest
                if (y > -56 && y < H && e.Known && e.Missing < 2 && (e.Player != null || !e.Covered))
                    o.Add(new Placed { Entry = e, Y = y });
            }
            return o;
        }

        // For the self-checks.
        internal double Glide(double time) => GlideAt(time);
        internal double GlideSteps(double time) => GlideFrames(time);
        internal IEnumerable<KeyValuePair<int, Entry>> Known => list.Where(p => p.Value.Known).OrderBy(p => p.Key);
    }
}
