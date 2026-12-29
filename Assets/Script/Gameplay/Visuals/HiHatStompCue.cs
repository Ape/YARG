using System;
using System.Collections.Generic;
using YARG.Core.Chart;
using static YARG.Core.Chart.EliteDrumNote;

namespace YARG.Gameplay.Visuals
{
    /// <summary>A stomp bar or a piece of its lead-in ribbon, in authored chart ticks.</summary>
    public readonly struct HiHatStompCue
    {
        public EliteDrumNote Note { get; }
        public uint StartTick { get; }
        public uint EndTick { get; }
        public uint FadeOriginTick { get; }
        public bool IsBar => StartTick == EndTick;

        private HiHatStompCue(EliteDrumNote note, uint start, uint end, uint fadeOrigin)
        {
            Note = note;
            StartTick = start;
            EndTick = end;
            FadeOriginTick = fadeOrigin;
        }

        public static List<HiHatStompCue> Build(IReadOnlyList<EliteDrumNote> chords,
            IReadOnlyList<EliteHiHatSustain> ringing, uint resolution,
            uint rangeStart, uint rangeEnd, bool showLeadIns)
        {
            var cues = new List<HiHatStompCue>();
            if (resolution == 0) return cues;

            // Match yolo's two-beat run-up when the foot may be away.
            uint? lastStomp = null, lastClosed = null;
            bool footMayBeAway = true;
            int nextTail = 0;
            for (int i = 0; i < chords.Count;)
            {
                uint tick = chords[i].Tick;
                if (tick >= rangeEnd) break;

                EliteDrumNote stomp = null;
                bool closed = false, splash = false, secondKick = false;
                do
                {
                    foreach (var note in chords[i++].AllNotes)
                    {
                        if (note.IsBigRockEnding) continue;
                        if (note.Pad == (int) EliteDrumPad.HatPedal)
                        {
                            if (note.IsStomp) stomp = note;
                            splash |= note.IsSplash;
                        }
                        closed |= note.Pad == (int) EliteDrumPad.HiHat && note.IsClosed;
                        secondKick |= note.Pad == (int) EliteDrumPad.Kick && note.IsDoubleKick;
                    }
                } while (i < chords.Count && chords[i].Tick == tick);

                if (stomp != null)
                {
                    if (tick >= rangeStart)
                    {
                        uint start = (uint) Math.Max(rangeStart, (long) tick - 2L * resolution);
                        if (lastStomp.HasValue) start = Math.Max(start, lastStomp.Value);
                        if (lastClosed.HasValue) start = Math.Max(start, lastClosed.Value);
                        bool recentlyClosed = lastClosed.HasValue && (ulong) (tick - lastClosed.Value) * 2 < resolution;
                        if (showLeadIns && footMayBeAway && !recentlyClosed && start < tick)
                        {
                            // Existing ringing tails keep their own visual. Fill only the gaps.
                            while (nextTail < ringing.Count && ringing[nextTail].EndTick <= start) nextTail++;
                            uint cursor = start;
                            for (int j = nextTail; j < ringing.Count && ringing[j].StartTick < tick; j++)
                            {
                                var tail = ringing[j];
                                if (cursor < tail.StartTick)
                                    cues.Add(new HiHatStompCue(stomp, cursor, tail.StartTick, start));
                                cursor = Math.Max(cursor, tail.EndTick);
                            }
                            if (cursor < tick) cues.Add(new HiHatStompCue(stomp, cursor, tick, start));
                        }
                        cues.Add(new HiHatStompCue(stomp, tick, tick, tick));
                    }
                    lastStomp = tick;
                }
                if (secondKick) footMayBeAway = true;
                if (closed || splash || stomp != null) footMayBeAway = false;
                if (closed) lastClosed = tick;
            }

            return cues;
        }
    }
}
