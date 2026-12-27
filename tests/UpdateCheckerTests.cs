using System;
using Xunit;

namespace KeyboardRepeatFilter.Tests
{
    public class UpdateCheckerTests
    {
        [Theory]
        [InlineData("v3.4.0-fork.1", "3.4.0", 1)]
        [InlineData("3.4.0-fork.12", "3.4.0", 12)]
        [InlineData("v3.4.0", "3.4.0", 0)]
        [InlineData("3.2", "3.2.0", 0)]
        public void TryParseVersionParsesForkTags(string tag, string expected, int expectedFork)
        {
            Assert.True(UpdateChecker.TryParseVersion(tag, out Version version, out int fork));
            Assert.Equal(Version.Parse(expected), version);
            Assert.Equal(expectedFork, fork);
        }

        [Theory]
        [InlineData("")]
        [InlineData("v3.4.0-beta.1")]
        [InlineData("v3.4.0-fork.x")]
        [InlineData("not-a-version")]
        public void TryParseVersionRejectsGarbage(string tag)
        {
            Assert.False(UpdateChecker.TryParseVersion(tag, out _, out _));
        }

        [Fact]
        public void IsNewerComparesBaseThenForkNumber()
        {
            var base340 = new Version(3, 4, 0);
            Assert.True(UpdateChecker.IsNewer(base340, 2, base340, 1));
            Assert.False(UpdateChecker.IsNewer(base340, 1, base340, 1));
            Assert.False(UpdateChecker.IsNewer(base340, 1, base340, 2));
            Assert.True(UpdateChecker.IsNewer(new Version(3, 5, 0), 0, base340, 9));
            Assert.False(UpdateChecker.IsNewer(base340, 9, new Version(3, 5, 0), 0));
        }
    }
}
