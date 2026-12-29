using System.Text;
using ZoaReference.Features.Charts.Models;
using ZoaReference.Features.Charts.Services;
using ZoaReference.Features.Terminal.Services;

namespace ZoaReference.Features.Terminal.Commands;

public class ApproachesCommand(StarApproachConnectionService connectionService, CifpService cifpService) : ITerminalCommand
{
    public string Name => "approaches";
    public string[] Aliases => ["apps"];
    public string Summary => "Find approach charts connected to a STAR or fix";
    public string Usage => "approaches <airport> <star|fix> [runways...]\n" +
                           "    approaches RNO SCOLA1      — Approaches connected to the SCOLA1 STAR\n" +
                           "    approaches RNO KLOCK       — Approaches via the KLOCK fix\n" +
                           "    approaches RNO SCOLA1 17   — Filter to runway 17 (matches 17, 17L, 17R)";

    public async Task<CommandResult> ExecuteAsync(CommandArgs args)
    {
        if (args.Positional.Length < 2)
        {
            return CommandResult.FromError("Usage: approaches <airport> <star|fix>");
        }

        var airportId = AirportIdHelper.NormalizeToIcao(args.Positional[0]);
        var query = args.Positional[1].ToUpperInvariant();
        var runwayFilters = args.Positional.Length > 2
            ? args.Positional[2..].Select(r => r.ToUpperInvariant()).ToList()
            : [];

        List<ApproachConnection> connections;
        string headerLabel;
        var isStar = StarApproachConnectionService.IsStarName(query);
        var sb = new StringBuilder();

        if (isStar)
        {
            var (star, starConnections) = await connectionService.FindConnectionsForStar(airportId, query);
            if (star is null)
            {
                var availableStars = await cifpService.GetStarNamesForAirport(airportId);
                if (availableStars.Count > 0)
                {
                    var list = string.Join(", ", availableStars.OrderBy(s => s));
                    return CommandResult.FromError($"STAR '{query}' not found at {airportId}. Available: {list}");
                }
                return CommandResult.FromError($"STAR '{query}' not found at {airportId}");
            }
            connections = starConnections;
            headerLabel = $"STAR {star.Identifier}";
            if (star.Identifier != query)
            {
                sb.AppendLine(TextFormatter.Colorize($"  Showing {star.Identifier} for {query}", AnsiColor.Gray));
            }
            sb.Append(TextFormatter.Wrap($"{star.Identifier} fixes: {string.Join(", ", star.Waypoints)}"));
            sb.AppendLine();
        }
        else
        {
            connections = await connectionService.FindConnectionsForFix(airportId, query);
            headerLabel = $"Fix {query}";
        }

        // Filter by runways if specified. RunwayFormat.FilterMatches strips
        // leading zeros on both sides so "4" catches "04L" / "04R" as well as
        // "4L" / "4R", and "17" still catches "17", "17L", "17R".
        if (runwayFilters.Count > 0)
        {
            connections = connections
                .Where(c => c.Runway is not null &&
                    runwayFilters.Any(f => RunwayFormat.FilterMatches(f, c.Runway)))
                .ToList();
        }

        if (connections.Count == 0)
        {
            var suffix = runwayFilters.Count > 0 ? $" (runways: {string.Join(", ", runwayFilters)})" : "";
            var msg = $"No approach connections found for {headerLabel} at {airportId}{suffix}";
            if (isStar)
                msg += "\n(Vectors to final approach course may be required)";
            sb.AppendLine(TextFormatter.Colorize(msg, AnsiColor.Yellow));
            return CommandResult.FromText(sb.ToString());
        }

        var widths = new[] { 34, 16, 8, 8, 18 };
        string[] columns = ["Approach", "Fix", "Role", "Runway"];
        sb.Append(TextFormatter.FormatTableHeader(
            $"Approach Connections — {airportId} via {headerLabel}",
            isStar ? [.. columns, "STAR altitude"] : columns, widths));

        foreach (var conn in connections)
        {
            var role = conn.FixType switch
            {
                FixRole.IAF => TextFormatter.Colorize("IAF", AnsiColor.Green),
                FixRole.IF => TextFormatter.Colorize("IF", AnsiColor.Yellow),
                FixRole.FAF => TextFormatter.Colorize("FAF", AnsiColor.Orange),
                FixRole.Feeder => TextFormatter.Colorize("Feeder", AnsiColor.Cyan),
                _ => "-"
            };
            var fix = conn.FeederDestination is null
                ? conn.ConnectingFix
                : $"{conn.ConnectingFix} → {conn.FeederDestination}";
            string[] row = [conn.ApproachChartName, fix, role, conn.Runway ?? "-"];
            if (conn.StarAltitude is not null)
            {
                row = [.. row, conn.StarAltitude.Length > 0
                    ? conn.StarAltitude
                    : TextFormatter.Colorize("None", AnsiColor.Orange)];
            }
            sb.AppendLine(TextFormatter.FormatTableRow(row, widths));
        }

        var unrestrictedFixes = connections
            .Where(c => c.StarAltitude is "")
            .Select(c => c.ConnectingFix)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        if (unrestrictedFixes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(TextFormatter.Colorize(
                $"  No STAR altitude at {string.Join(", ", unrestrictedFixes)}: assign a crossing altitude",
                AnsiColor.Orange));
        }

        return CommandResult.FromText(sb.ToString());
    }

    public IEnumerable<string> GetCompletions(string partial, int argIndex) => [];
}
