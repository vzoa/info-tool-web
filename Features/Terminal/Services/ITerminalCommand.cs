namespace ZoaReference.Features.Terminal.Services;

public interface ITerminalCommand
{
    string Name { get; }
    string[] Aliases { get; }
    string Summary { get; }
    string Usage { get; }

    /// <summary>
    /// Option names (without dashes) that take the next token as their value, e.g. <c>n</c>
    /// for <c>route SFO LAX -n 10</c>. Every other option is a plain switch, so
    /// <c>route -a SFO LAX</c> keeps both airports.
    /// </summary>
    IReadOnlySet<string> ValueOptions => CommandArgs.NoValueOptions;

    Task<CommandResult> ExecuteAsync(CommandArgs args);
    IEnumerable<string> GetCompletions(string partial, int argIndex);
}
