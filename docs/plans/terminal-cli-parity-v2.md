# Terminal and CLI parity

The Terminal tab answers the same questions as [zoa-reference-cli](https://github.com/leftos/zoa-reference-cli), with the same facts. The layout differs where a web page can do better.

## Checking parity

Run the web app in Development, then:

```bash
uv run --no-project python docs/scripts/compare_commands.py --cli <CLI checkout> --web-url http://localhost:5063
```

It runs each command through both tools and checks that the facts listed in `CASES` appear in both outputs. `--show` prints both, and `-c "mea V6"` runs one command. When a command changes in either tool, add or update its case. A procedure named in `CASES` can be renumbered by a new AIRAC cycle.

## Where the web differs on purpose

| Command | Difference |
| --- | --- |
| `airway` | One row per fix with coordinates, and an MEA/MOCA table below. |
| `navaid` | A table with the frequency. A type (`navaid VORTAC`) is searched when no name matches. |
| `airport` | Shows the IATA code and FIR. |
| `approaches`, `uses` | A table, or grouped by procedure type. |
| `atis` | Any airport in the feed can be asked for by name; `atis all` keeps to the configured airports. |
| `mea` | Two fixes without an airway look up the airways they share. An altitude check is never "SAFE" when a segment of the route has no MEA data. |
| `cifp` | IAF, IF and FAF are coloured. An unknown transition is an error that lists the valid ones. |
| `descent`, `distance` | Only an exact identifier or name counts as a match. |

Left out, since they concern a local program: `--browser`, `--no-cache`, `setbrowser` and `sethotkey`.

## Data rules worth knowing

- **NASR files an MEA under the fix where the segment starts.** CIFP airway records do the same, which gives a cross-check.
- **A segment can have a different MEA each way.** The one that applies depends on the bearing flown, and the higher one is used when that is unknown.
- **T and Q routes only have GNSS MEAs**, in their own columns of the NASR record.
- **CIFP approach code `H` is RNAV (RNP) and `R` is RNAV (GPS)**, as the chart names show.
- **CIFP altitude codes `H`, `J` and `V` mean "at or above"**, like `+`. They mark the final approach fix, the glide slope intercept and a step-down fix.
- **NASR lists U.S. border crossings as airway points** with no coordinates. They end an MEA segment but are not fixes.
- **CIFP marks where an airway stops** with `E` in column 41. The next fix in sequence can be hundreds of miles away.
- **`approaches` gives the STAR's altitude at the connecting fix**, from the runway transition that serves the approach's runway. An altitude only the approach has does not count: both tools then say to assign a crossing altitude.
- **The charts API calls arrivals `STR`.** `Chart.FromAviationApiDto` maps it to `STAR`.
