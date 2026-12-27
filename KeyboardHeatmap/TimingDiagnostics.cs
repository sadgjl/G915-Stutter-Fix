using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace KeyboardHeatmap
{
    public sealed class KeyGap
    {
        // Repeat-gap buckets: <=10, 20, 30, 40, 60, 100, 200 ms.
        public long[] Buckets;
        public double? MaxFilteredMs;
    }

    /// <summary>
    /// Timing diagnostics from stats.json v2 (phase 3): aggregate histograms
    /// only - hook-callback duration per mode, BlockRelease key-up
    /// re-emission overshoot per threshold, and per-key up->down repeat gaps
    /// for threshold calibration. Parsed with regexes like the rest of the
    /// heatmap, so it keeps zero external dependencies.
    /// </summary>
    public sealed class TimingDiagnostics
    {
        // Callback-duration buckets (microseconds): <=10, 25, 50, 100, 250,
        // 500, 1000, above. Keyed by mode.
        public readonly Dictionary<string, long[]> CallbackUs =
            new Dictionary<string, long[]>();
        // Release-overshoot buckets (ms): <=1, 2, 5, 10, 15, 25, above.
        // Keyed by the configured threshold.
        public readonly Dictionary<int, long[]> ReleaseOvershootMs =
            new Dictionary<int, long[]>();
        public readonly Dictionary<string, KeyGap> Gaps =
            new Dictionary<string, KeyGap>();

        private static readonly Regex CallbackRegex = new Regex(
            @"""callbackUs""\s*:\s*\{(?<body>[^}]*)\}", RegexOptions.Compiled);
        private static readonly Regex ReleaseRegex = new Regex(
            @"""releaseOvershootMs""\s*:\s*\{(?<body>[^}]*)\}", RegexOptions.Compiled);
        private static readonly Regex HistogramRegex = new Regex(
            @"""(?<name>[A-Za-z0-9]+)""\s*:\s*\[(?<vals>[0-9,\s]+)\]", RegexOptions.Compiled);
        private static readonly Regex GapRegex = new Regex(
            @"""(?<key>[A-Za-z0-9_=]+)""\s*:\s*\{""buckets""\s*:\s*\[(?<vals>[0-9,\s]+)\](?:\s*,\s*""maxFilteredMs""\s*:\s*(?<max>[0-9.]+))?\}",
            RegexOptions.Compiled);

        // Null when the stats file is missing or predates diagnostics.
        public static TimingDiagnostics Parse(string statsPath)
        {
            if (!File.Exists(statsPath))
            {
                return null;
            }

            string text;
            try
            {
                text = File.ReadAllText(statsPath);
            }
            catch
            {
                return null;
            }

            var diag = new TimingDiagnostics();

            var callback = CallbackRegex.Match(text);
            if (callback.Success)
            {
                foreach (Match m in HistogramRegex.Matches(callback.Groups["body"].Value))
                {
                    diag.CallbackUs[m.Groups["name"].Value] = ParseLongs(m.Groups["vals"].Value);
                }
            }

            var release = ReleaseRegex.Match(text);
            if (release.Success)
            {
                foreach (Match m in HistogramRegex.Matches(release.Groups["body"].Value))
                {
                    if (int.TryParse(m.Groups["name"].Value, out int threshold))
                    {
                        diag.ReleaseOvershootMs[threshold] = ParseLongs(m.Groups["vals"].Value);
                    }
                }
            }

            foreach (Match m in GapRegex.Matches(text))
            {
                var gap = new KeyGap { Buckets = ParseLongs(m.Groups["vals"].Value) };
                if (m.Groups["max"].Success &&
                    double.TryParse(m.Groups["max"].Value, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double max))
                {
                    gap.MaxFilteredMs = max;
                }
                diag.Gaps[m.Groups["key"].Value] = gap;
            }

            return diag.CallbackUs.Count == 0 && diag.ReleaseOvershootMs.Count == 0 &&
                   diag.Gaps.Count == 0 ? null : diag;
        }

        private static long[] ParseLongs(string csv)
        {
            var parts = csv.Split(',');
            var values = new long[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                long.TryParse(parts[i].Trim(), out values[i]);
            }
            return values;
        }
    }
}
