using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace KeyboardHeatmap
{
    /// <summary>
    /// Reads stats.json, the aggregate per-key-per-day counts the filter
    /// collects at any log level (no Trace needed):
    ///   { "version": 1, "since": "2026-12-27T13:40:00",
    ///     "days": { "2026-12-27": { "I=73": 14, "Mouse_Left": 2 } } }
    /// Parsed with regexes, like config.json, so the heatmap keeps its zero
    /// external dependencies. Counts are expanded into synthetic filtered
    /// entries stamped at midday of their day, which is all the generator's
    /// per-day aggregation needs.
    /// </summary>
    internal static class StatsParser
    {
        private static readonly Regex SinceRegex =
            new Regex(@"""since""\s*:\s*""(?<v>[^""]+)""", RegexOptions.Compiled);
        private static readonly Regex DayRegex =
            new Regex(@"""(?<day>\d{4}-\d{2}-\d{2})""\s*:\s*\{(?<body>[^}]*)\}", RegexOptions.Compiled);
        private static readonly Regex CountRegex =
            new Regex(@"""(?<key>[A-Za-z0-9_=]+)""\s*:\s*(?<n>\d+)", RegexOptions.Compiled);

        // Returns the expanded entries, or null when no readable stats file
        // exists. since is when aggregate collection started; log entries at
        // or after it duplicate the counts and must be dropped by the caller.
        public static List<LogEntry> ParseFile(string statsPath, out DateTime? since)
        {
            since = null;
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

            var sinceMatch = SinceRegex.Match(text);
            if (sinceMatch.Success &&
                DateTime.TryParse(sinceMatch.Groups["v"].Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out DateTime parsedSince))
            {
                since = parsedSince;
            }

            var entries = new List<LogEntry>();
            foreach (Match dayMatch in DayRegex.Matches(text))
            {
                if (!DateTime.TryParseExact(dayMatch.Groups["day"].Value, "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day))
                {
                    continue;
                }

                foreach (Match countMatch in CountRegex.Matches(dayMatch.Groups["body"].Value))
                {
                    string key = countMatch.Groups["key"].Value;
                    int count = int.Parse(countMatch.Groups["n"].Value, CultureInfo.InvariantCulture);

                    string keyName = key;
                    int? keyCode = null;
                    int eq = key.LastIndexOf('=');
                    if (eq > 0 && int.TryParse(key.Substring(eq + 1), out int code))
                    {
                        keyName = key.Substring(0, eq);
                        keyCode = code;
                    }

                    for (int i = 0; i < count; i++)
                    {
                        entries.Add(new LogEntry
                        {
                            Timestamp = day.AddHours(12),
                            Kind = LogEntryKind.Filtered,
                            KeyName = keyName,
                            KeyCode = keyCode,
                            Action = "filtered",
                        });
                    }
                }
            }

            return entries;
        }
    }
}
