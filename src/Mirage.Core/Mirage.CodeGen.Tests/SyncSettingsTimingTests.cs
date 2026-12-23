using Xunit;

namespace Mirage.CodeGen.Tests
{
    /// <summary>
    /// SyncSettings timing from the built runtime, without the Godot engine. The clock is simulated the way a tick runner
    /// feeds it: tick * (1/60) as a float.
    /// </summary>
    public class SyncSettingsTimingTests
    {
        private const double Tick = 1.0 / 60;

        /// <summary>Syncs of an always-dirty node over <paramref name="ticks"/> ticks, and the tick gaps between them.</summary>
        private static (int syncs, HashSet<int> gaps) Simulate(SyncTiming timing, float interval, int ticks, int firstTick = 0)
        {
            var settings = new SyncSettings(SyncFrom.Server, SyncTo.ObserversOnly, timing, interval);
            var next = 0f;
            var syncs = 0;
            var last = -1;
            var gaps = new HashSet<int>();
            for (var tick = firstTick; tick < firstTick + ticks; tick++)
            {
                var now = (float)(tick * Tick);
                if (!SyncSettings.IsTimeToSync(now, next, interval))
                    continue;
                settings.UpdateTime(ref next, now);
                syncs++;
                if (last >= 0)
                    gaps.Add(tick - last);
                last = tick;
            }
            return (syncs, gaps);
        }

        /// <summary>
        /// An interval of 0.1 on a 60 Hz tick clock is exactly 6 ticks. Without the tolerance, now >= last + 0.1f missed by
        /// one ulp about a third of the time and the sync slipped to 7 ticks (9.55 syncs per second).
        /// </summary>
        [Theory]
        [InlineData(0.1f, 6)]
        [InlineData(0.05f, 3)]
        [InlineData(0.2f, 12)]
        public void Variable_IntervalIsWholeTicks_OnTickTime(float interval, int ticksPerSync)
        {
            var (syncs, gaps) = Simulate(SyncTiming.Variable, interval, 60 * 60);
            Assert.Equal(new HashSet<int> { ticksPerSync }, gaps);
            Assert.Equal(60 * 60 / ticksPerSync, syncs);
        }

        /// <summary>The same late in a long session, where the float clock is coarser.</summary>
        [Fact]
        public void Variable_IntervalIsWholeTicks_AnHourIn()
        {
            var (_, gaps) = Simulate(SyncTiming.Variable, 0.1f, 60 * 60, firstTick: 60 * 60 * 60);
            Assert.Equal(new HashSet<int> { 6 }, gaps);
        }

        /// <summary>
        /// Fixed timing after an idle period: nextSyncTime was far in the past, and the node synced on every tick until it
        /// caught up (30 syncs in half a second). Now it syncs once and then every interval.
        /// </summary>
        [Fact]
        public void Fixed_DoesNotBurstAfterIdle()
        {
            var settings = new SyncSettings(SyncFrom.Server, SyncTo.ObserversOnly, SyncTiming.Fixed, 0.1f);
            var next = 0f;
            // synced once at the start, then nothing changed for 5 s
            settings.UpdateTime(ref next, (float)Tick);

            var syncs = 0;
            for (var tick = 300; tick < 330; tick++)
            {
                var now = (float)(tick * Tick);
                if (!SyncSettings.IsTimeToSync(now, next, 0.1f))
                    continue;
                settings.UpdateTime(ref next, now);
                syncs++;
            }
            Assert.InRange(syncs, 5, 6);
        }

        /// <summary>Fixed timing keeps its cadence: 10 syncs per second for an interval of 0.1.</summary>
        [Fact]
        public void Fixed_KeepsCadence()
        {
            var (syncs, gaps) = Simulate(SyncTiming.Fixed, 0.1f, 60 * 60);
            Assert.Equal(new HashSet<int> { 6 }, gaps);
            Assert.Equal(600, syncs);
        }

        /// <summary>Syncs of an always-dirty Fixed node over <paramref name="ticks"/> ticks from <paramref name="firstTick"/>, starting from <paramref name="next"/>.</summary>
        private static (int syncs, HashSet<int> gaps) SimulateFixedFrom(float next, float interval, int firstTick, int ticks)
        {
            var settings = new SyncSettings(SyncFrom.Server, SyncTo.ObserversOnly, SyncTiming.Fixed, interval);
            var syncs = 0;
            var last = -1;
            var gaps = new HashSet<int>();
            for (var tick = firstTick; tick < firstTick + ticks; tick++)
            {
                var now = (float)(tick * Tick);
                if (!SyncSettings.IsTimeToSync(now, next, interval))
                    continue;
                settings.UpdateTime(ref next, now);
                syncs++;
                if (last >= 0)
                    gaps.Add(tick - last);
                last = tick;
            }
            return (syncs, gaps);
        }

        /// <summary>
        /// Fixed timing with a next sync time left from an earlier clock (a 20-minute session; the new clock starts at 0):
        /// the stale rule makes it due, and each sync added one interval, which kept it more than two intervals ahead, so
        /// the node synced on every tick (600 syncs in 10 s instead of 100) until the new clock caught up.
        /// </summary>
        [Fact]
        public void Fixed_NextSyncTimeFromAnEarlierClock_KeepsCadence()
        {
            var (syncs, gaps) = SimulateFixedFrom(next: 1200.1f, interval: 0.1f, firstTick: 1, ticks: 600);
            Assert.Equal(new HashSet<int> { 6 }, gaps);
            Assert.InRange(syncs, 100, 101);
        }

        /// <summary>
        /// Fixed timing after UpdateTime ran on every tick without a sync (as the no-observers path did for an object that
        /// changed every tick, e.g. on a dedicated server before the first client joined): the next sync time ran 0.083 s
        /// ahead per tick, and once observed the node synced on every tick until the clock caught up.
        /// </summary>
        [Fact]
        public void Fixed_AfterUpdatesWithoutSyncs_KeepsCadence()
        {
            var settings = new SyncSettings(SyncFrom.Server, SyncTo.ObserversOnly, SyncTiming.Fixed, 0.1f);
            var next = 0f;
            for (var tick = 1; tick <= 600; tick++)
                settings.UpdateTime(ref next, (float)(tick * Tick));
            Assert.True(next <= (float)(600 * Tick) + 0.1f + SyncSettings.TIME_EPSILON, $"next sync time {next} is at most one interval ahead of {600 * Tick}");

            var (syncs, gaps) = SimulateFixedFrom(next, interval: 0.1f, firstTick: 601, ticks: 600);
            Assert.Equal(new HashSet<int> { 6 }, gaps);
            Assert.InRange(syncs, 100, 101);
        }

        /// <summary>
        /// A next sync time from an earlier clock (a session that ran for 20 minutes) must not hold back changes on a new
        /// clock that starts at 0 again.
        /// </summary>
        [Fact]
        public void NextSyncTimeFromAnEarlierClock_IsDue()
        {
            Assert.True(SyncSettings.IsTimeToSync(now: 0.5f, nextSyncTime: 1200.1f, interval: 0.1f));
            // a legitimate next sync time is at most one interval ahead
            Assert.False(SyncSettings.IsTimeToSync(now: 0.5f, nextSyncTime: 0.6f, interval: 0.1f));
            Assert.False(SyncSettings.IsTimeToSync(now: 0.5f, nextSyncTime: 0.65f, interval: 0.1f));
        }
    }
}
