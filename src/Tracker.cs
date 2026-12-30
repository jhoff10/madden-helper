using System;
using System.Collections.Generic;
using System.Linq;

namespace FantasyDraftHelper
{
    /// <summary>
    /// The simpler of the two ways to show the ages, used when they cannot or should not move with the list (see Follower
    /// for the other one). Only rows that are standing still may carry an age. A row that moves or changes loses its age
    /// at once, and ages come back when the list has been still for a moment, so nothing ever trails behind the list.
    /// Moving the highlight changes only the background of a row and is ignored.
    /// </summary>
    sealed class Tracker
    {
        /// <summary>How long the list has to stand still before the ages return.</summary>
        public const int SettleMs = 200;
        const int ReadAfterMs = 60; // names are read early in that pause, so reading them adds no extra delay

        readonly byte[] still = new byte[DraftScreen.W * DraftScreen.H]; // the list as it looked when it last changed
        long since;       // and when that was
        bool named, done; // names have been read; ages are back

        public readonly Identifier Who = new Identifier();
        public List<Row> Rows = new List<Row>();  // every row on screen
        public List<Row> Shown = new List<Row>(); // the ones that should have an age on them right now

        /// <summary>Takes the newest picture of the list. True when Shown changed and has to be redrawn.</summary>
        public bool Update(byte[] lum, long now)
        {
            var rows = DraftScreen.FindRows(lum);
            if (!SameAsBefore(rows, lum))
            {
                // Something moved. Keep only the ages of rows that are exactly as they were.
                var keep = Shown.Where(s => rows.Any(r => Math.Abs(r.Y - s.Y) <= 1) && DraftScreen.SameText(still, lum, s.Y)).ToList();
                bool fewer = keep.Count < Shown.Count;
                Shown = keep;
                Rows = rows;
                Buffer.BlockCopy(lum, 0, still, 0, still.Length);
                since = now;
                named = done = false;
                return fewer;
            }
            if (done)
                return false;
            if (!named)
            {
                if (now - since >= ReadAfterMs)
                {
                    Who.Identify(still, Rows);
                    named = true;
                }
                return false;
            }
            if (now - since < SettleMs)
                return false;
            done = true;
            Shown = Rows.Where(r => r.Player != null || !r.Covered).ToList();
            return true;
        }

        /// <summary>The list is about to move: nothing may be shown until it has stood still again.</summary>
        public void Disturb(long now)
        {
            Shown = new List<Row>();
            since = now;
            done = false;
        }

        /// <summary>Work out the names again, for example because a different save was loaded.</summary>
        public void Recheck(long now)
        {
            since = now;
            named = done = false;
        }

        /// <summary>The list has gone from the screen.</summary>
        public void Reset()
        {
            Rows = new List<Row>();
            Shown = new List<Row>();
            named = done = false;
        }

        bool SameAsBefore(List<Row> rows, byte[] lum)
        {
            if (rows.Count != Rows.Count)
                return false;
            for (int i = 0; i < rows.Count; i++)
                if (Math.Abs(rows[i].Y - Rows[i].Y) > 1 || !DraftScreen.SameText(still, lum, Rows[i].Y))
                    return false;
            return true;
        }
    }
}
