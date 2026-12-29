using System.Globalization;
using System.Text;
using ZoaReference.Common;
using ZoaReference.Features.Terminal.Services;

namespace ZoaReference.Features.Terminal.Commands;

public class DescentCommand(PointResolver pointResolver) : ITerminalCommand
{
    private const double FeetPerNm = 318.0;
    private const string UsageLine = "Usage: descent <altitude> <altitude|distance>, or descent <from> <to>";

    public string Name => "descent";
    public string[] Aliases => ["desc", "des"];
    public string Summary => "Plan a descent on a 3° glideslope (318 ft/nm)";
    public string Usage => "descent <altitude> <altitude|distance>\n" +
                           "    descent 100 020     — Distance needed from 10,000 ft to 2,000 ft\n" +
                           "    descent 100 12.5    — Altitude after 12.5 nm from 10,000 ft\n" +
                           "    descent TUDOR KSMF  — Descent available between two fixes, navaids or airports\n" +
                           "    Altitudes are in hundreds of feet. For the second value, 3 digits is an\n" +
                           "    altitude; 1-2 digits or a decimal is a distance in nm.";

    public async Task<CommandResult> ExecuteAsync(CommandArgs args)
    {
        if (args.Positional.Length < 2)
        {
            return CommandResult.FromError(UsageLine);
        }

        var (first, second) = (args.Positional[0], args.Positional[1]);
        if (first.All(char.IsLetter) && second.All(char.IsLetter))
        {
            return await DescentBetween(first, second);
        }

        if (!TryParseAltitude(first, out var fromAltitude))
        {
            return CommandResult.FromError($"Invalid altitude: '{first}'. {UsageLine}");
        }

        if (second.Contains('.') || second.Length <= 2)
        {
            return double.TryParse(second, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var distance)
                ? FormatAltitudeResult(fromAltitude, distance, fromAltitude - distance * FeetPerNm)
                : CommandResult.FromError($"Invalid distance: '{second}'. {UsageLine}");
        }

        if (!TryParseAltitude(second, out var toAltitude))
        {
            return CommandResult.FromError($"Invalid altitude: '{second}'. {UsageLine}");
        }

        return toAltitude >= fromAltitude
            ? CommandResult.FromError("Start altitude must be higher than target altitude.")
            : FormatDistanceResult(fromAltitude, toAltitude, (fromAltitude - toAltitude) / FeetPerNm);
    }

    /// <summary>Altitudes are always hundreds of feet: "100" is 10,000 ft and "020" is 2,000 ft.</summary>
    private static bool TryParseAltitude(string text, out double feet)
    {
        var parsed = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var hundreds);
        feet = hundreds * 100;
        return parsed;
    }

    private async Task<CommandResult> DescentBetween(string fromIdent, string toIdent)
    {
        var from = await pointResolver.Resolve(fromIdent);
        if (from is null)
        {
            return CommandResult.FromError($"No fix, navaid or airport found for '{fromIdent.ToUpperInvariant()}'");
        }

        var to = await pointResolver.Resolve(toIdent);
        if (to is null)
        {
            return CommandResult.FromError($"No fix, navaid or airport found for '{toIdent.ToUpperInvariant()}'");
        }

        var distance = GeoMath.DistanceNm(from.Latitude, from.Longitude, to.Latitude, to.Longitude);

        var sb = new StringBuilder();
        sb.AppendLine(TextFormatter.Colorize("  Fix-to-Fix Descent", AnsiColor.Orange));
        sb.AppendLine();
        sb.AppendLine($"  From:       {TextFormatter.Colorize(from.Ident, AnsiColor.White)} ({from.Type})");
        sb.AppendLine($"  To:         {TextFormatter.Colorize(to.Ident, AnsiColor.White)} ({to.Type})");
        sb.AppendLine($"  Distance:   {TextFormatter.Colorize($"{distance:F1} nm", AnsiColor.Green)}");
        sb.AppendLine($"  Available:  {TextFormatter.Colorize($"{Math.Floor(distance * FeetPerNm):N0} ft", AnsiColor.Green)} at 318 ft/nm");
        return CommandResult.FromText(sb.ToString());
    }

    private static CommandResult FormatDistanceResult(double fromAlt, double toAlt, double distance)
    {
        var sb = new StringBuilder();
        sb.AppendLine(TextFormatter.Colorize("  Descent Calculation", AnsiColor.Orange));
        sb.AppendLine();
        sb.AppendLine($"  From:     {TextFormatter.Colorize(FormatAltitude(fromAlt), AnsiColor.White)}");
        sb.AppendLine($"  To:       {TextFormatter.Colorize(FormatAltitude(toAlt), AnsiColor.White)}");
        sb.AppendLine($"  Distance: {TextFormatter.Colorize($"{distance:F1} nm", AnsiColor.Green)}");
        sb.AppendLine($"  Rate:     318 ft/nm (3° glideslope)");
        return CommandResult.FromText(sb.ToString());
    }

    private static CommandResult FormatAltitudeResult(double fromAlt, double distance, double resultAlt)
    {
        var sb = new StringBuilder();
        sb.AppendLine(TextFormatter.Colorize("  Descent Calculation", AnsiColor.Orange));
        sb.AppendLine();
        sb.AppendLine($"  From:       {TextFormatter.Colorize(FormatAltitude(fromAlt), AnsiColor.White)}");
        sb.AppendLine($"  After:      {TextFormatter.Colorize($"{distance:F1} nm", AnsiColor.White)}");
        sb.AppendLine($"  Altitude:   {TextFormatter.Colorize(FormatAltitude(resultAlt), AnsiColor.Green)}");
        sb.AppendLine($"  Rate:       318 ft/nm (3° glideslope)");
        return CommandResult.FromText(sb.ToString());
    }

    private static string FormatAltitude(double feet)
    {
        if (feet >= 18000)
        {
            return $"FL{feet / 100:F0} ({feet:N0} ft)";
        }
        return $"{feet:N0} ft";
    }

    public IEnumerable<string> GetCompletions(string partial, int argIndex) => [];
}
