using System.Globalization;
using ZoaReference.Features.IcaoReference.Repositories;
using ZoaReference.Features.Terminal.Services;

namespace ZoaReference.Features.Terminal.Commands;

public class VatsimRadarCommand(PointResolver pointResolver, AirportRepository airportRepository) : ITerminalCommand
{
    private const string VatsimRadarUrl = "https://vatsim-radar.com/";

    public string Name => "vr";
    public string[] Aliases => [];
    public string Summary => "Open VATSIM Radar, optionally centered on airports";
    public string Usage => "vr [airport...] [-z zoom]\n" +
                           "    vr            — Open VATSIM Radar in a new tab\n" +
                           "    vr SFO        — Center on San Francisco\n" +
                           "    vr SMF RNO    — Center between Sacramento and Reno\n" +
                           "    vr OAK -z 10  — Center on Oakland at zoom level 10";

    public IReadOnlySet<string> ValueOptions { get; } = new HashSet<string> { "z", "zoom" };

    public async Task<CommandResult> ExecuteAsync(CommandArgs args)
    {
        var parameters = new List<string>();
        var label = "VATSIM Radar";

        if (args.Positional.Length > 0)
        {
            var points = new List<ResolvedPoint>();
            foreach (var ident in args.Positional)
            {
                var point = await pointResolver.ResolveAirportFirst(ident);
                if (point is null)
                {
                    return CommandResult.FromError($"No airport, navaid or fix found for '{ident.ToUpperInvariant()}'");
                }
                points.Add(point);
            }

            parameters.Add(string.Create(CultureInfo.InvariantCulture,
                $"center={points.Average(p => p.Longitude):F5},{points.Average(p => p.Latitude):F5}"));
            label += points.Count == 1
                ? $" centered on {points[0].Ident}"
                : $" centered between {string.Join(", ", points.Select(p => p.Ident))}";
        }

        if (args.OptionValue("z", "zoom") is { } zoomText)
        {
            if (!int.TryParse(zoomText, NumberStyles.None, CultureInfo.InvariantCulture, out var zoom))
            {
                return CommandResult.FromError($"Invalid zoom level: '{zoomText}'");
            }
            parameters.Add($"zoom={zoom}");
        }

        var url = parameters.Count > 0 ? $"{VatsimRadarUrl}?{string.Join("&", parameters)}" : VatsimRadarUrl;
        return CommandResult.FromTab($"  Opening: {TextFormatter.Colorize(label, AnsiColor.Green)}", url);
    }

    public IEnumerable<string> GetCompletions(string partial, int argIndex) =>
        airportRepository.AllAirportIds
            .Where(id => id.StartsWith(partial, StringComparison.OrdinalIgnoreCase))
            .Take(20);
}
