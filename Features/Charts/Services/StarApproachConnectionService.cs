using System.Text.RegularExpressions;
using ZoaReference.Features.Charts.Models;

namespace ZoaReference.Features.Charts.Services;

public partial class StarApproachConnectionService(
    CifpService cifpService,
    AviationApiChartService chartService,
    ILogger<StarApproachConnectionService> logger)
{
    private static readonly Dictionary<string, string[]> ApproachTypePrefixes = new()
    {
        ["RNAV"] = ["H", "R"],
        ["GPS"] = ["H", "R"],
        ["RNP"] = ["H", "R"],
        ["ILS"] = ["I"],
        ["LOC"] = ["L"],
        ["VOR/DME"] = ["D"],
        ["VOR"] = ["V"],
        ["NDB"] = ["N"],
        ["TACAN"] = ["T"],
        ["LDA"] = ["X"],
        ["SDF"] = ["U"],
    };

    public async Task<(CifpStarData? Star, List<ApproachConnection> Connections)>
        FindConnectionsForStar(string airportId, string starName, CancellationToken ct = default)
    {
        var starData = await cifpService.ResolveStar(airportId, starName, ct);
        if (starData is null)
        {
            return (null, []);
        }

        var charts = await chartService.GetChartsForId(airportId, ct);
        var iapCharts = charts
            .Where(c => c.ChartCode == "IAP" && !c.ChartName.Contains("CONT."))
            .ToList();

        var star = await cifpService.GetProcedureDetail(airportId, starData.Identifier, ct)
            ?? throw new InvalidOperationException($"CIFP lists {starData.Identifier} at {airportId} but has no legs for it");

        var approaches = await cifpService.GetApproachesForAirport(airportId, ct);
        var starWaypoints = new HashSet<string>(starData.Waypoints);
        var connections = new List<ApproachConnection>();

        foreach (var iapChart in iapCharts)
        {
            var matchedApproach = MatchChartToApproach(iapChart.ChartName, approaches);
            if (matchedApproach is null)
            {
                continue;
            }

            var iafSet = new HashSet<string>(matchedApproach.IafFixes);
            var ifSet = new HashSet<string>(matchedApproach.IfFixes);

            var runway = ExtractRunway(iapChart.ChartName);

            var iafConnections = starWaypoints.Intersect(iafSet).ToList();
            foreach (var fix in iafConnections)
            {
                connections.Add(new ApproachConnection(
                    iapChart.ChartName, fix, FixRole.IAF,
                    runway, null, StarAltitudeAt(star, fix, runway)));
            }

            var ifConnections = starWaypoints.Intersect(ifSet).Except(iafConnections).ToList();
            foreach (var fix in ifConnections)
            {
                connections.Add(new ApproachConnection(
                    iapChart.ChartName, fix, FixRole.IF,
                    runway, null, StarAltitudeAt(star, fix, runway)));
            }

            var feederFixes = new HashSet<string>(matchedApproach.FeederFixes);
            var feederConnections = starWaypoints
                .Intersect(feederFixes)
                .Except(iafConnections)
                .Except(ifConnections)
                .ToList();

            foreach (var fix in feederConnections)
            {
                connections.Add(new ApproachConnection(
                    iapChart.ChartName, fix, FixRole.Feeder,
                    runway, matchedApproach.FeederPaths[fix], StarAltitudeAt(star, fix, runway)));
            }
        }

        connections.Sort((a, b) =>
        {
            var cmp = string.Compare(a.Runway ?? "", b.Runway ?? "", StringComparison.Ordinal);
            return cmp != 0 ? cmp : string.Compare(a.ApproachChartName, b.ApproachChartName, StringComparison.Ordinal);
        });

        return (starData, connections);
    }

    public async Task<List<ApproachConnection>> FindConnectionsForFix(
        string airportId, string fixName, CancellationToken ct = default)
    {
        fixName = fixName.ToUpperInvariant().Trim();

        var charts = await chartService.GetChartsForId(airportId, ct);
        var iapCharts = charts
            .Where(c => c.ChartCode == "IAP" && !c.ChartName.Contains("CONT."))
            .ToList();

        var approaches = await cifpService.GetApproachesForAirport(airportId, ct);
        var connections = new List<ApproachConnection>();

        foreach (var iapChart in iapCharts)
        {
            var matchedApproach = MatchChartToApproach(iapChart.ChartName, approaches);
            if (matchedApproach is null)
            {
                continue;
            }

            if (matchedApproach.IafFixes.Contains(fixName))
            {
                connections.Add(new ApproachConnection(
                    iapChart.ChartName, fixName, FixRole.IAF,
                    ExtractRunway(iapChart.ChartName), null, null));
            }
            else if (matchedApproach.IfFixes.Contains(fixName))
            {
                connections.Add(new ApproachConnection(
                    iapChart.ChartName, fixName, FixRole.IF,
                    ExtractRunway(iapChart.ChartName), null, null));
            }
            else if (matchedApproach.FeederFixes.Contains(fixName))
            {
                connections.Add(new ApproachConnection(
                    iapChart.ChartName, fixName, FixRole.Feeder,
                    ExtractRunway(iapChart.ChartName), matchedApproach.FeederPaths[fixName], null));
            }
        }

        connections.Sort((a, b) => string.Compare(a.ApproachChartName, b.ApproachChartName, StringComparison.Ordinal));
        return connections;
    }

    /// <summary>
    /// Whether a chart's procedure uses a fix, for searches such as <c>list SMF APP TENCO</c>
    /// where the chart name does not mention it. Approaches are searched by their entry
    /// fixes. Mirrors <c>charts.py:search_chart_cifp</c>.
    /// </summary>
    public async Task<bool> ChartUsesFix(Chart chart, string airportId, string fix, CancellationToken ct = default)
    {
        fix = fix.ToUpperInvariant();
        switch (chart.ChartCode)
        {
            case "IAP":
                var approaches = await cifpService.GetApproachesForAirport(airportId, ct);
                var approach = MatchChartToApproach(chart.ChartName, approaches);
                return approach is not null
                       && (approach.EntryFixes.Contains(fix) || approach.FeederPaths.ContainsKey(fix));
            case "STAR":
                var star = await cifpService.GetStarData(airportId, chart.ChartName, ct);
                return star?.Waypoints.Contains(fix) ?? false;
            case "DP":
                return (await cifpService.GetSidFixes(airportId, chart.ChartName, ct)).Contains(fix);
            default:
                return false;
        }
    }

    /// <summary>
    /// The altitude a STAR has at a fix for an approach's runway, or empty when it has none.
    /// Runway transitions that serve another runway count only when none with the fix serves
    /// this one, and different altitudes among those are all given. Mirrors
    /// <c>approaches.py:_star_altitude_at</c>.
    /// </summary>
    private static string StarAltitudeAt(CifpProcedureDetail star, string fix, string? runway)
    {
        var transitions = star.RunwayTransitions
            .Where(t => t.Value.Any(l => l.FixId == fix))
            .ToList();
        var serving = transitions.Where(t => ServesRunway(t.Key, runway)).ToList();

        var altitudes = star.CommonLegs
            .Concat((serving.Count > 0 ? serving : transitions).SelectMany(t => t.Value))
            .Where(l => l.FixId == fix && l.Altitude.Length > 0)
            .Select(l => DescribeAltitude(l.Altitude))
            .Distinct();
        return string.Join(" or ", altitudes);
    }

    /// <summary>Whether a STAR's runway transition is for a runway: <c>RW12B</c> serves 12L and 12R.</summary>
    private static bool ServesRunway(string transition, string? runway)
    {
        if (runway is null)
        {
            return false;
        }

        var transitionRunway = transition["RW".Length..];
        return transitionRunway.EndsWith('B')
            ? transitionRunway[..^1] == runway.TrimEnd('L', 'R', 'C')
            : transitionRunway == runway;
    }

    /// <summary>Writes a leg's altitude in words: <c>4000A</c> → <c>at or above 4000</c>.</summary>
    private static string DescribeAltitude(string altitude) => altitude[^1] switch
    {
        'A' => $"at or above {altitude[..^1]}",
        'B' => $"at or below {altitude[..^1]}",
        _ => altitude
    };

    private static CifpApproach? MatchChartToApproach(
        string chartName, Dictionary<string, CifpApproach> approaches)
    {
        var chartUpper = chartName.ToUpperInvariant();
        var runway = ExtractRunway(chartName);
        if (runway is null)
        {
            return null;
        }

        string[] typePrefixes = [];
        foreach (var (keyword, prefixes) in ApproachTypePrefixes)
        {
            if (chartUpper.Contains(keyword))
            {
                typePrefixes = prefixes;
                break;
            }
        }

        char? chartVariant = null;
        foreach (var v in "XYZW")
        {
            if (chartUpper.Contains($" {v} ") || chartUpper.EndsWith($" {v}"))
            {
                chartVariant = v;
                break;
            }
        }

        CifpApproach? bestMatch = null;

        foreach (var (approachId, approach) in approaches)
        {
            if (approach.Runway != runway)
            {
                continue;
            }

            if (typePrefixes.Length > 0 && !typePrefixes.Any(p => approachId.StartsWith(p)))
            {
                continue;
            }

            char? approachVariant = null;
            if (approachId.Length > 0 && "XYZW".Contains(approachId[^1]))
            {
                approachVariant = approachId[^1];
            }

            if (chartVariant.HasValue)
            {
                if (approachVariant == chartVariant.Value)
                {
                    return approach;
                }

                continue;
            }

            bestMatch ??= approach;
        }

        return bestMatch;
    }

    private static string? ExtractRunway(string chartName)
    {
        var match = RunwayRegex().Match(chartName);
        return match.Success ? match.Groups[1].Value : null;
    }

    public async Task<List<string>> GetAutocompleteSuggestions(
        string airportId, CancellationToken ct = default)
    {
        var starNames = await cifpService.GetStarNamesForAirport(airportId, ct);
        var approaches = await cifpService.GetApproachesForAirport(airportId, ct);

        var entryFixes = new HashSet<string>();
        foreach (var approach in approaches.Values)
        {
            foreach (var fix in approach.IafFixes)
            {
                entryFixes.Add(fix);
            }

            foreach (var fix in approach.IfFixes)
            {
                entryFixes.Add(fix);
            }

            foreach (var fix in approach.FeederFixes)
            {
                entryFixes.Add(fix);
            }
        }

        var suggestions = new List<string>();
        suggestions.AddRange(starNames);
        suggestions.AddRange(entryFixes.OrderBy(f => f));
        return suggestions;
    }

    public static bool IsStarName(string name)
    {
        return StarNameRegex().IsMatch(name.ToUpperInvariant().Trim());
    }

    [GeneratedRegex(@"RWY\s+(\d{1,2}[LRC]?)")]
    private static partial Regex RunwayRegex();

    [GeneratedRegex(@"^[A-Z]+\d$")]
    private static partial Regex StarNameRegex();
}
