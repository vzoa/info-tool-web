using System.Text;
using ZoaReference.Features.Nasr.Models;
using ZoaReference.Features.Nasr.Services;
using ZoaReference.Features.Terminal.Services;

namespace ZoaReference.Features.Terminal.Commands;

public class NavaidCommand(NasrDataService nasrDataService) : ITerminalCommand
{
    public string Name => "navaid";
    public string[] Aliases => ["nav"];
    public string Summary => "Search navaids by ID, name, or type";
    public string Usage => "navaid <query>\n" +
                           "    navaid SJC           — Search by navaid ID\n" +
                           "    navaid VORTAC        — Search by type\n" +
                           "    navaid SFO OAK RNO   — Look up multiple navaids at once";

    public async Task<CommandResult> ExecuteAsync(CommandArgs args)
    {
        if (args.Positional.Length < 1)
        {
            return CommandResult.FromError("Usage: navaid <query>");
        }

        // Several words are one navaid's name ("BIG SUR") if there is such a navaid, else a
        // lookup each: `navaid SFO OAK RNO`.
        var query = string.Join(" ", args.Positional);
        if (args.Positional.Length > 1 && (await nasrDataService.GetNavaidIdsByName(query)).Count == 0)
        {
            return await LookupMultiple(args.Positional);
        }

        var results = await nasrDataService.SearchNavaids(query);

        if (results.Count == 0)
        {
            return CommandResult.FromError($"No navaids found matching '{query}'");
        }

        return CommandResult.FromText(FormatResultsTable(query, results));
    }

    private async Task<CommandResult> LookupMultiple(string[] queries)
    {
        var sb = new StringBuilder();
        var notFound = new List<string>();
        var anyFound = false;

        foreach (var query in queries)
        {
            var results = await nasrDataService.SearchNavaids(query);

            if (results.Count == 0)
            {
                notFound.Add(query);
                continue;
            }

            if (anyFound)
            {
                sb.AppendLine();
            }
            sb.Append(FormatResultsTable(query, results));
            anyFound = true;
        }

        if (!anyFound)
        {
            return CommandResult.FromError(
                $"No navaids found matching: {string.Join(", ", notFound)}");
        }

        if (notFound.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(TextFormatter.Colorize(
                $"  No matches for: {string.Join(", ", notFound)}", AnsiColor.Gray));
        }

        return CommandResult.FromText(sb.ToString());
    }

    private static string FormatResultsTable(string query, IReadOnlyList<NavaidInfo> results)
    {
        var displayed = results.Take(30).ToList();
        var sb = new StringBuilder();
        var widths = new[] { 6, 20, 9, 8, 20, 22 };
        sb.Append(TextFormatter.FormatTableHeader($"Navaids — '{query}'",
            ["ID", "Name", "Type", "Freq", "Location", "Coordinates"], widths));

        foreach (var nav in displayed)
        {
            var coords = $"{nav.Latitude:F4}, {nav.Longitude:F4}";
            var location = nav.State.Length > 0 ? $"{TextFormatter.Truncate(nav.City, 15)}, {nav.State}" : nav.City;
            sb.AppendLine(TextFormatter.FormatTableRow(
                [nav.Id, TextFormatter.Truncate(nav.Name, 19), nav.Type, nav.Frequency, location, coords],
                widths));
        }

        if (results.Count > 30)
        {
            sb.AppendLine($"  {TextFormatter.Colorize($"... and {results.Count - 30} more", AnsiColor.Gray)}");
        }

        return sb.ToString();
    }

    public IEnumerable<string> GetCompletions(string partial, int argIndex) => [];
}
