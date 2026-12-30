using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

// Start of the app, and its icon near the clock.

namespace FantasyDraftHelper
{
    static class Program
    {
        /// <summary>Presses of Alt+2 closer together than this count as one, so holding the keys down does not flick the ages on and off.</summary>
        const int OnePressMs = 1000;

        [STAThread]
        static void Main(string[] args)
        {
            bool toggle = args.Contains(HotKey.Flag), quiet = args.Contains(AutoStart.Flag), first, turnedOff = false;

            // Only one copy runs at a time. A second one started by Alt+2 tells the first one to close, and closes itself.
            // It never shows a window, because that would minimize Madden.
            using (var press = new EventWaitHandle(false, EventResetMode.AutoReset, "FantasyDraftHelper.press")) // made before the mutex, so the running copy always has it
            using (new Mutex(true, "FantasyDraftHelper.single", out first))
            {
                if (!first)
                {
                    if (toggle)
                        press.Set();
                    else if (!quiet)
                        MessageBox.Show("Fantasy Draft Helper is already running.\n\nTo restart it, right-click its icon near the clock, choose Exit, and then start it again.", "Fantasy Draft Helper");
                    return;
                }

                Application.EnableVisualStyles();
                using (var tray = new Tray(quiet, toggle))
                {
                    var clock = Stopwatch.StartNew();
                    long last = 0;
                    var waiting = ThreadPool.RegisterWaitForSingleObject(press, (s, timedOut) =>
                    {
                        long now = clock.ElapsedMilliseconds;
                        bool same = now - last < OnePressMs;
                        last = now;
                        if (same)
                            return;
                        turnedOff = true;
                        tray.TurnOff();
                    }, null, Timeout.Infinite, false);
                    Application.Run(tray);
                    waiting.Unregister(null);
                }

                // Keys still held down: do not let them start the app again.
                if (turnedOff)
                    while (press.WaitOne(OnePressMs)) { }
            }
        }
    }

    /// <summary>The icon near the clock with its menu. Everything else happens in the background (see Watcher).</summary>
    sealed class Tray : ApplicationContext
    {
        readonly OverlayWindow overlay = new OverlayWindow();
        readonly Watcher watcher;
        readonly NotifyIcon icon;
        readonly ToolStripMenuItem line = new ToolStripMenuItem("Starting") { Enabled = false }; // says what the app is doing
        readonly ToolStripMenuItem glide = new ToolStripMenuItem("Ages move with the list");
        readonly ToolStripMenuItem keys = new ToolStripMenuItem("Turn on and off with Alt+2 (desktop shortcut)");
        readonly ToolStripMenuItem awake = new ToolStripMenuItem("Keep the PC awake while Madden is open");
        readonly ToolStripMenuItem auto = new ToolStripMenuItem("Open automatically with Madden");

        /// <param name="quiet">Started by Windows: stay out of sight until the game runs.</param>
        /// <param name="byHotkey">Started by Alt+2, probably from inside the game: no notification.</param>
        public Tray(bool quiet, bool byHotkey)
        {
            var menu = new ContextMenuStrip();
            menu.Items.AddRange(new ToolStripItem[] { line, new ToolStripSeparator(), glide, keys, auto, awake });
            menu.Items.Add("Exit", null, (s, e) => ExitThread());
            menu.Opening += (s, e) => keys.Checked = HotKey.Enabled; // the shortcut may have been deleted by hand
            icon = new NotifyIcon { Icon = Bear(), Text = "Fantasy Draft Helper", ContextMenuStrip = menu, Visible = !quiet };

            watcher = new Watcher(overlay, (s, game) => overlay.Post(() =>
            {
                line.Text = s;
                string tip = "Fantasy Draft Helper: " + s;
                icon.Text = tip.Substring(0, Math.Min(63, tip.Length)); // Windows allows 63 characters
                if (quiet)
                    icon.Visible = game;
            }), TurnOff);

            glide.Checked = watcher.MoveAlong = Moving.On;
            glide.Click += (s, e) =>
            {
                Moving.On = !glide.Checked;
                glide.Checked = watcher.MoveAlong = Moving.On;
            };
            keys.Click += (s, e) => Try(() => HotKey.Enabled = !keys.Checked, "The desktop shortcut could not be changed.");
            auto.Checked = watcher.StayResident = AutoStart.Enabled;
            auto.Click += (s, e) =>
            {
                Try(() => AutoStart.Enabled = !auto.Checked, "The startup entry could not be changed.");
                auto.Checked = watcher.StayResident = AutoStart.Enabled;
            };
            awake.Checked = watcher.KeepAwake = Awake.On;
            awake.Click += (s, e) =>
            {
                Awake.On = !awake.Checked;
                awake.Checked = watcher.KeepAwake = Awake.On;
            };
            if (quiet)
                watcher.StayResident = true;

            // EA's anti-cheat can crash when the PC sleeps with Madden open. On the PC this was made on, Madden then started
            // again normally if this app had not been running, but only after a restart if it had. So the app gets out of
            // the way completely before the PC sleeps.
            overlay.GoingToSleep = () =>
            {
                if (!Watcher.GameOpen)
                    return;
                Log.Write("The PC is going to sleep with Madden open, closing");
                ExitThread();
            };
            watcher.Start();
            if (!quiet && !byHotkey)
                icon.ShowBalloonTip(5000, "Fantasy Draft Helper is running", "Ages will appear on the fantasy draft list. Right-click this icon for options.", ToolTipIcon.None);
        }

        /// <summary>The app's icon in the size Windows uses near the clock.</summary>
        static Icon Bear()
        {
            using (var s = typeof(Tray).Assembly.GetManifestResourceStream("icon"))
                return new Icon(s, SystemInformation.SmallIconSize);
        }

        static void Try(Action change, string problem)
        {
            try
            {
                change();
            }
            catch (Exception e)
            {
                Log.Write(problem + " " + e);
                MessageBox.Show(problem + "\n\n" + e.Message, "Fantasy Draft Helper");
            }
        }

        /// <summary>Closes the app. May be called from any thread.</summary>
        public void TurnOff() => overlay.Post(ExitThread);

        protected override void ExitThreadCore()
        {
            watcher.Stop();
            icon.Visible = false;
            overlay.Conceal();
            Log.Write("Closed");
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                icon.Dispose();
                overlay.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
