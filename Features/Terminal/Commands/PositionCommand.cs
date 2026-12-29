using System.Text;
using ZoaReference.Features.Terminal.Services;
using ZoaReference.Features.VnasData.Models;
using ZoaReference.Features.VnasData.Services;

namespace ZoaReference.Features.Terminal.Commands;

public class PositionCommand(CachedVnasDataService vnasDataService) : ITerminalCommand
{
    public string Name => "position";
    public string[] Aliases => ["pos"];
    public string Summary => "Search ATC positions by name, callsign, or radio name";
    public string Usage => "position <query>\n" +
                           "    position NorCal  — Search positions matching 'NorCal'\n" +
                           "    position TWR     — Search tower positions\n" +
                           "    position 2B      — Search by STARS TCP\n" +
                           "    position 125.35  — Search by frequency";

    public async Task<CommandResult> ExecuteAsync(CommandArgs args)
    {
        if (args.Positional.Length < 1)
        {
            return CommandResult.FromError("Usage: position <query>");
        }

        var query = string.Join(" ", args.Positional);
        var facilities = await vnasDataService.GetArtccFacilities("ZOA");

        var tcps = facilities
            .SelectMany(f => f.Facility.StarsConfiguration?.Tcps ?? [])
            .DistinctBy(t => t.Id)
            .ToDictionary(t => t.Id, t => $"{t.Subset}{t.SectorId}");

        var positions = facilities
            .SelectMany(f => f.Facility.Positions ?? [])
            .Select(p => new PositionExtended(p, tcps.GetValueOrDefault(p.StarsConfiguration?.TcpId ?? "")))
            .Where(p =>
                p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.Callsign.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.RadioName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.Tcp.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                FormatFrequency(p.Frequency).Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(30)
            .ToList();

        if (positions.Count == 0)
        {
            return CommandResult.FromError($"No positions found matching '{query}'");
        }

        var sb = new StringBuilder();
        var widths = new[] { 26, 6, 16, 20, 10 };
        sb.Append(TextFormatter.FormatTableHeader($"Positions — '{query}'",
            ["Name", "TCP", "Callsign", "Radio Name", "Frequency"], widths));

        foreach (var pos in positions)
        {
            var freq = pos.Frequency > 0 ? FormatFrequency(pos.Frequency) : "-";
            sb.AppendLine(TextFormatter.FormatTableRow(
                [TextFormatter.Truncate(pos.Name, 25), pos.Tcp, TextFormatter.Truncate(pos.Callsign, 15),
                 TextFormatter.Truncate(pos.RadioName, 19), freq],
                widths));
        }

        return CommandResult.FromText(sb.ToString());
    }

    private static string FormatFrequency(int freq)
    {
        return $"{freq / 1000000.0:F3}";
    }

    public IEnumerable<string> GetCompletions(string partial, int argIndex) => [];
}
