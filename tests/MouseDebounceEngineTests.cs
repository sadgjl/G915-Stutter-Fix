using System.Collections.Generic;
using Xunit;

namespace KeyboardRepeatFilter.Tests
{
    // Characterization tests for the mouse debounce state machine.
    // 1000 ticks/second, so timestamps are milliseconds; sequences start at
    // t=10000 for the same reason as the keyboard tests.
    public class MouseDebounceEngineTests
    {
        private const int Left = 0;
        private const int Right = 1;
        private const int X1 = 3;
        private const int X2 = 4;

        private static MouseDebounceEngine Engine(FilterConfig config = null)
        {
            return new MouseDebounceEngine(config ?? new FilterConfig(), 1000, out _);
        }

        [Fact]
        public void BounceDownIsSwallowed()
        {
            var e = Engine(); // default mouse threshold 50ms
            Assert.False(e.Process(Left, isDown: true, 10000));
            Assert.False(e.Process(Left, isDown: false, 10080));
            Assert.True(e.Process(Left, isDown: true, 10090)); // 10ms later: chatter
        }

        [Fact]
        public void TrailingBounceUpPassesThrough()
        {
            // Pinned as a conscious decision: unlike the keyboard filter, the
            // mouse filter does not swallow the bounce's button-up. A stray up
            // with no matching down is harmless, and this is how the original
            // filter behaved.
            var e = Engine();
            e.Process(Left, isDown: true, 10000);
            e.Process(Left, isDown: false, 10080);
            Assert.True(e.Process(Left, isDown: true, 10090)); // bounce down swallowed
            Assert.False(e.Process(Left, isDown: false, 10095)); // its up passes
        }

        [Fact]
        public void IntentionalDoubleClickPasses()
        {
            var e = Engine();
            e.Process(Left, isDown: true, 10000);
            e.Process(Left, isDown: false, 10080);
            Assert.False(e.Process(Left, isDown: true, 10200)); // 120ms later
        }

        [Fact]
        public void RepeatExactlyAtThresholdPasses()
        {
            var e = Engine();
            e.Process(Left, isDown: true, 10000);
            e.Process(Left, isDown: false, 10080);
            Assert.True(e.Process(Left, isDown: true, 10129)); // 49ms

            var e2 = Engine();
            e2.Process(Left, isDown: true, 10000);
            e2.Process(Left, isDown: false, 10080);
            Assert.False(e2.Process(Left, isDown: true, 10130)); // exactly 50ms
        }

        [Fact]
        public void HeldButtonRepeatDownPasses()
        {
            var e = Engine();
            Assert.False(e.Process(Left, isDown: true, 10000));
            Assert.False(e.Process(Left, isDown: true, 10010));
            Assert.False(e.Process(Left, isDown: false, 10100));
        }

        [Fact]
        public void ButtonsAreIndependent()
        {
            var e = Engine();
            e.Process(Left, isDown: true, 10000);
            e.Process(Left, isDown: false, 10080);
            Assert.False(e.Process(Right, isDown: true, 10085));
            Assert.True(e.Process(Left, isDown: true, 10090));
        }

        [Fact]
        public void ExcludedButtonIsNeverFiltered()
        {
            var config = new FilterConfig { ExcludedMouseButtons = new[] { "Left" } };
            var e = Engine(config);
            e.Process(Left, isDown: true, 10000);
            e.Process(Left, isDown: false, 10080);
            Assert.False(e.Process(Left, isDown: true, 10085));
            // Other buttons still filter.
            e.Process(Right, isDown: true, 10000);
            e.Process(Right, isDown: false, 10080);
            Assert.True(e.Process(Right, isDown: true, 10085));
        }

        [Fact]
        public void ExtraButtonsFilterLikeTheRest()
        {
            var e = Engine();
            foreach (var button in new[] { X1, X2 })
            {
                e.Process(button, isDown: true, 10000);
                e.Process(button, isDown: false, 10080);
                Assert.True(e.Process(button, isDown: true, 10090));
                e.Process(button, isDown: false, 10200);
            }
        }

        [Theory]
        [InlineData("Left", 0)]
        [InlineData("lbutton", 0)]
        [InlineData("Right", 1)]
        [InlineData("Middle", 2)]
        [InlineData("X1", 3)]
        [InlineData("XBUTTON2", 4)]
        [InlineData("Nope", -1)]
        [InlineData("", -1)]
        public void ResolveButtonNames(string token, int expected)
        {
            Assert.Equal(expected, MouseDebounceEngine.ResolveButton(token));
        }

        [Fact]
        public void UnrecognizedButtonNamesAreReported()
        {
            var config = new FilterConfig { ExcludedMouseButtons = new[] { "ScrollWheel" } };
            new MouseDebounceEngine(config, 1000, out List<string> unresolved);
            Assert.Contains("ScrollWheel", unresolved);
        }
    }
}
