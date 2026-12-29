using System.Text;
using ZoaReference.Features.Charts.Models;
using ZoaReference.Features.Charts.Services;
using ZoaReference.Features.Terminal.Services;

namespace ZoaReference.Features.Terminal.Commands;

public class CifpCommand(CifpService cifpService) : ITerminalCommand
{
    private const int MaxSuggestions = 5;

    public string Name => "cifp";
    public string[] Aliases => [];
    public string Summary => "Show a procedure's fixes with altitude and speed restrictions";
    public string Usage => "cifp <airport> <procedure>\n" +
                           "    cifp OAK CNDEL6        — SID\n" +
                           "    cifp RNO SCOLA1        — STAR\n" +
                           "    cifp RNO ILS 17R       — Approach (asks when there are several)\n" +
                           "    cifp RNO RNAV17LZ      — Approach variant\n" +
                           "    cifp SFO LEGGS.BDEGA4  — STAR from one transition\n" +
                           "    cifp OAK CNDEL6.SUSEY  — SID to one exit\n" +
                           "    12000 = at, 12000A = at or above, 12000B = at or below, 250K = speed";

    public async Task<CommandResult> ExecuteAsync(CommandArgs args)
    {
        if (args.Positional.Length < 2)
        {
            return CommandResult.FromError("Usage: cifp <airport> <procedure>");
        }

        var airport = AirportIdHelper.NormalizeToIcao(args.Positional[0]);
        var (query, transition) = SplitTransition(string.Join(" ", args.Positional[1..]).ToUpperInvariant());

        var ids = await cifpService.FindProcedureIds(airport, query);
        if (ids.Count == 0)
        {
            var known = await cifpService.GetProcedureIds(airport);
            var (best, close) = FuzzyMatcher.Disambiguate(query, FuzzyMatcher.ScoreAll(query, known, id => id));
            ids = best is not null ? [best.Item] : close.Take(MaxSuggestions).Select(m => m.Item).ToList();
        }

        return ids.Count switch
        {
            0 => CommandResult.FromError(
                $"Procedure '{query}' not found at {airport}. Type 'help cifp' for the formats it accepts."),
            1 => await ShowProcedure(airport, ids[0], transition, query),
            _ => PickProcedure(airport, ids, transition, query)
        };
    }

    /// <summary>
    /// Splits off a transition: <c>LEGGS.BDEGA4</c> for a STAR, <c>CNDEL6.SUSEY</c> for a SID,
    /// with a dot or a space. The part with a digit is the procedure.
    /// </summary>
    private static (string Procedure, string? Transition) SplitTransition(string query)
    {
        var separator = query.IndexOf('.') is >= 0 and var dot ? dot : query.IndexOf(' ');
        if (separator <= 0 || separator == query.Length - 1)
        {
            return (query, null);
        }

        var first = query[..separator];
        var second = query[(separator + 1)..];
        return (first.Any(char.IsDigit), second.Any(char.IsDigit)) switch
        {
            (true, false) when second.Length > 1 => (first, second),
            (false, true) when query[separator] == '.' => (second, first),
            (false, true) when second.All(char.IsLetterOrDigit) && char.IsLetter(second[0]) => (second, first),
            _ => (query, null)
        };
    }

    private CommandResult PickProcedure(string airport, List<string> ids, string? transition, string query)
    {
        var sb = new StringBuilder();
        var selections = new Dictionary<int, Func<Task<CommandResult>>>();
        for (var i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            var name = char.IsDigit(id[^1]) && char.IsLetter(id[1]) ? id : $"{CifpService.DescribeApproach(id)} ({id})";
            sb.AppendLine($"{TextFormatter.Colorize($"  {i + 1,3})", AnsiColor.Cyan)} {name}");
            selections[i + 1] = () => ShowProcedure(airport, id, transition, query);
        }

        sb.AppendLine();
        sb.AppendLine($"  {TextFormatter.Colorize($"{ids.Count} procedures match '{query}'", AnsiColor.Gray)} — enter a number to open");
        return new CommandResult(sb.ToString()) { PendingSelections = selections };
    }

    private async Task<CommandResult> ShowProcedure(string airport, string id, string? transition, string query)
    {
        var detail = await cifpService.GetProcedureDetail(airport, id);
        if (detail is null)
        {
            return CommandResult.FromError($"Procedure '{id}' not found at {airport}");
        }

        if (transition is not null)
        {
            if (!detail.Transitions.TryGetValue(transition, out var legs))
            {
                var available = detail.Transitions.Count > 0 ? string.Join(", ", detail.Transitions.Keys) : "none";
                return CommandResult.FromError($"{id} has no transition '{transition}'. Available: {available}");
            }
            detail.Transitions.Clear();
            detail.Transitions[transition] = legs;
        }

        var type = detail.ProcedureType == CifpProcedureType.Approach
            ? CifpService.DescribeApproach(id)
            : detail.ProcedureType.ToString();

        var sb = new StringBuilder();
        sb.AppendLine(TextFormatter.Colorize($"  {detail.Airport} — {id} ({type})", AnsiColor.Orange));
        if (detail.ProcedureType != CifpProcedureType.Approach && IsRenumbered(query, id))
        {
            sb.AppendLine(TextFormatter.Colorize($"  Closest match to {query}", AnsiColor.Gray));
        }
        sb.Append(ProcedureDiagram.Render(detail));
        if (detail.ProcedureType == CifpProcedureType.Approach)
        {
            sb.AppendLine();
            sb.AppendLine($"  {TextFormatter.Colorize("IAF", AnsiColor.Green)}  {TextFormatter.Colorize("IF", AnsiColor.Yellow)}  {TextFormatter.Colorize("FAF", AnsiColor.Orange)}");
        }
        return CommandResult.FromText(sb.ToString());
    }

    /// <summary>Whether the user asked for a SID or STAR by a number other than the one found.</summary>
    private static bool IsRenumbered(string query, string id) =>
        query.Length > 0 && char.IsDigit(query[^1]) && char.IsDigit(id[^1]) && !query.Any(char.IsWhiteSpace) && query != id;

    public IEnumerable<string> GetCompletions(string partial, int argIndex) => [];
}
