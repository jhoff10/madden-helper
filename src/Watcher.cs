using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;

namespace FantasyDraftHelper
{
    /// <summary>
    /// The background loop that ties everything together. It looks at the screen only while Madden is the window in front:
    /// about once a second until the draft list shows up, then at every picture the screen shows, so that the ages can
    /// move along with the list. If Windows does not allow that way of looking, the ages step aside while the list moves
    /// and return when it is still.
    ///
    /// Three threads: the window's own (Program, OverlayWindow), this loop, and one that reads names and save files.
    /// </summary>
    sealed class Watcher
    {
        /// <summary>By this name Windows knows the game's window.</summary>
        const string GameClass = "Madden NFL 27";

        /// <summary>Madden is open, in front or not.</summary>
        public static bool GameOpen => Native.FindWindow(GameClass, null) != IntPtr.Zero;

        readonly OverlayWindow overlay;
        readonly Action<string, bool> status; // tells the menu what is going on, and whether the game is running
        readonly Action quit;
        Thread worker;
        volatile bool stopping;

        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Tracker tracker = new Tracker();
        readonly ScreenReader list = new ScreenReader(DraftScreen.X0, DraftScreen.Y0, DraftScreen.W, DraftScreen.H);
        readonly ScreenReader probe = new ScreenReader(DraftScreen.ProbeX, DraftScreen.Y0, DraftScreen.ProbeW, DraftScreen.H);

        bool active;                // the draft list is on screen
        int misses;                 // looks in a row that did not find it any more
        DateTime listSeen;          // when it was last there
        bool seenGame;              // Madden has been running since the app was started
        DateTime gameGone;          // when it closed
        DateTime raised;            // when the window was last put above the game
        GameView drawnFor;          // the window position the ages were drawn for
        long seenWheel;             // the last turn of the mouse wheel that was dealt with
        string said = "";           // the last status

        bool loaded;                // players are known
        string stamp, logged = "";  // which files they came from, and what the log says about it
        DateTime checkedFiles;

        // Passing names back and forth between following the list and reading it.
        readonly BlockingCollection<Question> questions = new BlockingCollection<Question>();
        readonly ConcurrentQueue<Question> answers = new ConcurrentQueue<Question>();
        volatile bool following, reloaded;

        int failures;               // how often following could not start
        DateTime retry;             // and when to try again

        int byWheel, byPicture;     // for the one-line summary in the log
        long lastLook, slowest;

        /// <summary>Keep waiting for the next time Madden starts instead of closing after the game does.</summary>
        public volatile bool StayResident;

        /// <summary>Ages glide along with the list; otherwise they step aside while it moves.</summary>
        public volatile bool MoveAlong = true;

        /// <summary>Don't let the PC go to sleep by itself while Madden is open.</summary>
        public volatile bool KeepAwake;
        bool awake; // Windows has been asked for that

        public Watcher(OverlayWindow overlay, Action<string, bool> status, Action quit)
        {
            this.overlay = overlay;
            this.status = status;
            this.quit = quit;
        }

        public void Start()
        {
            new Thread(ReadNames) { IsBackground = true, Name = "names" }.Start();
            worker = new Thread(Run) { IsBackground = true, Name = "watcher" };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        /// <summary>Ends the loop, and gives it a moment to finish with the window first.</summary>
        public void Stop()
        {
            stopping = true;
            if (worker != null && Thread.CurrentThread != worker)
                worker.Join(700);
        }

        /// <summary>For the self-checks: everything Follow needs, without the loop.</summary>
        internal bool Prepare()
        {
            new Thread(ReadNames) { IsBackground = true, Name = "names" }.Start();
            return LoadPlayers() || loaded;
        }

        void Run()
        {
            Log.Write("Started");
            if (!tracker.Who.CanRead)
                Log.Write("Windows text recognition is not available");
            while (!stopping)
            {
                int wait;
                try
                {
                    wait = Step();
                }
                catch (Exception e)
                {
                    Log.Write(e.ToString());
                    Leave();
                    wait = 2000;
                }
                if (wait > 0)
                    Thread.Sleep(wait);
            }
        }

        /// <summary>One look at the state of things. Returns how many milliseconds to wait before the next one.</summary>
        int Step()
        {
            // Is the game running and in front?
            var game = Native.FindWindow(GameClass, null);
            if (game == IntPtr.Zero)
                return GameMissing();
            seenGame = true;
            StayAwake(KeepAwake);
            gameGone = DateTime.MinValue;
            if (!active)
                Say(tracker.Who.CanRead ? "Ready. Ages appear on the fantasy draft list." : "Windows English text recognition is not installed", true);
            GameView view;
            if (Native.GetForegroundWindow() != game || !GameView.TryGet(game, out view))
            {
                Leave();
                return active ? 150 : 1000;
            }

            DraftScreen.Resized = Math.Abs(view.Scale - 1) > 0.001;

            // Is the draft list on screen? A narrow strip of the screen is enough to tell.
            if (!active)
            {
                tracker.Reset();
                if (!probe.Read(view) || !DraftScreen.ProbeHit(probe.Lum))
                    return (DateTime.UtcNow - listSeen).TotalSeconds < 60 ? 300 : 1000; // quicker just after a draft card or menu covered the list
                active = true;
                misses = 0;
            }
            if (LoadPlayers())
                tracker.Recheck(clock.ElapsedMilliseconds);
            if (!loaded)
            {
                Say("No Madden roster file found (see the readme)", true);
                return 500;
            }

            // First choice: move the ages along with the list. Below 1920x1080 the text is too small for that.
            if (MoveAlong && view.Scale > 0.999 && DateTime.UtcNow > retry)
            {
                int wait = Follow(new Capture(), overlay, view, () =>
                {
                    GameView now;
                    return Native.GetForegroundWindow() == game && GameView.TryGet(game, out now) && now.Equals(view);
                });
                if (wait >= 0)
                    return wait;
            }
            return StepAside(view);
        }

        // ---- the simple way: ages on rows that stand still ----

        int StepAside(GameView view)
        {
            long wheel = overlay.WheelAt;
            if (wheel != seenWheel) // the window has already gone blank by itself
            {
                seenWheel = wheel;
                if (tracker.Shown.Count > 0)
                    byWheel++;
                tracker.Disturb(clock.ElapsedMilliseconds);
            }
            if (!view.Equals(drawnFor))
            {
                drawnFor = view;
                tracker.Reset();
                overlay.Post(overlay.Blank);
            }

            long began = clock.ElapsedMilliseconds;
            if (!list.Read(view))
                return 200;
            long now = clock.ElapsedMilliseconds;
            if (tracker.Shown.Count > 0 && lastLook > 0)
                slowest = Math.Max(slowest, now - lastLook);
            lastLook = now;

            bool redraw = tracker.Update(list.Lum, now);
            if (tracker.Rows.Count > 0)
            {
                misses = 0;
                listSeen = DateTime.UtcNow;
            }
            else if (++misses > 25)
            {
                active = false;
                Leave();
                return 300;
            }
            if (redraw)
            {
                if (tracker.Shown.Count == 0)
                    byPicture++;
                Draw(view);
                if (tracker.Shown.Count > 0)
                    Say("Showing ages for " + tracker.Shown.Count(r => r.Player != null) + " of " + tracker.Rows.Count + " players", true);
            }
            if (tracker.Shown.Count == 0)
            {
                lastLook = 0;
                return 40;
            }
            if ((DateTime.UtcNow - raised).TotalSeconds > 1)
            {
                raised = DateTime.UtcNow;
                overlay.Post(overlay.Raise);
            }
            return now - began < 4 ? 8 : 0; // reading the screen normally waits for the next picture by itself
        }

        void Draw(GameView view)
        {
            if (tracker.Shown.Count == 0)
            {
                overlay.Post(overlay.Blank);
                return;
            }
            var bmp = AgeColumn.Draw(tracker.Shown, view.Scale);
            int x = view.X(AgeColumn.X), y = view.Y(DraftScreen.Y0);
            long wheel = seenWheel;
            overlay.Post(() =>
            {
                if (overlay.WheelAt == wheel) // a turn of the wheel in the meantime wins
                    overlay.Present(bmp, x, y);
                bmp.Dispose();
            });
        }

        // ---- the smooth way: ages move along with the list ----

        /// <summary>
        /// Moves the ages along with the list until it is gone from the screen. Returns how long to wait, or -1 when this
        /// way of looking is not possible. Every round of the loop takes one picture of the screen and draws the ages
        /// where their rows are going to be in the next one.
        /// </summary>
        internal int Follow(IPictures capture, IStage stage, GameView view, Func<bool> inFront)
        {
            int x = view.X(DraftScreen.X0), y = view.Y(DraftScreen.Y0), sheetX = view.X(AgeColumn.X);
            int w = view.X(DraftScreen.X0 + DraftScreen.W) - x, h = view.Y(DraftScreen.Y0 + DraftScreen.H) - y;
            if (!capture.Open(x, y, w, h))
            {
                capture.Dispose();
                return NoCapture();
            }
            WarmUp();

            double refresh = capture.RefreshMs, tick = 1000.0 / Stopwatch.Frequency;
            var follower = new Follower(questions.Add, refresh);
            var report = new Report(refresh);
            var lum = new byte[DraftScreen.W * DraftScreen.H];
            Question a;
            while (answers.TryDequeue(out a)) { } // left over from last time

            double time = 0;                                    // of the newest picture, in milliseconds
            bool any = false, visible = false;                  // a picture has come; ages are on screen
            int lost = 0, mostAges = 0;
            var seen = Stopwatch.StartNew();                    // since the list was last seen
            var top = Stopwatch.StartNew();                     // since the window was last put above the game
            var drawn = new List<Dictionary<Entry, double>>();  // what was drawn for the last three pictures

            following = true;
            reloaded = false;
            stage.BlankOnWheel = false;
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            using (var sheet = new Sheet(view.Scale))
                try
                {
                    while (!stopping)
                    {
                        if (!inFront() || !MoveAlong)
                            return 100;
                        int r = capture.Next(follower.Moving || sheet.Fading ? 40 : 25, lum);
                        long hand = Stopwatch.GetTimestamp();
                        if (r < 0)
                        {
                            // Windows ended the session, for example because the screen mode changed.
                            stage.Blank();
                            sheet.Forget();
                            follower.Reset();
                            any = false;
                            if (++lost > 20 || !capture.Open(x, y, w, h))
                                return NoCapture();
                            continue;
                        }

                        // News from the thread that reads names.
                        bool answered = false, still = false;
                        if (reloaded)
                        {
                            reloaded = false;
                            follower.Reread();
                        }
                        while (answers.TryDequeue(out a))
                        {
                            follower.Answer(a);
                            answered = true;
                        }

                        // What time is it on the screen?
                        if (r == 1)
                        {
                            time = capture.PresentedAt * tick;
                            any = true;
                            report.Picture(capture.Passed);
                        }
                        else if (any && (follower.Moving || sheet.Fading))
                            time += Follower.FrameMs; // nothing new on screen, but the ages still have a little way to go
                        else if (any && !follower.Locked && follower.Labels > 0)
                        {
                            time += 25; // a frozen picture is a list at rest
                            still = true;
                        }
                        else if (!any || !answered)
                        {
                            if (seen.ElapsedMilliseconds > 3000 && !any)
                                return 300;
                            continue;
                        }

                        // How soon does a drawing reach the screen? Plan that many pictures ahead.
                        if (r == 1 && capture.Passed <= 1 && follower.Moving)
                            report.Arrival(lum, drawn);
                        if (!follower.Moving && report.Delay > 0)
                            follower.Ahead = report.Delay;

                        // Where is the list?
                        bool mouse = (hand - stage.MouseAt) * tick < 500;
                        int before = follower.Lost;
                        if (r == 1 || still)
                            follower.See(lum, time, mouse);
                        if (follower.Lost != before)
                            report.LetGo(follower.Why);
                        if (follower.Moving && r == 1)
                            report.Moved(follower.Misfit);
                        if (follower.Labels > 0)
                        {
                            seen.Restart();
                            listSeen = DateTime.UtcNow;
                        }
                        else if (seen.ElapsedMilliseconds > 3000)
                            return 300;

                        // Draw the ages for the picture in which they are going to be seen.
                        var plan = follower.PlaceAt(time + follower.Ahead * refresh);
                        if (plan.Count == 0)
                        {
                            if (visible)
                            {
                                stage.Blank();
                                sheet.Forget();
                                visible = false;
                            }
                        }
                        else if (sheet.Paint(plan))
                        {
                            stage.Present(sheet, sheetX, y);
                            visible = true;
                        }
                        drawn.Add(plan.ToDictionary(p => p.Entry, p => p.Y));
                        if (drawn.Count > 3)
                            drawn.RemoveAt(0);
                        report.Worked((Stopwatch.GetTimestamp() - hand) * tick);

                        if (plan.Count > mostAges)
                        {
                            mostAges = plan.Count;
                            Say("Showing ages on the draft list", true);
                        }
                        if (visible && top.ElapsedMilliseconds > 1000)
                        {
                            top.Restart();
                            stage.Post(stage.Raise);
                        }
                    }
                    return 0;
                }
                finally
                {
                    Thread.CurrentThread.Priority = ThreadPriority.Normal;
                    following = false;
                    stage.Blank();
                    stage.BlankOnWheel = true;
                    capture.Dispose();
                    active = false;
                    report.Write(follower.Ahead, stage.Heard, view.Scale);
                }
        }

        /// <summary>.NET compiles each method when it is first used. Doing that now avoids a hitch at the first scroll.</summary>
        static void WarmUp()
        {
            const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var types = new[] { typeof(Follower), typeof(Sheet), typeof(DraftScreen), typeof(Shrink), typeof(Report) };
            foreach (var type in types.SelectMany(c => c.GetNestedTypes(BindingFlags.NonPublic).Concat(new[] { c })))
                foreach (var m in type.GetMethods(All))
                    if (!m.ContainsGenericParameters && !m.IsAbstract)
                        RuntimeHelpers.PrepareMethod(m.MethodHandle);
        }

        /// <summary>The screen cannot be watched this way right now. Use the simple way, and try again later.</summary>
        int NoCapture()
        {
            failures++;
            retry = DateTime.UtcNow.AddSeconds(failures < 3 ? 2 : 60);
            if (failures == 3)
                Log.Write("The screen cannot be followed picture by picture at the moment; the ages step aside while the list moves");
            return -1;
        }

        /// <summary>Counts how well following went, for one line in the log, and measures how soon drawings are seen.</summary>
        sealed class Report
        {
            readonly double refresh;
            readonly int[] arrived = new int[4]; // drawings seen after 1, 2 or 3 pictures; 0: could not tell
            readonly Dictionary<string, int> why = new Dictionary<string, int>();
            int pictures, missed, moving, good, fair, let, tardy;
            double worst, slow;

            public Report(double refresh)
            {
                this.refresh = refresh;
            }

            public void Picture(int passed)
            {
                pictures++;
                if (passed > 1)
                    missed++;
            }

            public void Moved(double off)
            {
                moving++;
                if (off < 1.3)
                    good++;
                if (off < 5)
                    fair++;
                worst = Math.Max(worst, off);
            }

            public void LetGo(string reason)
            {
                let++;
                int n;
                why.TryGetValue(reason, out n);
                why[reason] = n + 1;
            }

            public void Worked(double ms)
            {
                slow = Math.Max(slow, ms);
                if (ms > refresh * 0.55)
                    tardy++;
            }

            /// <summary>Finds one of the app's own ages in the picture. Its height tells which of the last three drawings that is.</summary>
            public void Arrival(byte[] lum, List<Dictionary<Entry, double>> drawn)
            {
                if (drawn.Count < 3)
                    return;
                foreach (var e in drawn[0].Keys)
                {
                    double y0 = drawn[0][e], y1, y2;
                    if (!drawn[1].TryGetValue(e, out y1) || !drawn[2].TryGetValue(e, out y2))
                        continue;
                    if (Math.Abs(y0 - y1) < 5 || Math.Abs(y1 - y2) < 5 || y0 < 90 || y0 > 600)
                        continue;
                    arrived[DraftScreen.AgeAt(lum, y2) ? 1 : DraftScreen.AgeAt(lum, y1) ? 2 : DraftScreen.AgeAt(lum, y0) ? 3 : 0]++;
                    return;
                }
            }

            /// <summary>After how many pictures a drawing is seen; 0 while that is not certain yet.</summary>
            public int Delay => arrived[1] + arrived[2] + arrived[3] < 12 ? 0
                : arrived[2] > arrived[1] && arrived[2] >= arrived[3] ? 2 : arrived[3] > arrived[1] ? 3 : 1;

            public void Write(int ahead, int mouse, double scale)
            {
                if (moving == 0)
                    return;
                string reasons = let == 0 ? "" : " (" + string.Join(", ", why.Select(w => w.Key + ": " + w.Value)) + ")";
                Log.Write("Left the list. The ages moved with it for " + moving + " pictures: "
                    + 100 * good / moving + "% on the spot, " + 100 * fair / moving + "% within 5 px, worst " + worst.ToString("0") + " px."
                    + " Let go " + let + " times" + reasons + "."
                    + " Screen: " + (1000 / refresh).ToString("0") + " Hz, scale " + scale.ToString("0.00") + "."
                    + " Pictures missed: " + missed + " of " + pictures + "."
                    + " Drawings seen after 1/2/3 pictures: " + arrived[1] + "/" + arrived[2] + "/" + arrived[3] + " (unclear " + arrived[0] + "), planning " + ahead + " ahead."
                    + " Longest work on one picture: " + slow.ToString("0.0") + " ms (" + tardy + " too long)."
                    + " Mouse notices: " + mouse);
            }
        }

        // ---- names and players ----

        /// <summary>Names are read, and save files looked at, on a thread of their own: following the list must never have to wait for them.</summary>
        void ReadNames()
        {
            while (!stopping)
                try
                {
                    Question q;
                    if (questions.TryTake(out q, 500))
                    {
                        lock (tracker.Who)
                            tracker.Who.Identify(q.Lum, q.Rows);
                        answers.Enqueue(q);
                    }
                    else if (following && LoadPlayers())
                        reloaded = true;
                }
                catch (Exception e)
                {
                    Log.Write(e.ToString());
                    Thread.Sleep(1000);
                }
        }

        /// <summary>Checked every few seconds while the draft list is up; reads files only when there is something new to read.</summary>
        bool LoadPlayers()
        {
            if ((DateTime.UtcNow - checkedFiles).TotalSeconds < 3)
                return false;
            checkedFiles = DateTime.UtcNow;
            string now = SaveData.Stamp();
            if (now == stamp || SaveData.JustWritten())
                return false;
            string summary;
            var lists = SaveData.Load(out summary);
            lock (tracker.Who)
                tracker.Who.Use(lists);
            loaded = lists.Count > 0;
            stamp = loaded ? now : null;
            if (summary != logged)
            {
                logged = summary;
                Log.Write(summary);
            }
            return true;
        }

        // ---- coming and going ----

        /// <summary>The list is no longer on screen: remove the window altogether.</summary>
        void Leave()
        {
            if (byWheel + byPicture > 0)
                Log.Write("Left the list. Ages stepped aside " + (byWheel + byPicture) + " times, " + byWheel + " of them at the turn of the wheel ("
                    + overlay.Heard + " mouse notices so far). Longest wait between two looks: " + slowest + " ms");
            byWheel = byPicture = 0;
            slowest = lastLook = 0;
            if (tracker.Rows.Count > 0 || tracker.Shown.Count > 0)
                tracker.Reset();
            overlay.Post(overlay.Conceal);
        }

        /// <summary>Madden is not running. A minute after it was closed, the app closes too, unless it is meant to stay.</summary>
        int GameMissing()
        {
            Leave();
            active = false;
            StayAwake(false);
            Say("Waiting for Madden", false);
            if (gameGone == DateTime.MinValue)
                gameGone = DateTime.UtcNow;
            if (seenGame && !StayResident && (DateTime.UtcNow - gameGone).TotalSeconds > 60)
            {
                Log.Write("Madden closed, exiting");
                stopping = true;
                quit();
            }
            return 2000;
        }

        /// <summary>
        /// Asks Windows to leave the PC and its screen on, as video players do, or takes that back. It holds as long as
        /// this thread runs, so it cannot outlive the app. Choosing Sleep or pressing the power button still works.
        /// </summary>
        void StayAwake(bool on)
        {
            if (on == awake)
                return;
            awake = on;
            const uint Continuous = 0x80000000, System = 0x1, Display = 0x2;
            Native.SetThreadExecutionState(on ? Continuous | System | Display : Continuous);
        }

        void Say(string s, bool gameRunning)
        {
            if (s == said)
                return;
            said = s;
            status(s, gameRunning);
        }
    }
}
