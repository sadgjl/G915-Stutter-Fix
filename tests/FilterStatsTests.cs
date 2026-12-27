using System;
using System.IO;
using Newtonsoft.Json.Linq;
using Xunit;

namespace KeyboardRepeatFilter.Tests
{
    public class FilterStatsTests : IDisposable
    {
        private readonly string _dir;
        private readonly string _path;

        public FilterStatsTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "kfr-stats-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _path = Path.Combine(_dir, "stats.json");
        }

        public void Dispose()
        {
            FilterStats.Configure(null, false);
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Fact]
        public void RecordFlushAndReloadKeepsCounts()
        {
            FilterStats.Configure(_path, enabled: true);
            FilterStats.Record("I=73");
            FilterStats.Record("I=73");
            FilterStats.Record("Mouse_Left");
            FilterStats.Flush();

            var root = JObject.Parse(File.ReadAllText(_path));
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            Assert.Equal(2, (int)root["days"][today]["I=73"]);
            Assert.Equal(1, (int)root["days"][today]["Mouse_Left"]);
            Assert.NotNull(root["since"]);

            // Reloading continues from the stored counts, not from zero.
            FilterStats.Configure(_path, enabled: true);
            FilterStats.Record("I=73");
            FilterStats.Flush();
            root = JObject.Parse(File.ReadAllText(_path));
            Assert.Equal(3, (int)root["days"][today]["I=73"]);
        }

        [Fact]
        public void DisabledCollectsNothing()
        {
            FilterStats.Configure(_path, enabled: false);
            FilterStats.Record("I=73");
            FilterStats.Flush();
            Assert.False(File.Exists(_path));
        }

        [Fact]
        public void BrokenStatsFileStartsFresh()
        {
            File.WriteAllText(_path, "{ not json");
            FilterStats.Configure(_path, enabled: true);
            FilterStats.Record("A=65");
            FilterStats.Flush();
            var root = JObject.Parse(File.ReadAllText(_path));
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            Assert.Equal(1, (int)root["days"][today]["A=65"]);
        }
    }
}
