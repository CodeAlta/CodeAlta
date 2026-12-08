namespace CodeAlta.Catalog.Skills;

/// <summary>
/// Represents parsed canonical Agent Skills frontmatter metadata.
/// </summary>
public sealed record SkillFrontmatter
{
    /// <summary>
    /// Gets the skill name.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// Gets the skill description.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// Gets the optional license value.
    /// </summary>
    public string? License { get; init; }

    /// <summary>
    /// Gets the optional compatibility note.
    /// </summary>
    public string? Compatibility { get; init; }

    /// <summary>
    /// Gets portable metadata entries.
    /// </summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Gets the optional allowed-tools string.
    /// </summary>
    public string? AllowedTools { get; init; }

    /// <summary>
    /// Gets unknown top-level frontmatter field names.
    /// </summary>
    public IReadOnlyList<string> UnknownTopLevelFields { get; init; } = [];

    /// <summary>
    /// Gets whether the skill asks not to be offered to the model (<c>disable-model-invocation: true</c>, as GitHub
    /// Copilot and Claude Code write it): the user still activates it by name.
    /// </summary>
    public bool DisableModelInvocation { get; init; }

    /// <summary>
    /// Gets whether the user can invoke the skill directly with <c>/name</c> (<c>user-invocable</c>; defaults to
    /// <see langword="true"/>). Setting <c>user-invocable: false</c> hides the skill from the <c>/</c> picker while
    /// keeping it available to the model.
    /// </summary>
    public bool UserInvocable { get; init; } = true;

    /// <summary>
    /// Gets additional guidance on when the model should invoke this skill (<c>when_to_use</c>).
    /// </summary>
    public string? WhenToUse { get; init; }

    /// <summary>
    /// Gets the optional autocomplete argument hint (<c>argument-hint</c>), such as <c>[issue-number]</c>.
    /// </summary>
    public string? ArgumentHint { get; init; }

    /// <summary>
    /// Gets optional named positional argument identifiers declared in <c>arguments</c>.
    /// </summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>
    /// Gets optional file glob patterns declared in <c>paths</c> indicating which files this skill applies to.
    /// </summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary>
    /// Gets the optional execution context hint (<c>context</c>, such as <c>fork</c>).
    /// </summary>
    public string? Context { get; init; }

    /// <summary>
    /// Gets the optional subagent type hint (<c>agent</c>, such as <c>Explore</c>).
    /// </summary>
    public string? Agent { get; init; }

    /// <summary>
    /// Gets the optional model hint (<c>model</c>). When a list of fallback models is declared, contains the comma-separated summary;
    /// see <see cref="Models"/> for the ordered list of entries.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// Gets the ordered model preference entries declared in <c>model</c> (a single string or YAML list of fallbacks).
    /// </summary>
    public IReadOnlyList<string> Models { get; init; } = [];

    /// <summary>
    /// Gets the optional CodeAlta model tier hint (<c>tier</c>: <c>complex</c>, <c>standard</c>, <c>quick</c>, or <c>inherit</c>).
    /// </summary>
    public string? Tier { get; init; }

    /// <summary>
    /// Gets the optional reasoning effort hint (<c>effort</c>, <c>reasoning-effort</c>, or <c>reasoning_effort</c>).
    /// </summary>
    public string? Effort { get; init; }

    /// <summary>
    /// Gets the optional shell hint (<c>shell</c>, such as <c>bash</c> or <c>powershell</c>).
    /// </summary>
    public string? Shell { get; init; }
}
