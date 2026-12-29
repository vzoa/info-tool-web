using ZoaReference.Features.Terminal.Services;

namespace ZoaReference.Features.Terminal.Commands;

public class OpenCommand : ITerminalCommand
{
    public string Name => "open";
    public string[] Aliases => ["vis", "tdls", "strips"];
    public string Summary => "Open external tools in a new tab";
    public string Usage => "vis                — Open the airspace visualizer in a new tab\n" +
                           "    tdls [facility]    — Open TDLS, e.g. tdls RNO\n" +
                           "    strips [facility]  — Open flight strips, e.g. strips NCT\n" +
                           "    open <name>        — Open a tool by name";

    private static readonly Dictionary<string, (string Label, string Url)> Tools = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vis"]    = ("Airspace Visualizer", "https://airspace.oakartcc.org/"),
        ["tdls"]   = ("TDLS",                "https://tdls.virtualnas.net/"),
        ["strips"] = ("Flight Strips",       "https://strips.virtualnas.net/"),
    };

    public Task<CommandResult> ExecuteAsync(CommandArgs args)
    {
        var words = args.CommandName == "open" ? args.Positional : [args.CommandName, .. args.Positional];
        var toolName = words.FirstOrDefault() ?? "";

        if (Tools.TryGetValue(toolName, out var tool))
        {
            // TDLS and flight strips have a page per facility; the visualizer does not.
            var facility = words.Length > 1 && toolName != "vis" ? words[1].ToUpperInvariant() : "";
            if (!facility.All(char.IsAsciiLetterOrDigit))
            {
                return Task.FromResult(CommandResult.FromError($"Invalid facility: '{facility}'"));
            }

            var label = facility.Length > 0 ? $"{tool.Label} for {facility}" : tool.Label;
            return Task.FromResult(CommandResult.FromTab(
                $"  Opening: {TextFormatter.Colorize(label, AnsiColor.Green)}", tool.Url + facility));
        }

        return Task.FromResult(CommandResult.FromError(
            $"Unknown tool: '{toolName}'. Available: {string.Join(", ", Tools.Keys)}"));
    }

    public IEnumerable<string> GetCompletions(string partial, int argIndex)
    {
        if (argIndex <= 1)
        {
            return Tools.Keys
                .Where(k => k.StartsWith(partial, StringComparison.OrdinalIgnoreCase));
        }
        return [];
    }
}
