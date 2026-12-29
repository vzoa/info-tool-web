using System.Text;
using System.Text.RegularExpressions;
using ZoaReference.Common;
using ZoaReference.Features.Nasr.Models;
using ZoaReference.Features.Nasr.Services;
using ZoaReference.Features.Terminal.Services;

namespace ZoaReference.Features.Terminal.Commands;

public partial class MeaCommand(NasrDataService nasrDataService) : ITerminalCommand
{
    private sealed record MeaSegment(string Airway, string FromFix, string ToFix, int MeaFt, bool IsGnss, int? MocaFt);

    /// <param name="Missing">Stretches without an MEA, such as <c>V6 SAC-FOLLY</c>.</param>
    private sealed record LegMeas(List<MeaSegment> Segments, List<string> Missing);

    // A missing entry or exit fix means the whole airway.
    private sealed record RouteLeg(string Airway, string? EntryFix, string? ExitFix);

    public string Name => "mea";
    public string[] Aliases => [];
    public string Summary => "Show MEA/MOCA for an airway route or between two fixes";
    public string Usage => "mea <route...> [-a altitude]\n" +
                           "    mea SAC V6 SWR                — MEA on V6 between SAC and SWR\n" +
                           "    mea SAC.V6.SWR                — Same, dots work too\n" +
                           "    mea V25                       — Every MEA along V25\n" +
                           "    mea OAK V494 SAC V6 SWR       — Route with several airways\n" +
                           "    mea SAC V6 SWR -a 070         — Check 7,000 ft, listing only the segments above it\n" +
                           "    mea SJC MOD                   — Fallback: common airways between two fixes\n" +
                           "    (GNSS) marks an MEA that needs GNSS, the only kind on T and Q routes";

    public IReadOnlySet<string> ValueOptions { get; } = new HashSet<string> { "a", "altitude" };

    public async Task<CommandResult> ExecuteAsync(CommandArgs args)
    {
        if (args.Positional.Length < 1)
        {
            return CommandResult.FromError("Usage: mea <route...> [-a altitude]");
        }

        // Accept -a, --a, or --altitude for the alert altitude in hundreds of feet.
        int? alertAltFt = null;
        if (args.HasFlag("a", "altitude"))
        {
            var altitudeText = args.OptionValue("a", "altitude");
            if (!int.TryParse(altitudeText, out var hundreds))
            {
                return CommandResult.FromError($"Invalid altitude: '{altitudeText}'. Use hundreds of feet, e.g. -a 070 for 7,000 ft");
            }
            alertAltFt = hundreds * 100;
        }

        // Dot-separators are common in filed routes ("SAC.V25.SWR"); normalize
        // them to spaces so the user can paste a filed route verbatim.
        var tokens = args.Positional
            .SelectMany(p => p.Split('.', StringSplitOptions.RemoveEmptyEntries))
            .Select(t => t.ToUpperInvariant())
            .ToArray();

        // Route mode vs fix-pair fallback: if the user gave us any airway
        // tokens, treat the whole thing as a route; otherwise fall back to
        // "common airways between two fixes" for the existing two-arg shortcut.
        var hasAirway = tokens.Any(IsAirway);

        if (hasAirway)
        {
            return await RunRouteMode(tokens, alertAltFt);
        }

        if (tokens.Length != 2)
        {
            return CommandResult.FromError(
                "Without an airway in the route, mea expects exactly two fixes.\n" +
                "Usage: mea <route...> [-a altitude]");
        }

        return await RunFixPairMode(tokens[0], tokens[1], alertAltFt);
    }

    private async Task<CommandResult> RunRouteMode(string[] tokens, int? alertAltFt)
    {
        var allSegments = new List<MeaSegment>();
        var missing = new List<string>();
        var notes = new List<string>();

        foreach (var leg in ParseRoute(tokens))
        {
            var meas = await CollectSegmentsForLeg(leg);
            allSegments.AddRange(meas.Segments);
            missing.AddRange(meas.Missing);
            if (meas.Segments.Count == 0)
            {
                continue;
            }

            var airwayFixes = await nasrDataService.GetAirwayFixes(leg.Airway);
            notes.AddRange(new[] { leg.EntryFix, leg.ExitFix }
                .Where(fix => fix is not null && airwayFixes.All(f => f.FixId != fix))
                .Select(fix => $"{fix} is not on {leg.Airway}, so all of {leg.Airway} is counted"));
        }

        return allSegments.Count == 0
            ? CommandResult.FromError($"No MEA data found for this route.\n{MissingNote(missing)}")
            : RenderSegments(string.Join(" ", tokens), allSegments, alertAltFt, notes, missing);
    }

    private static string MissingNote(List<string> missing) => "No MEA data for: " + string.Join(", ", missing);

    private async Task<CommandResult> RunFixPairMode(string fix1, string fix2, int? alertAltFt)
    {
        var fix1Airways = await nasrDataService.FindAirwaysContainingFix(fix1);
        var fix2Airways = await nasrDataService.FindAirwaysContainingFix(fix2);
        if (fix1Airways.Count == 0 || fix2Airways.Count == 0)
        {
            return CommandResult.FromError($"No airway passes through '{(fix1Airways.Count == 0 ? fix1 : fix2)}'");
        }

        var fix2Set = new HashSet<string>(fix2Airways, StringComparer.OrdinalIgnoreCase);
        var commonAirways = fix1Airways.Where(a => fix2Set.Contains(a)).ToList();

        if (commonAirways.Count == 0)
        {
            return CommandResult.FromError($"No common airway found between {fix1} and {fix2}");
        }

        // For each common airway, run the same segment-range collection used
        // by route mode so fix-pair mode shares one code path.
        var allSegments = new List<MeaSegment>();
        var missing = new List<string>();
        foreach (var airwayId in commonAirways)
        {
            var meas = await CollectSegmentsForLeg(new RouteLeg(airwayId, fix1, fix2));
            allSegments.AddRange(meas.Segments);
            missing.AddRange(meas.Missing);
        }

        if (allSegments.Count == 0)
        {
            return CommandResult.FromError($"No MEA data found between {fix1} and {fix2}");
        }

        return RenderSegments($"{fix1} → {fix2}", allSegments, alertAltFt, notes: [], missing);
    }

    /// <summary>
    /// Walks a route token stream and produces one <see cref="RouteLeg"/> per
    /// airway token, scanning backward/forward for the nearest fix-like token;
    /// an airway with none on one side covers its whole length.
    /// Mirrors the scan logic in <c>mea.py:get_mea_for_route</c>.
    /// </summary>
    private static List<RouteLeg> ParseRoute(string[] tokens)
    {
        var legs = new List<RouteLeg>();
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!IsAirway(tokens[i]))
            {
                continue;
            }

            var airway = tokens[i];

            string? entryFix = null;
            for (var j = i - 1; j >= 0; j--)
            {
                if (IsFixToken(tokens[j]))
                {
                    entryFix = tokens[j];
                    break;
                }
            }

            string? exitFix = null;
            for (var j = i + 1; j < tokens.Length; j++)
            {
                if (IsFixToken(tokens[j]))
                {
                    exitFix = tokens[j];
                    break;
                }
            }

            legs.Add(new RouteLeg(airway, entryFix, exitFix));
        }
        return legs;
    }

    /// <summary>
    /// Finds the MEA of every segment of a leg, in the direction flown. When the entry or
    /// exit fix is not on the airway (e.g. an airport at the end of the route), the whole
    /// airway counts, in both directions, rather than silently dropping the leg.
    /// Mirrors <c>mea.py:get_mea_for_route</c>.
    /// </summary>
    private async Task<LegMeas> CollectSegmentsForLeg(RouteLeg leg)
    {
        var points = (await nasrDataService.GetAirwayFixes(leg.Airway)).OrderBy(f => f.Sequence).ToList();
        var restrictions = (await nasrDataService.GetAirwayRestrictions(leg.Airway))
            .GroupBy(r => r.Sequence)
            .ToDictionary(g => g.Key, g => g.First());

        var entry = points.FindIndex(f => f.FixId.Equals(leg.EntryFix, StringComparison.OrdinalIgnoreCase));
        var exit = points.FindIndex(f => f.FixId.Equals(leg.ExitFix, StringComparison.OrdinalIgnoreCase));
        var isRangeFlown = entry >= 0 && exit >= 0;
        var (first, last) = isRangeFlown ? (Math.Min(entry, exit), Math.Max(entry, exit)) : (0, points.Count - 1);

        var segments = new List<MeaSegment>();
        var missingStarts = new List<int>();
        for (var i = first; i < last; i++)
        {
            var restriction = restrictions.GetValueOrDefault(points[i].Sequence);
            if (restriction?.EffectiveMea is { } mea)
            {
                bool[] directions = isRangeFlown ? [entry > exit] : mea.OppositeFeet is null ? [false] : [false, true];
                segments.AddRange(directions.Select(backwards => ToSegment(points, i, restriction, mea, backwards)));
            }
            else if (isRangeFlown || !(restriction is { IsGap: true } || (points[i].IsBorder && points[i + 1].IsBorder)))
            {
                // A gap, or the stretch between two border crossings, is no part of the airway.
                missingStarts.Add(i);
            }
        }

        return new LegMeas(segments, segments.Count == 0
            ? [$"{leg.EntryFix} {leg.Airway} {leg.ExitFix}".Trim()]
            : DescribeStretches(leg.Airway, points, missingStarts));
    }

    private static MeaSegment ToSegment(
        List<AirwayFix> points, int start, AirwayRestriction restriction, DirectionalMea mea, bool backwards)
    {
        var bearing = SegmentBearing(points, start);
        if (backwards)
        {
            bearing = (bearing + 180) % 360;
        }

        var (from, to) = backwards ? (points[start + 1], points[start]) : (points[start], points[start + 1]);
        return new MeaSegment(
            restriction.AirwayId, from.FixId, to.FixId, mea.FeetFor(bearing), restriction.IsGnssOnly, restriction.Moca);
    }

    /// <summary>
    /// Bearing of a segment in sequence order. A border crossing has no coordinates, so the
    /// segment on the other side of the fix next to it stands in.
    /// </summary>
    private static double? SegmentBearing(List<AirwayFix> points, int start)
    {
        if (points[start].IsBorder)
        {
            start++;
        }
        else if (points[start + 1].IsBorder)
        {
            start--;
        }

        if (start < 0 || start + 1 >= points.Count || points[start].IsBorder || points[start + 1].IsBorder)
        {
            return null;
        }

        var (from, to) = (points[start], points[start + 1]);
        return GeoMath.InitialBearing(from.Latitude, from.Longitude, to.Latitude, to.Longitude);
    }

    /// <summary>Joins neighbouring segments: starts 3, 4 and 5 are one stretch from point 3 to point 6.</summary>
    private static List<string> DescribeStretches(string airway, List<AirwayFix> points, List<int> starts) =>
        starts
            .Select((start, index) => (Start: start, Run: start - index))
            .GroupBy(s => s.Run, s => s.Start)
            .Select(run => $"{airway} {points[run.First()].FixId}-{points[run.Last() + 1].FixId}")
            .ToList();

    /// <summary>Names an airway once when all its segments are GNSS-only, else each such segment.</summary>
    private static IEnumerable<string> DescribeGnss(List<MeaSegment> segments) =>
        segments
            .GroupBy(s => s.Airway)
            .SelectMany(airway => airway.All(s => s.IsGnss)
                ? [airway.Key]
                : airway.Where(s => s.IsGnss).Select(s => $"{s.Airway} {s.FromFix}-{s.ToFix}"));

    private static CommandResult RenderSegments(
        string routeLabel,
        List<MeaSegment> allSegments,
        int? alertAltFt,
        List<string> notes,
        List<string> missing)
    {
        var maxMea = allSegments.Max(s => s.MeaFt);
        var shownSegments = allSegments
            .Where(s => alertAltFt is null || s.MeaFt > alertAltFt)
            .OrderByDescending(s => s.MeaFt)
            .ToList();

        var sb = new StringBuilder();

        if (alertAltFt.HasValue)
        {
            // The table marks GNSS MEAs, but a check hides the segments that pass.
            var gnss = allSegments.Any(s => s.IsGnss) ? " — GNSS REQUIRED" : "";
            if (gnss.Length > 0)
            {
                notes = [.. notes, $"Only a GNSS MEA for: {string.Join(", ", DescribeGnss(allSegments))}"];
            }

            if (alertAltFt.Value >= maxMea && missing.Count > 0)
            {
                sb.AppendLine(TextFormatter.Colorize(
                    $"INCOMPLETE: {alertAltFt.Value:N0} ft meets the known MEAs (up to {maxMea:N0} ft), but part of {routeLabel} has no MEA data{gnss}",
                    AnsiColor.Yellow));
            }
            else if (alertAltFt.Value >= maxMea)
            {
                sb.AppendLine(TextFormatter.Colorize(
                    $"SAFE: {alertAltFt.Value:N0} ft meets MEA requirement of {maxMea:N0} ft on {routeLabel}{gnss}",
                    AnsiColor.Green));
            }
            else
            {
                sb.AppendLine(TextFormatter.Colorize(
                    $"WARNING: {alertAltFt.Value:N0} ft is BELOW required MEA of {maxMea:N0} ft on {routeLabel}",
                    AnsiColor.Yellow));
            }
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine($"Maximum MEA on {routeLabel}: {maxMea:N0} ft");
            sb.AppendLine();
        }

        // Group segments by airway, preserving the route order (first
        // appearance wins). Within each airway group, keep the sequence as
        // returned by CollectSegmentsForLeg.
        var airwayOrder = new List<string>();
        var byAirway = new Dictionary<string, List<MeaSegment>>(StringComparer.OrdinalIgnoreCase);
        foreach (var seg in shownSegments)
        {
            if (!byAirway.TryGetValue(seg.Airway, out var list))
            {
                list = [];
                byAirway[seg.Airway] = list;
                airwayOrder.Add(seg.Airway);
            }
            list.Add(seg);
        }

        if (shownSegments.Count == 0)
        {
            sb.AppendLine(missing.Count > 0
                ? "  All segments with an MEA meet the specified altitude."
                : "  All segments meet the specified altitude.");
        }

        foreach (var airwayId in airwayOrder)
        {
            var airwaySegs = byAirway[airwayId];
            var widths = new[] { 12, 12, 16, 10 };
            sb.Append(TextFormatter.FormatTableHeader($"MEA/MOCA — {airwayId}",
                ["From", "To", "MEA", "MOCA"], widths));

            foreach (var seg in airwaySegs)
            {
                var meaStr = $"{seg.MeaFt:N0}{(seg.IsGnss ? " (GNSS)" : "")}";
                if (alertAltFt.HasValue)
                {
                    meaStr = TextFormatter.Colorize(meaStr, AnsiColor.Red);
                }
                var mocaStr = seg.MocaFt.HasValue ? $"{seg.MocaFt.Value:N0}" : "-";

                sb.AppendLine(TextFormatter.FormatTableRow([seg.FromFix, seg.ToFix, meaStr, mocaStr], widths));
            }
        }

        if (missing.Count > 0)
        {
            notes = [.. notes, MissingNote(missing)];
        }

        foreach (var note in notes)
        {
            sb.AppendLine(TextFormatter.Colorize($"  {note}", AnsiColor.Gray));
        }

        return CommandResult.FromText(sb.ToString());
    }

    private static bool IsAirway(string token) => AirwayRegex().IsMatch(token);

    /// <summary>
    /// SID/STAR identifiers look like <c>CNDEL5</c> or <c>SCOLA1A</c> — alpha
    /// then digit then optional alpha — and are always longer than 5 chars
    /// (plain fixes like <c>SAC</c> or <c>MOD</c> don't match). When scanning
    /// for a fix adjacent to an airway we skip these so the entry/exit come
    /// from the fix on either side of the procedure, not the procedure itself.
    /// </summary>
    private static bool IsSidStarName(string token) =>
        token.Length > 5 && SidStarRegex().IsMatch(token);

    private static bool IsFixToken(string token)
    {
        if (token.Equals("DCT", StringComparison.OrdinalIgnoreCase)) return false;
        if (IsAirway(token)) return false;
        if (IsSidStarName(token)) return false;
        return true;
    }

    [GeneratedRegex(@"^[VJTQ]\d+$")]
    private static partial Regex AirwayRegex();

    [GeneratedRegex(@"^[A-Z]+\d+[A-Z]*$")]
    private static partial Regex SidStarRegex();

    public IEnumerable<string> GetCompletions(string partial, int argIndex) => [];
}
