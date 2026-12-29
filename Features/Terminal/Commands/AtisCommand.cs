using System.Text;
using Microsoft.Extensions.Options;
using ZoaReference.Features.DigitalAtis.Models;
using ZoaReference.Features.DigitalAtis.Repositories;
using ZoaReference.Features.Terminal.Services;

namespace ZoaReference.Features.Terminal.Commands;

public class AtisCommand(DigitalAtisRepository atisRepository, IOptionsMonitor<AppSettings> appSettings) : ITerminalCommand
{
    public string Name => "atis";
    public string[] Aliases => [];
    public string Summary => "Display current ATIS information";
    public string Usage => "atis <airport>   — Show ATIS for a specific airport (e.g., atis SFO)\n" +
                           "    atis --all/-a    — Show ATIS for all ZOA airports\n" +
                           "    atis all         — Same as --all";

    public Task<CommandResult> ExecuteAsync(CommandArgs args)
    {
        if (args.Flags.ContainsKey("all") || args.Flags.ContainsKey("a"))
        {
            return Task.FromResult(ShowAllAtis());
        }

        if (args.Positional.Length < 1)
        {
            var airports = atisRepository.GetAllAtis()
                .Select(a => a.IcaoId)
                .Distinct()
                .Order();
            var list = string.Join(", ", airports);
            return Task.FromResult(CommandResult.FromError(
                $"Available airports: {list}\nUsage: atis <airport> or atis --all"));
        }

        if (args.Positional[0].Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(ShowAllAtis());
        }

        var airportId = AirportIdHelper.NormalizeToIcao(args.Positional[0]);
        return Task.FromResult(ShowAirportAtis(airportId));
    }

    private CommandResult ShowAirportAtis(string icaoId)
    {
        if (!atisRepository.TryGetAtisForId(icaoId, out var record))
        {
            return CommandResult.FromError($"No ATIS available for {icaoId}");
        }

        var sb = new StringBuilder();
        AppendAtis(sb, icaoId, record);
        return CommandResult.FromText(sb.ToString());
    }

    private CommandResult ShowAllAtis()
    {
        var sb = new StringBuilder();
        foreach (var icaoId in appSettings.CurrentValue.ArtccAirports.AtisAirports)
        {
            if (atisRepository.TryGetAtisForId(icaoId, out var record))
            {
                AppendAtis(sb, icaoId, record);
            }
            else
            {
                sb.AppendLine(TextFormatter.Colorize($"  No ATIS available for {icaoId}", AnsiColor.Gray));
            }
        }
        return CommandResult.FromText(sb.ToString());
    }

    private static void AppendAtis(StringBuilder sb, string icaoId, DigitalAtisRecord record)
    {
        foreach (var atis in new[] { record.Combined, record.Departure, record.Arrival }.OfType<Atis>())
        {
            var type = atis.Type == Atis.AtisType.Combined ? "" : $" {atis.Type}";
            sb.AppendLine(TextFormatter.Colorize(
                $"  {icaoId}{type} — INFO {atis.InfoLetter} {atis.IssueTime:HHmm}Z — A{atis.Altimeter:D4}", AnsiColor.Orange));
            sb.Append(TextFormatter.Wrap(atis.WeatherText));
            sb.Append(TextFormatter.Wrap(atis.StatusText));
            sb.AppendLine();
        }
    }

    public IEnumerable<string> GetCompletions(string partial, int argIndex)
    {
        if (argIndex <= 1)
        {
            return atisRepository.GetAllAtis()
                .Select(a => a.IcaoId)
                .Distinct()
                .Where(id => id.StartsWith(partial, StringComparison.OrdinalIgnoreCase));
        }
        return [];
    }
}
