# Timing diagnostics

Phase 3 of the fork plan: numbers instead of feelings. The filter records
aggregate histograms into `stats.json` (next to the log file, config
`CollectStats`, on by default). No timestamps and no input sequence are
stored, so the file still cannot reconstruct what was typed. The heatmap
report shows a "Timing diagnostics" section built from these histograms.

## What is measured

- **Hook callback duration** per mode (`BlockRepress`, `BlockRelease`,
  `Mouse`), buckets in microseconds: <=10, 25, 50, 100, 250, 500, 1000,
  above. This is the number that decides whether Windows might silently
  remove the hook (`LowLevelHooksTimeout` is ~300 ms by default, so p99 in
  the tens of microseconds means a margin of thousands).
- **BlockRelease key-up re-emission overshoot** per configured threshold:
  how late the release timer actually re-emitted a deferred key-up past its
  scheduled time. Buckets in milliseconds: <=1, 2, 5, 10, 15, 25, above.
  The Windows timer granularity can add up to ~15 ms; this measures whether
  it does on a given machine.
- **Per-key up->down repeat gaps** (0-200 ms), buckets <=10, 20, 30, 40, 60,
  100, 200 ms, plus the largest gap that was filtered as chatter. This is
  the calibration data: it shows both how far the bounce of each key
  actually reaches and whether repeats cluster just above the threshold
  (possible bounce passing as genuine presses).

## Calibration suggestions

The heatmap suggests, never applies, a per-key threshold when either:

- a key's filtered bounce reached at least 80% of the current threshold
  (suggestion: largest filtered gap x 1.25, rounded up), or
- a key had at least 3 repeats just above the threshold (within +32 ms).
  Fast intentional repeats (the second `t` in "letter") look identical to
  bounce in this data, so the suggestion says so; only act on it if doubled
  letters from that key actually appear.

Apply a suggestion with `PerKeyMinRepeatIntervalMs` in `config.json`, e.g.
`"PerKeyMinRepeatIntervalMs": { "T": 40 }`.

## Decision: precise release timer

Pending measurement. If the overshoot p99 on a real machine is small
(single-digit ms), the current `System.Threading.Timer` stays and no
waitable-timer thread is added. If p99 overshoot is in the 10-15 ms range
at gaming thresholds (12-28 ms), a dedicated waitable-timer thread for
deferred key-ups is worth its complexity. Record the measured table here
once a few days of BlockRelease data exist.

## How to collect a measurement

1. Run the filter with `CollectStats` on (default) in the mode you care
   about. For overshoot numbers, that means `BlockRelease` (the gaming
   profile) at the threshold you actually use.
2. Use the machine normally; histograms accumulate across restarts.
3. Open the heatmap from the tray and read the "Timing diagnostics"
   section.
