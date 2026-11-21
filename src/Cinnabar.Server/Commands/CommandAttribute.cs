namespace Cinnabar.Server.Commands;

/// <summary>
/// Declares the command a handler implements. The dispatcher discovers handlers by this attribute.
/// </summary>
/// <param name="name">The command name, matched case-insensitively.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class CommandAttribute(string name) : Attribute
{
    /// <summary>The command name, in upper case.</summary>
    public string Name { get; } = name.ToUpperInvariant();

    /// <summary>Minimum number of arguments (not counting the name).</summary>
    public int MinArgs { get; init; }

    /// <summary>Maximum number of arguments; <c>-1</c> means unlimited.</summary>
    public int MaxArgs { get; init; } = -1;

    /// <summary>Routing and validation flags.</summary>
    public CommandFlags Flags { get; init; }

    /// <summary>The command family shown in documentation and <c>COMMAND</c> output.</summary>
    public string Group { get; init; } = "generic";

    /// <summary>The argument syntax, for example <c>key value [EX seconds]</c>.</summary>
    public string Syntax { get; init; } = "";

    /// <summary>Returns <see langword="true"/> if <paramref name="count"/> arguments are acceptable.</summary>
    public bool AcceptsArgumentCount(int count) => count >= MinArgs && (MaxArgs < 0 || count <= MaxArgs);
}
