using System.Text;
using ZoaReference.Common;
using ZoaReference.Features.Terminal.Services;

namespace ZoaReference.Features.Terminal.Commands;

public class DistanceCommand(PointResolver pointResolver) : ITerminalCommand
{
    public string Name => "distance";
    public string[] Aliases => ["dist", "bearing"];
    public string Summary => "Distance and true bearing between two fixes, navaids or airports";
    public string Usage => "distance <from> <to>\n" +
                           "    distance KSMF SUU    — Between an airport and a navaid\n" +
                           "    distance TUDOR KSMF  — Between a fix and an airport\n" +
                           "    bearing OAK FMG      — Same command, for the bearing";

    public async Task<CommandResult> ExecuteAsync(CommandArgs args)
    {
        if (args.Positional.Length < 2)
        {
            return CommandResult.FromError($"Usage: {args.CommandName} <from> <to>");
        }

        var points = new List<ResolvedPoint>();
        foreach (var ident in args.Positional[..2])
        {
            var point = await pointResolver.Resolve(ident);
            if (point is null)
            {
                return CommandResult.FromError($"No fix, navaid or airport found for '{ident.ToUpperInvariant()}'");
            }
            points.Add(point);
        }

        var (from, to) = (points[0], points[1]);
        var distance = GeoMath.DistanceNm(from.Latitude, from.Longitude, to.Latitude, to.Longitude);
        var bearing = GeoMath.InitialBearing(from.Latitude, from.Longitude, to.Latitude, to.Longitude);

        var sb = new StringBuilder();
        sb.AppendLine($"  From:      {TextFormatter.Colorize(from.Ident, AnsiColor.White)} ({from.Type})");
        sb.AppendLine($"  To:        {TextFormatter.Colorize(to.Ident, AnsiColor.White)} ({to.Type})");
        sb.AppendLine($"  Distance:  {TextFormatter.Colorize($"{distance:F1} nm", AnsiColor.Green)}");
        sb.AppendLine($"  Bearing:   {TextFormatter.Colorize($"{bearing:F1}° {GeoMath.CompassPoint(bearing)}", AnsiColor.Green)} (true)");
        return CommandResult.FromText(sb.ToString());
    }

    public IEnumerable<string> GetCompletions(string partial, int argIndex) => [];
}
