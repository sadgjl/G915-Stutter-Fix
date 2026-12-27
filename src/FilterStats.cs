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
    ///
    /// Version 2 adds timing diagnostics (phase 3), all aggregate histograms,
    /// still no timestamps or sequence: hook-callback duration per mode,
    /// BlockRelease key-up re-emission overshoot per threshold, and per-key
    /// up->down gap buckets (0-200 ms) with the largest filtered gap, which
    /// the heatmap turns into a threshold-calibration suggestion.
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

        // Histogram bucket upper bounds; each histogram has one extra slot
        // for "above the last bound".
        public static readonly double[] CallbackBucketsUs = { 10, 25, 50, 100, 250, 500, 1000 };
        public static readonly double[] ReleaseBucketsMs = { 1, 2, 5, 10, 15, 25 };
        public static readonly double[] GapBucketsMs = { 10, 20, 30, 40, 60, 100, 200 };

        private static readonly Dictionary<string, long[]> CallbackUs =
            new Dictionary<string, long[]>();
        private static readonly Dictionary<int, long[]> ReleaseOvershootMs =
            new Dictionary<int, long[]>();
        private static readonly Dictionary<string, long[]> Gaps =
            new Dictionary<string, long[]>();
        private static readonly Dictionary<string, double> MaxFilteredGapMs =
            new Dictionary<string, double>();

        public static void Configure(string path, bool enabled)
        {
            lock (Sync)
            {
                FlushLocked();
                Days.Clear();
                CallbackUs.Clear();
                ReleaseOvershootMs.Clear();
                Gaps.Clear();
                MaxFilteredGapMs.Clear();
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

        // Hook-callback duration histogram, keyed by mode
        // ("BlockRepress" / "BlockRelease" / "Mouse").
        public static void RecordCallback(string mode, double durationUs)
        {
            if (!_enabled || string.IsNullOrEmpty(mode))
            {
                return;
            }

            lock (Sync)
            {
                if (!_enabled)
                {
                    return;
                }

                if (!CallbackUs.TryGetValue(mode, out var buckets))
                {
                    buckets = new long[CallbackBucketsUs.Length + 1];
                    CallbackUs[mode] = buckets;
                }
                buckets[BucketIndex(CallbackBucketsUs, durationUs)]++;
                _dirty = true;
            }
        }

        // How late a deferred BlockRelease key-up was re-emitted past its
        // scheduled threshold, keyed by that threshold.
        public static void RecordReleaseOvershoot(int thresholdMs, double overshootMs)
        {
            if (!_enabled)
            {
                return;
            }

            lock (Sync)
            {
                if (!_enabled)
                {
                    return;
                }

                if (!ReleaseOvershootMs.TryGetValue(thresholdMs, out var buckets))
                {
                    buckets = new long[ReleaseBucketsMs.Length + 1];
                    ReleaseOvershootMs[thresholdMs] = buckets;
                }
                buckets[BucketIndex(ReleaseBucketsMs, overshootMs)]++;
                _dirty = true;
            }
        }

        // One up->down repeat gap (0-200 ms) for a key; filtered says the
        // repeat was swallowed as chatter.
        public static void RecordGap(string key, double gapMs, bool filtered)
        {
            if (!_enabled || string.IsNullOrEmpty(key) || gapMs < 0 || gapMs > 200)
            {
                return;
            }

            lock (Sync)
            {
                if (!_enabled)
                {
                    return;
                }

                if (!Gaps.TryGetValue(key, out var buckets))
                {
                    buckets = new long[GapBucketsMs.Length];
                    Gaps[key] = buckets;
                }
                buckets[BucketIndex(GapBucketsMs, gapMs)]++;

                if (filtered &&
                    (!MaxFilteredGapMs.TryGetValue(key, out double max) || gapMs > max))
                {
                    MaxFilteredGapMs[key] = gapMs;
                }
                _dirty = true;
            }
        }

        private static int BucketIndex(double[] bounds, double value)
        {
            for (int i = 0; i < bounds.Length; i++)
            {
                if (value <= bounds[i])
                {
                    return i;
                }
            }
            return bounds.Length;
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

                if (root["timing"] is JObject timing)
                {
                    LoadHistograms(timing["callbackUs"] as JObject,
                        CallbackBucketsUs.Length + 1,
                        (name, buckets) => CallbackUs[name] = buckets);
                    LoadHistograms(timing["releaseOvershootMs"] as JObject,
                        ReleaseBucketsMs.Length + 1,
                        (name, buckets) =>
                        {
                            if (int.TryParse(name, out int threshold))
                            {
                                ReleaseOvershootMs[threshold] = buckets;
                            }
                        });
                }

                if (root["gaps"] is JObject gaps)
                {
                    foreach (var keyProp in gaps.Properties())
                    {
                        if (!(keyProp.Value is JObject gapObj))
                        {
                            continue;
                        }

                        var buckets = ReadBuckets(gapObj["buckets"] as JArray,
                            GapBucketsMs.Length);
                        if (buckets != null)
                        {
                            Gaps[keyProp.Name] = buckets;
                        }
                        if (gapObj["maxFilteredMs"] != null)
                        {
                            MaxFilteredGapMs[keyProp.Name] =
                                (double)gapObj["maxFilteredMs"];
                        }
                    }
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
                CallbackUs.Clear();
                ReleaseOvershootMs.Clear();
                Gaps.Clear();
                MaxFilteredGapMs.Clear();
                _since = DateTime.Now;
            }
        }

        private static void LoadHistograms(JObject obj, int length,
            Action<string, long[]> store)
        {
            if (obj == null)
            {
                return;
            }

            foreach (var prop in obj.Properties())
            {
                var buckets = ReadBuckets(prop.Value as JArray, length);
                if (buckets != null)
                {
                    store(prop.Name, buckets);
                }
            }
        }

        private static long[] ReadBuckets(JArray array, int length)
        {
            if (array == null)
            {
                return null;
            }

            var buckets = new long[length];
            for (int i = 0; i < Math.Min(length, array.Count); i++)
            {
                buckets[i] = (long)array[i];
            }
            return buckets;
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

                var callbackUs = new JObject();
                foreach (var kvp in CallbackUs)
                {
                    callbackUs[kvp.Key] = new JArray(kvp.Value);
                }

                var releaseOvershoot = new JObject();
                foreach (var kvp in ReleaseOvershootMs)
                {
                    releaseOvershoot[kvp.Key.ToString()] = new JArray(kvp.Value);
                }

                var gaps = new JObject();
                foreach (var kvp in Gaps)
                {
                    var gapObj = new JObject { ["buckets"] = new JArray(kvp.Value) };
                    if (MaxFilteredGapMs.TryGetValue(kvp.Key, out double max))
                    {
                        gapObj["maxFilteredMs"] = Math.Round(max, 1);
                    }
                    gaps[kvp.Key] = gapObj;
                }

                var root = new JObject
                {
                    ["version"] = 2,
                    ["since"] = _since.ToString("yyyy-MM-ddTHH:mm:ss"),
                    ["days"] = days,
                    ["timing"] = new JObject
                    {
                        ["callbackUs"] = callbackUs,
                        ["releaseOvershootMs"] = releaseOvershoot,
                    },
                    ["gaps"] = gaps,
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
