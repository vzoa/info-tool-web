using System.Text;
using ZoaReference.Features.Charts.Models;

namespace ZoaReference.Features.Terminal.Services;

/// <summary>
/// Draws a CIFP procedure as horizontal routes with altitudes and speeds under each fix:
/// <code>
///   SCOLA      ---&gt;TEXSS ---&gt;HLDMM
///   FL280-FL240    17000A    16000A
///                            280K-
/// </code>
/// A procedure whose parts form a single path is drawn as one route; otherwise transitions,
/// common route and runway transitions each get a section. Ported from the CLI's
/// <c>display.py:display_procedure_detail</c>.
/// </summary>
public static class ProcedureDiagram
{
    private const string Arrow = "--->";
    private const string RouteIndent = "    ";

    private sealed record RunwayGroup(string Label, List<CifpLeg> Fixes);

    public static string Render(CifpProcedureDetail procedure)
    {
        var sb = new StringBuilder();
        var common = UniqueFixes(procedure.CommonLegs);
        switch (procedure.ProcedureType)
        {
            case CifpProcedureType.STAR:
                RenderStar(sb, procedure, common);
                break;
            case CifpProcedureType.SID:
                RenderSid(sb, procedure, common);
                break;
            default:
                RenderTransitions(sb, "TRANSITIONS", TransitionFixes(procedure, common));
                RenderSection(sb, "FINAL APPROACH", AnsiColor.Yellow, common);
                break;
        }
        return sb.ToString();
    }

    private static void RenderStar(StringBuilder sb, CifpProcedureDetail star, List<CifpLeg> common)
    {
        // A transition that only names its own entry fix adds nothing.
        var transitions = TransitionFixes(star, common)
            .Where(t => t.Fixes.Count > 1 || t.Fixes[0].FixId != t.Name)
            .ToList();
        var runways = GroupRunways(star, common);

        if (transitions.Count == 1 && runways.Count == 1)
        {
            RenderRoute(sb, runways[0].Label, Join(transitions[0].Fixes, common, runways[0].Fixes));
            return;
        }

        RenderTransitions(sb, "TRANSITIONS", transitions);
        if (runways.Count == 1)
        {
            if (transitions.Count > 0)
            {
                AppendHeading(sb, "COMMON ROUTE", AnsiColor.Yellow);
            }
            RenderRoute(sb, runways[0].Label, Join(common, runways[0].Fixes));
            return;
        }

        RenderSection(sb, "COMMON ROUTE", AnsiColor.Yellow, common);
        RenderRunways(sb, runways);
    }

    private static void RenderSid(StringBuilder sb, CifpProcedureDetail sid, List<CifpLeg> common)
    {
        var exits = TransitionFixes(sid, common);
        var runways = GroupRunways(sid, common);

        if (runways.Count == 1 && exits.Count <= 1)
        {
            var label = exits.Count == 1 ? $"{runways[0].Label} -> {exits[0].Name}" : runways[0].Label;
            RenderRoute(sb, label, Join(runways[0].Fixes, common, exits.SelectMany(e => e.Fixes)));
            return;
        }

        RenderRunways(sb, runways);
        RenderSection(sb, "COMMON ROUTE", AnsiColor.Yellow, common);
        RenderTransitions(sb, "EXIT TRANSITIONS", exits);
    }

    private static List<(string Name, List<CifpLeg> Fixes)> TransitionFixes(
        CifpProcedureDetail procedure, List<CifpLeg> common) =>
        procedure.Transitions
            .Select(t => (t.Key, Fixes: WithoutCommon(t.Value, common)))
            .Where(t => t.Fixes.Count > 0)
            .ToList();

    /// <summary>Runway transitions that fly the same route share one label.</summary>
    private static List<RunwayGroup> GroupRunways(CifpProcedureDetail procedure, List<CifpLeg> common) =>
        procedure.RunwayTransitions
            .Select(t => (Runway: t.Key, Fixes: WithoutCommon(t.Value, common)))
            .Where(t => t.Fixes.Count > 0)
            .GroupBy(t => string.Join(";", t.Fixes.Select(f => $"{f.FixId}|{f.Altitude}|{f.Speed}")))
            .Select(g => new RunwayGroup(
                "RWY " + string.Join("/", g.Select(t => FormatRunway(t.Runway))), g.First().Fixes))
            .ToList();

    /// <summary>CIFP writes "RW28B" for both 28L and 28R, and "RW28A" for every 28.</summary>
    private static string FormatRunway(string transition)
    {
        var runway = transition[2..];
        return runway[^1] switch
        {
            'B' => $"{runway[..^1]}L/{runway[..^1]}R",
            'A' => $"{runway[..^1]} (all)",
            _ => runway
        };
    }

    private static List<CifpLeg> WithoutCommon(List<CifpLeg> legs, List<CifpLeg> common) =>
        UniqueFixes(legs).Where(l => common.All(c => c.FixId != l.FixId)).ToList();

    private static List<CifpLeg> UniqueFixes(IEnumerable<CifpLeg> legs) =>
        legs.Where(l => !l.FixId.StartsWith("RW") && !(l.FixId.Length == 4 && l.FixId[0] == 'K'))
            .DistinctBy(l => l.FixId)
            .ToList();

    private static List<CifpLeg> Join(params IEnumerable<CifpLeg>[] parts) => UniqueFixes(parts.SelectMany(p => p));

    private static void RenderTransitions(
        StringBuilder sb, string heading, List<(string Name, List<CifpLeg> Fixes)> transitions)
    {
        if (transitions.Count == 0) return;

        AppendHeading(sb, heading, AnsiColor.Green);
        foreach (var (name, fixes) in transitions)
        {
            RenderRoute(sb, name, fixes);
        }
    }

    private static void RenderRunways(StringBuilder sb, List<RunwayGroup> runways)
    {
        if (runways.Count == 0) return;

        AppendHeading(sb, "RUNWAY TRANSITIONS", AnsiColor.Cyan);
        foreach (var (label, fixes) in runways)
        {
            RenderRoute(sb, label, fixes);
        }
    }

    private static void RenderSection(StringBuilder sb, string heading, AnsiColor color, List<CifpLeg> fixes)
    {
        if (fixes.Count == 0) return;

        AppendHeading(sb, heading, color);
        AppendRoute(sb, fixes);
    }

    private static void RenderRoute(StringBuilder sb, string label, List<CifpLeg> fixes)
    {
        sb.AppendLine();
        sb.AppendLine($"  {label}:");
        AppendRoute(sb, fixes);
    }

    private static void AppendHeading(StringBuilder sb, string heading, AnsiColor color)
    {
        sb.AppendLine();
        sb.AppendLine($"  {TextFormatter.Colorize(heading + ":", color)}");
    }

    private static void AppendRoute(StringBuilder sb, List<CifpLeg> fixes)
    {
        var fixLine = new StringBuilder(RouteIndent);
        var altitudeLine = new StringBuilder(RouteIndent);
        var speedLine = new StringBuilder(RouteIndent);

        for (var i = 0; i < fixes.Count; i++)
        {
            var fix = fixes[i];
            var width = new[] { fix.FixId.Length, fix.Altitude.Length, fix.Speed.Length }.Max();
            if (i > 0)
            {
                fixLine.Append(TextFormatter.Colorize(Arrow, AnsiColor.Gray));
                altitudeLine.Append(' ', Arrow.Length);
                speedLine.Append(' ', Arrow.Length);
            }
            fixLine.Append(TextFormatter.Colorize(fix.FixId, RoleColor(fix.Role))).Append(' ', width - fix.FixId.Length);
            altitudeLine.Append(fix.Altitude.PadRight(width));
            speedLine.Append(fix.Speed.PadRight(width));
        }

        foreach (var line in new[] { fixLine, altitudeLine, speedLine }.Select(l => l.ToString().TrimEnd()))
        {
            if (line.Length > 0)
            {
                sb.AppendLine(line);
            }
        }
    }

    private static AnsiColor RoleColor(FixRole role) => role switch
    {
        FixRole.IAF => AnsiColor.Green,
        FixRole.IF => AnsiColor.Yellow,
        FixRole.FAF => AnsiColor.Orange,
        _ => AnsiColor.White
    };
}
