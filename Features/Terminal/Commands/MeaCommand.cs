using System.Text;
using System.Text.RegularExpressions;
using ZoaReference.Features.Nasr.Models;
using ZoaReference.Features.Nasr.Services;
using ZoaReference.Features.Terminal.Services;

namespace ZoaReference.Features.Terminal.Commands;

public partial class MeaCommand(NasrDataService nasrDataService) : ITerminalCommand
{
    private sealed record MeaSegment(string Airway, string FromFix, string ToFix, int MeaFt, int? MocaFt);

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
                           "    mea SJC MOD                   — Fallback: common airways between two fixes";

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
        var legs = ParseRoute(tokens);
        var allSegments = new List<MeaSegment>();
        var unresolvedLegs = new List<string>();
        var notes = new List<string>();

        foreach (var leg in legs)
        {
            var segs = await CollectSegmentsForLeg(leg);
            if (segs.Count == 0)
            {
                unresolvedLegs.Add($"{leg.EntryFix} {leg.Airway} {leg.ExitFix}".Trim());
                continue;
            }
            allSegments.AddRange(segs);

            var airwayFixes = await nasrDataService.GetAirwayFixes(leg.Airway);
            notes.AddRange(new[] { leg.EntryFix, leg.ExitFix }
                .Where(fix => fix is not null && airwayFixes.All(f => f.FixId != fix))
                .Select(fix => $"{fix} is not on {leg.Airway}, so all of {leg.Airway} is counted"));
        }

        if (unresolvedLegs.Count > 0)
        {
            notes.Add("No MEA/MOCA data for: " + string.Join(", ", unresolvedLegs));
        }

        if (allSegments.Count == 0)
        {
            var detail = unresolvedLegs.Count > 0
                ? "\nNo MEA/MOCA data for: " + string.Join(", ", unresolvedLegs)
                : "";
            return CommandResult.FromError("No MEA/MOCA data found for this route." + detail);
        }

        var routeLabel = string.Join(" ", tokens);
        return RenderSegments(routeLabel, allSegments, alertAltFt, notes, hasUnknownLegs: unresolvedLegs.Count > 0);
    }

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
        foreach (var airwayId in commonAirways)
        {
            var leg = new RouteLeg(airwayId, fix1, fix2);
            allSegments.AddRange(await CollectSegmentsForLeg(leg));
        }

        if (allSegments.Count == 0)
        {
            return CommandResult.FromError($"No MEA/MOCA data found between {fix1} and {fix2}");
        }

        return RenderSegments($"{fix1} → {fix2}", allSegments, alertAltFt, notes: [], hasUnknownLegs: false);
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
    /// For a single leg (airway + entry/exit fixes), finds all restrictions
    /// whose endpoints fall within the traversed sequence range on the airway.
    /// Mirrors <c>mea.py:get_mea_for_route</c>: when one of the entry/exit fixes
    /// can't be resolved on the airway (e.g. the user gave us an airport ICAO
    /// at the route boundary), fall back to returning every restriction on the
    /// airway rather than silently dropping the leg.
    /// </summary>
    private async Task<List<MeaSegment>> CollectSegmentsForLeg(RouteLeg leg)
    {
        var fixes = await nasrDataService.GetAirwayFixes(leg.Airway);
        var restrictions = await nasrDataService.GetAirwayRestrictions(leg.Airway);
        if (fixes.Count == 0 || restrictions.Count == 0)
        {
            return [];
        }

        int? entrySeq = null, exitSeq = null;
        foreach (var fix in fixes)
        {
            if (entrySeq is null && fix.FixId.Equals(leg.EntryFix, StringComparison.OrdinalIgnoreCase))
            {
                entrySeq = fix.Sequence;
            }
            if (exitSeq is null && fix.FixId.Equals(leg.ExitFix, StringComparison.OrdinalIgnoreCase))
            {
                exitSeq = fix.Sequence;
            }
        }

        var orderedFixes = fixes.OrderBy(f => f.Sequence).ToList();
        var segments = new List<MeaSegment>();
        foreach (var r in restrictions)
        {
            if (r.Mea is null) continue;

            // A restriction at sequence N covers the segment from that fix to the
            // next one. When both route endpoints resolved, keep only segments
            // inside the traversed range.
            if (entrySeq is not null && exitSeq is not null)
            {
                var minSeq = Math.Min(entrySeq.Value, exitSeq.Value);
                var maxSeq = Math.Max(entrySeq.Value, exitSeq.Value);
                if (r.Sequence < minSeq || r.Sequence >= maxSeq) continue;
            }

            var startIdx = orderedFixes.FindIndex(f => f.Sequence == r.Sequence);
            if (startIdx < 0 || startIdx == orderedFixes.Count - 1) continue;
            var fromFix = orderedFixes[startIdx].FixId;
            var toFix = orderedFixes[startIdx + 1].FixId;

            segments.Add(new MeaSegment(
                leg.Airway,
                fromFix,
                toFix,
                r.Mea.Value,
                r.Moca));
        }
        return segments;
    }

    private static CommandResult RenderSegments(
        string routeLabel,
        List<MeaSegment> allSegments,
        int? alertAltFt,
        List<string> notes,
        bool hasUnknownLegs)
    {
        var maxMea = allSegments.Max(s => s.MeaFt);
        var shownSegments = allSegments
            .Where(s => alertAltFt is null || s.MeaFt > alertAltFt)
            .OrderByDescending(s => s.MeaFt)
            .ToList();

        var sb = new StringBuilder();

        if (alertAltFt.HasValue)
        {
            if (alertAltFt.Value >= maxMea && hasUnknownLegs)
            {
                sb.AppendLine(TextFormatter.Colorize(
                    $"INCOMPLETE: {alertAltFt.Value:N0} ft meets the known MEAs (up to {maxMea:N0} ft), but part of {routeLabel} has no MEA data",
                    AnsiColor.Yellow));
            }
            else if (alertAltFt.Value >= maxMea)
            {
                sb.AppendLine(TextFormatter.Colorize(
                    $"SAFE: {alertAltFt.Value:N0} ft meets MEA requirement of {maxMea:N0} ft on {routeLabel}",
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
            sb.AppendLine(hasUnknownLegs
                ? "  All segments with an MEA meet the specified altitude."
                : "  All segments meet the specified altitude.");
        }

        foreach (var airwayId in airwayOrder)
        {
            var airwaySegs = byAirway[airwayId];
            var widths = new[] { 12, 12, 10, 10 };
            sb.Append(TextFormatter.FormatTableHeader($"MEA/MOCA — {airwayId}",
                ["From", "To", "MEA", "MOCA"], widths));

            foreach (var seg in airwaySegs)
            {
                var meaStr = $"{seg.MeaFt:N0}";
                if (alertAltFt.HasValue)
                {
                    meaStr = TextFormatter.Colorize(meaStr, AnsiColor.Red);
                }
                var mocaStr = seg.MocaFt.HasValue ? $"{seg.MocaFt.Value:N0}" : "-";

                sb.AppendLine(TextFormatter.FormatTableRow([seg.FromFix, seg.ToFix, meaStr, mocaStr], widths));
            }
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
