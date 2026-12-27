using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KeyboardRepeatFilter
{
    /// <summary>
    /// Aggregate filtered-event statistics for the heatmap, collected without
    /// Trace logging. Only counts per key per day are kept - no timestamps, no
    /// input sequence - so unlike a Trace log this cannot reconstruct what was
    /// typed. Stored as stats.json next to the log file:
    ///   { "version": 1, "since": "2026-12-27T13:40:00",
    ///     "days": { "2026-12-27": { "I=73": 14, "Mouse_Left": 2 } } }
    /// "since" is when collection first started; the heatmap uses it to merge
    /// older Trace-log history without double-counting.
    ///
    /// Record runs on the hook thread: a dictionary increment under a lock,
    /// no I/O. A timer flushes to disk at most every 30 seconds when dirty,
    /// and Flush is called on exit.
    /// </summary>
    internal static class FilterStats
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, Dictionary<string, int>> Days =
            new Dictionary<string, Dictionary<string, int>>();
        private static string _path;
        private static bool _enabled;
        private static bool _dirty;
        private static DateTime _since;
        private static Timer _flushTimer;

        public static void Configure(string path, bool enabled)
        {
            lock (Sync)
            {
                FlushLocked();
                Days.Clear();
                _path = path;
                _enabled = enabled && !string.IsNullOrEmpty(path);
                _dirty = false;
                _since = DateTime.Now;

                if (_enabled)
                {
                    LoadLocked();
                    if (_flushTimer == null)
                    {
                        _flushTimer = new Timer(_ => Flush(), null, 30000, 30000);
                    }
                }
            }
        }

        public static void Record(string key)
        {
            if (!_enabled || string.IsNullOrEmpty(key))
            {
                return;
            }

            lock (Sync)
            {
                if (!_enabled)
                {
                    return;
                }

                string day = DateTime.Now.ToString("yyyy-MM-dd");
                if (!Days.TryGetValue(day, out var counts))
                {
                    counts = new Dictionary<string, int>();
                    Days[day] = counts;
                }

                counts.TryGetValue(key, out int current);
                counts[key] = current + 1;
                _dirty = true;
            }
        }

        public static void Flush()
        {
            lock (Sync)
            {
                FlushLocked();
            }
        }

        private static void LoadLocked()
        {
            try
            {
                if (!File.Exists(_path))
                {
                    return;
                }

                var root = JObject.Parse(File.ReadAllText(_path));
                if (DateTime.TryParse((string)root["since"], out DateTime since))
                {
                    _since = since;
                }

                if (root["days"] is JObject days)
                {
                    foreach (var dayProp in days.Properties())
                    {
                        if (!(dayProp.Value is JObject countsObj))
                        {
                            continue;
                        }

                        var counts = new Dictionary<string, int>();
                        foreach (var keyProp in countsObj.Properties())
                        {
                            counts[keyProp.Name] = (int)keyProp.Value;
                        }
                        Days[dayProp.Name] = counts;
                    }
                }
            }
            catch
            {
                // A broken stats file must never take the filter down; start
                // fresh and let the next flush overwrite it.
                Days.Clear();
                _since = DateTime.Now;
            }
        }

        private static void FlushLocked()
        {
            if (!_enabled || !_dirty || string.IsNullOrEmpty(_path))
            {
                return;
            }

            try
            {
                var days = new JObject();
                foreach (var day in Days)
                {
                    var counts = new JObject();
                    foreach (var kvp in day.Value)
                    {
                        counts[kvp.Key] = kvp.Value;
                    }
                    days[day.Key] = counts;
                }

                var root = new JObject
                {
                    ["version"] = 1,
                    ["since"] = _since.ToString("yyyy-MM-ddTHH:mm:ss"),
                    ["days"] = days,
                };

                string dir = Path.GetDirectoryName(Path.GetFullPath(_path));
                Directory.CreateDirectory(dir);
                string tmp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(tmp, root.ToString(Formatting.None));
                if (File.Exists(_path))
                {
                    File.Replace(tmp, _path, null);
                }
                else
                {
                    File.Move(tmp, _path);
                }

                _dirty = false;
            }
            catch
            {
                // Statistics are best-effort; retry on the next flush tick.
            }
        }
    }
}
