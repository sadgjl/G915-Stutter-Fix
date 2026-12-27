using System.Collections.Generic;
using Xunit;

namespace KeyboardRepeatFilter.Tests
{
    // Characterization tests for the keyboard debounce state machine. Time is
    // fake: the engine is built with 1000 ticks/second, so timestamps below
    // are milliseconds. Sequences start at t=10000 because a fresh engine's
    // last-up time is 0 (in production Stopwatch timestamps are huge).
    public class KeyboardDebounceEngineTests
    {
        private const int A = 0x41;
        private const int B = 0x42;
        private const int C = 0x43;
        private const int I = 0x49;
        private const int Back = 0x08;
        private const int CapsLock = 0x14;
        private const int LControl = 0xA2;
        private const int RControl = 0xA3;

        private static KeyboardDebounceEngine Engine(FilterConfig config = null)
        {
            return new KeyboardDebounceEngine(config ?? new FilterConfig(), 1000, out _);
        }

        private static DebounceResult Down(KeyboardDebounceEngine e, int vk, long t,
            bool synthetic = false, bool own = false) =>
            e.Process(vk, isDown: true, t, synthetic, own, extended: false, scanCode: 0);

        private static DebounceResult Up(KeyboardDebounceEngine e, int vk, long t,
            bool synthetic = false, bool own = false, bool extended = false, uint scan = 0) =>
            e.Process(vk, isDown: false, t, synthetic, own, extended, scan);

        // ---- BlockRepress (default mode) ----

        [Fact]
        public void BlockRepress_BounceDownAndItsUpAreSwallowed()
        {
            var e = Engine();
            Assert.Equal(DebounceDecision.Pass, Down(e, A, 10000).Decision);
            Assert.Equal(DebounceDecision.Pass, Up(e, A, 10050).Decision);

            var bounce = Down(e, A, 10060); // 10ms after release: chatter
            Assert.Equal(DebounceDecision.Swallow, bounce.Decision);
            Assert.True(bounce.LogFiltered);

            // The bounce's own key-up is swallowed too, keeping the stream
            // balanced (no down/up/up for Sticky Keys to misread).
            Assert.Equal(DebounceDecision.Swallow, Up(e, A, 10065).Decision);
        }

        [Fact]
        public void GapMsReportsRepeatGapForCalibration()
        {
            var e = Engine();
            Assert.Equal(-1, Down(e, A, 10000).GapMs); // no prior up observed
            Up(e, A, 10050);

            var bounce = Down(e, A, 10070); // 20ms gap, filtered
            Assert.Equal(20.0, bounce.GapMs);
            Up(e, A, 10075); // bounce up swallowed; last-up stays 10050

            var legit = Down(e, A, 10110); // 60ms after the genuine up
            Assert.Equal(DebounceDecision.Pass, legit.Decision);
            Assert.Equal(60.0, legit.GapMs);

            Up(e, A, 10160);
            Assert.Equal(-1, Down(e, A, 10500).GapMs); // >200ms: not calibration data
        }

        [Fact]
        public void BlockRepress_LegitRepeatAfterThresholdPasses()
        {
            var e = Engine();
            Down(e, A, 10000);
            Up(e, A, 10050);
            Assert.Equal(DebounceDecision.Pass, Down(e, A, 10100).Decision); // 50ms later
        }

        [Fact]
        public void BlockRepress_RepeatExactlyAtThresholdPasses_OneMsBeforeSwallowed()
        {
            var e = Engine(); // default threshold 28ms
            Down(e, A, 10000);
            Up(e, A, 10050);
            Assert.Equal(DebounceDecision.Swallow, Down(e, A, 10077).Decision); // 27ms

            var e2 = Engine();
            Down(e2, A, 10000);
            Up(e2, A, 10050);
            Assert.Equal(DebounceDecision.Pass, Down(e2, A, 10078).Decision); // exactly 28ms
        }

        [Fact]
        public void BlockRepress_AutoRepeatOfHeldKeyPasses()
        {
            var e = Engine();
            Down(e, A, 10000);
            // Held key auto-repeats: down events with no up between them.
            Assert.Equal(DebounceDecision.Pass, Down(e, A, 10005).Decision);
            Assert.Equal(DebounceDecision.Pass, Down(e, A, 10010).Decision);
            Assert.Equal(DebounceDecision.Pass, Up(e, A, 10100).Decision);
        }

        [Fact]
        public void BlockRepress_GenuinePressCancelsPendingUpSwallow()
        {
            var e = Engine();
            Down(e, A, 10000);
            Up(e, A, 10050);
            Assert.Equal(DebounceDecision.Swallow, Down(e, A, 10060).Decision); // bounce
            // A genuine press after the threshold: its release must not be
            // mistaken for the bounce's up.
            Assert.Equal(DebounceDecision.Pass, Down(e, A, 10100).Decision);
            Assert.Equal(DebounceDecision.Pass, Up(e, A, 10150).Decision);
        }

        [Fact]
        public void BlockRepress_KeysAreIndependent()
        {
            var e = Engine();
            Down(e, A, 10000);
            Up(e, A, 10050);
            Assert.Equal(DebounceDecision.Pass, Down(e, B, 10055).Decision);
            Assert.Equal(DebounceDecision.Swallow, Down(e, A, 10060).Decision);
        }

        // ---- BlockRelease ----

        private static KeyboardDebounceEngine ReleaseEngine(FilterConfig config = null)
        {
            config = config ?? new FilterConfig();
            config.FilterMode = "BlockRelease";
            return Engine(config);
        }

        [Fact]
        public void BlockRelease_UpIsDeferredThenClaimedByTimer()
        {
            var e = ReleaseEngine();
            Assert.Equal(DebounceDecision.Pass, Down(e, A, 10000).Decision);
            Assert.Equal(DebounceDecision.DeferUp, Up(e, A, 10050, extended: true, scan: 30).Decision);

            Assert.True(e.TryClaimPendingUp(A, out bool extended, out uint scan));
            Assert.True(extended);
            Assert.Equal(30u, scan);
            // Claimed once only.
            Assert.False(e.TryClaimPendingUp(A, out _, out _));
        }

        [Fact]
        public void BlockRelease_BounceDownCancelsPendingUpAndKeyStaysHeld()
        {
            var e = ReleaseEngine();
            Down(e, A, 10000);
            Assert.Equal(DebounceDecision.DeferUp, Up(e, A, 10050).Decision);

            var bounce = Down(e, A, 10060);
            Assert.Equal(DebounceDecision.Swallow, bounce.Decision);
            Assert.True(bounce.CancelReleaseTimer);
            Assert.True(bounce.LogFiltered);

            // Nothing left for the timer to emit; the key is still held, so
            // its real release later is deferred again.
            Assert.False(e.TryClaimPendingUp(A, out _, out _));
            Assert.Equal(DebounceDecision.DeferUp, Up(e, A, 10200).Decision);
        }

        [Fact]
        public void BlockRelease_SecondUpWhileDeferredStaysSwallowed()
        {
            var e = ReleaseEngine();
            Down(e, A, 10000);
            Assert.Equal(DebounceDecision.DeferUp, Up(e, A, 10050).Decision);
            Assert.Equal(DebounceDecision.Swallow, Up(e, A, 10055).Decision);
            Assert.True(e.TryClaimPendingUp(A, out _, out _));
        }

        [Fact]
        public void BlockRelease_UnmatchedUpPassesUntouched()
        {
            var e = ReleaseEngine();
            // Down never observed (held across a restart / elevated bypass).
            Assert.Equal(DebounceDecision.Pass, Up(e, A, 10000).Decision);
            Assert.False(e.TryClaimPendingUp(A, out _, out _));
        }

        [Fact]
        public void BlockRelease_ClaimAllPendingUpsFlushesEverything()
        {
            var e = ReleaseEngine();
            Down(e, A, 10000);
            Down(e, B, 10000);
            Up(e, A, 10050, scan: 30);
            Up(e, B, 10050, extended: true, scan: 48);

            var claimed = e.ClaimAllPendingUps();
            Assert.Equal(2, claimed.Count);
            Assert.Contains(claimed, c => c.Vk == A && c.Scan == 30u && !c.Extended);
            Assert.Contains(claimed, c => c.Vk == B && c.Scan == 48u && c.Extended);
            Assert.Empty(e.ClaimAllPendingUps());
        }

        [Fact]
        public void BlockRelease_ThresholdMsRoundsUp()
        {
            var config = new FilterConfig { MinRepeatIntervalMs = 28.2 };
            var e = ReleaseEngine(config);
            Assert.Equal(29, e.ThresholdMs(A));
        }

        // ---- Exclusions ----

        [Fact]
        public void CapsLockIsAlwaysExcluded()
        {
            var config = new FilterConfig { ExcludedKeys = new string[0] };
            var e = Engine(config);
            Down(e, CapsLock, 10000);
            Up(e, CapsLock, 10050);
            Assert.Equal(DebounceDecision.Pass, Down(e, CapsLock, 10055).Decision);
        }

        [Fact]
        public void DefaultExclusionsCoverBackspace()
        {
            var e = Engine();
            Down(e, Back, 10000);
            Up(e, Back, 10050);
            Assert.Equal(DebounceDecision.Pass, Down(e, Back, 10055).Decision);
        }

        [Fact]
        public void GenericCtrlExcludesBothSides()
        {
            var config = new FilterConfig { ExcludedKeys = new[] { "Ctrl" } };
            var e = Engine(config);
            foreach (var vk in new[] { LControl, RControl })
            {
                Down(e, vk, 10000);
                Up(e, vk, 10050);
                Assert.Equal(DebounceDecision.Pass, Down(e, vk, 10055).Decision);
                Up(e, vk, 10100);
            }
        }

        [Fact]
        public void LegacyNumericExclusionsStillWork()
        {
            var config = new FilterConfig
            {
                ExcludedKeys = new string[0],
                ExcludedVkCodes = new[] { A },
            };
            var e = Engine(config);
            Down(e, A, 10000);
            Up(e, A, 10050);
            Assert.Equal(DebounceDecision.Pass, Down(e, A, 10055).Decision);
        }

        [Fact]
        public void UnrecognizedKeyNamesAreReportedAndIgnored()
        {
            var config = new FilterConfig { ExcludedKeys = new[] { "NoSuchKey" } };
            var e = new KeyboardDebounceEngine(config, 1000, out List<string> unresolved);
            Assert.Contains("NoSuchKey", unresolved);
            // Filtering still works for real keys.
            Down(e, A, 10000);
            Up(e, A, 10050);
            Assert.Equal(DebounceDecision.Swallow, Down(e, A, 10060).Decision);
        }

        // ---- Per-key thresholds ----

        [Fact]
        public void PerKeyThresholdOverridesGlobal()
        {
            var config = new FilterConfig
            {
                PerKeyMinRepeatIntervalMs = new Dictionary<string, double> { { "I", 40.0 } },
            };
            var e = Engine(config);
            Down(e, I, 10000);
            Up(e, I, 10050);
            Down(e, A, 10000);
            Up(e, A, 10050);
            // 35ms after release: bounce for I (40ms), legit for A (28ms).
            Assert.Equal(DebounceDecision.Swallow, Down(e, I, 10085).Decision);
            Assert.Equal(DebounceDecision.Pass, Down(e, A, 10085).Decision);
        }

        [Fact]
        public void NegativePerKeyThresholdIsIgnored()
        {
            var config = new FilterConfig
            {
                PerKeyMinRepeatIntervalMs = new Dictionary<string, double> { { "I", -5.0 } },
            };
            var e = Engine(config);
            Down(e, I, 10000);
            Up(e, I, 10050);
            Assert.Equal(DebounceDecision.Swallow, Down(e, I, 10060).Decision); // global 28ms applies
        }

        // ---- Synthetic input ----

        [Fact]
        public void SyntheticInputPassesAndDoesNotFeedState()
        {
            var e = Engine();
            Assert.Equal(DebounceDecision.Pass, Down(e, A, 10000, synthetic: true).Decision);
            Assert.Equal(DebounceDecision.Pass, Up(e, A, 10010, synthetic: true).Decision);
            // The synthetic pair left no last-up behind, so a physical press
            // right after is genuine, not a bounce.
            Assert.Equal(DebounceDecision.Pass, Down(e, A, 10015).Decision);
        }

        [Fact]
        public void FilterSyntheticKeysOptsIntoFilteringInjectedInput()
        {
            var config = new FilterConfig { FilterSyntheticKeys = true };
            var e = Engine(config);
            Down(e, A, 10000, synthetic: true);
            Up(e, A, 10050, synthetic: true);
            Assert.Equal(DebounceDecision.Swallow, Down(e, A, 10060, synthetic: true).Decision);
        }

        [Fact]
        public void OwnInjectionsAlwaysPass()
        {
            var config = new FilterConfig { FilterSyntheticKeys = true };
            config.FilterMode = "BlockRelease";
            var e = Engine(config);
            Down(e, A, 10000);
            Assert.Equal(DebounceDecision.DeferUp, Up(e, A, 10050).Decision);
            // The re-emitted key-up carries our marker and must not re-enter
            // the state machine; the pending claim is unaffected.
            Assert.Equal(DebounceDecision.Pass, Up(e, A, 10080, synthetic: true, own: true).Decision);
            Assert.True(e.TryClaimPendingUp(A, out _, out _));
        }

        // ---- Burst bypass ----

        [Fact]
        public void BurstBypass_SustainedMachineSpeedSuspendsFiltering()
        {
            var config = new FilterConfig { BurstBypass = true };
            var e = Engine(config);
            Down(e, A, 10000);
            Up(e, A, 10010);
            Down(e, B, 10020); // gap 20ms: streak 1
            Up(e, B, 10025);
            // Gap 15ms: streak 2, burst active. A repeats 25ms after its
            // release, inside the 28ms threshold, but passes in a burst.
            Assert.Equal(DebounceDecision.Pass, Down(e, A, 10035).Decision);
        }

        [Fact]
        public void BurstBypass_SingleFastGapDoesNotSuspendFiltering()
        {
            // Threshold 40ms so a bounce can arrive after a non-fast gap.
            var config = new FilterConfig { BurstBypass = true, MinRepeatIntervalMs = 40 };
            var e = Engine(config);
            Down(e, A, 10000);
            Up(e, A, 10010);
            Down(e, B, 10020); // one fast gap: exactly what a stutter looks like
            Up(e, B, 10025);
            // Gap of 25ms is not machine-speed, so the streak resets and A's
            // bounce (35ms after its release, inside the 40ms threshold) is
            // filtered as usual.
            Assert.Equal(DebounceDecision.Swallow, Down(e, A, 10045).Decision);
        }

        [Fact]
        public void BurstBypass_OffByDefault()
        {
            var e = Engine();
            Down(e, A, 10000);
            Up(e, A, 10010);
            Down(e, B, 10020);
            Up(e, B, 10025);
            Assert.Equal(DebounceDecision.Swallow, Down(e, A, 10035).Decision);
        }

        [Fact]
        public void BurstBypass_BlockReleaseCancelsPendingUp()
        {
            var config = new FilterConfig { BurstBypass = true, FilterMode = "BlockRelease" };
            var e = Engine(config);
            Down(e, A, 10000);
            Assert.Equal(DebounceDecision.DeferUp, Up(e, A, 10010).Decision);
            Down(e, B, 10020);
            Down(e, C, 10030); // burst active now
            var result = Down(e, A, 10040);
            Assert.Equal(DebounceDecision.Pass, result.Decision);
            Assert.True(result.CancelReleaseTimer);
            Assert.False(e.TryClaimPendingUp(A, out _, out _));
        }

        // ---- Config defaults (phase 1 privacy defaults) ----

        [Fact]
        public void ConfigDefaultsArePrivate()
        {
            var config = new FilterConfig();
            Assert.Equal("Info", config.LogLevel);
            Assert.Contains("LocalAppData", config.LogFilePath);
        }
    }
}
