using System.Text.Json;
using CodeAlta.Artifacts;

namespace CodeAlta.Plugins.Abstractions;

/// <summary>
/// A type of artifact a plugin brings: what gives a kind of artifact (a page, a deck of slides, a design system) its own
/// way to be created, checked, changed and upgraded. The host does everything a type shares with the others: the folder
/// and the zip, the catalog, the sandboxed page, trust, the review record, the commands of <c>alta artifact</c>.
/// </summary>
/// <remarks>
/// Return it from <see cref="PluginBase.GetArtifactTypes"/>. A type the application brings has a plain id (<c>page</c>);
/// the type of any other plugin has the id of its plugin before a dot (<c>acme.board</c>).
/// </remarks>
public sealed record ArtifactTypeContribution
{
    /// <summary>The longest name of a type.</summary>
    public const int MaximumDisplayNameLength = 80;

    /// <summary>The longest description of a type.</summary>
    public const int MaximumDescriptionLength = 500;

    /// <summary>Gets the id of the type, as the manifest of an artifact writes it (<see cref="ArtifactManifest.Type"/>).</summary>
    public required string Id { get; init; }

    /// <summary>Gets the name of the type, such as <c>Slides</c>.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Gets what an artifact of the type is, in a sentence or two. It is written for people and for agents.</summary>
    public required string Description { get; init; }

    /// <summary>
    /// Gets the icon of the card of the type, given as the icon of a canvas is (<see cref="PluginCanvasContribution.Icon"/>);
    /// null for the icon the host gives a type without one.
    /// </summary>
    public string? Icon { get; init; }

    /// <summary>Gets the color of the card of the type, as <c>#rgb</c> or <c>#rrggbb</c>; null for the color of the host.</summary>
    public string? Color { get; init; }

    /// <summary>Gets the banner of the card of the type: the path of an image of the plugin package, relative to its folder; null for none.</summary>
    public string? Banner { get; init; }

    /// <summary>
    /// Gets the editor of the type: a script of the plugin that CodeAlta Desktop shows in a panel beside the page of an
    /// artifact of the type; null for a type without one. Its <c>alta.rpc.invoke(name, input)</c> runs the operation
    /// <c>name</c> of the type on the artifact, at the revision the tab shows, as <c>alta artifact op</c> does;
    /// <c>artifact.state</c> gives the artifact and what is selected in its page, <c>artifact.select</c> sets that
    /// selection, and <c>alta.rpc.subscribe("artifact.state", ...)</c> follows both.
    /// </summary>
    public PluginScript? Editor { get; init; }

    /// <summary>
    /// Gets the command that starts an artifact of the type from the prompt, without its slash, such as <c>slides</c> for
    /// <c>/slides</c>; null for <see cref="Command"/>, made from the id.
    /// </summary>
    public string? SlashCommand { get; init; }

    /// <summary>Gets the name of the skill that teaches an agent to write an artifact of the type; null for none.</summary>
    public string? SkillName { get; init; }

    /// <summary>Gets the id of the dedicated agent prompt that drives sessions authoring an artifact of the type (such as <c>artifact-page</c>); null for the default agent prompt.</summary>
    public string? AgentPromptName { get; init; }

    /// <summary>Gets a JSON Schema, as text, of what a caller gives to start an artifact of the type (<see cref="ArtifactCreateContext.Input"/>), or <see langword="null"/> for a type that takes nothing.</summary>
    public string? CreateInputSchema { get; init; }

    /// <summary>Gets the oldest version of the type whose artifacts <see cref="IArtifactType.MigrateAsync"/> upgrades.</summary>
    public int MinTypeVersion { get; init; } = 1;

    /// <summary>Gets the version of the type this plugin writes (<see cref="ArtifactManifest.TypeVersion"/>).</summary>
    public int CurrentTypeVersion { get; init; } = 1;

    /// <summary>Gets what creates, checks, changes and upgrades the artifacts of the type.</summary>
    public required IArtifactType Handler { get; init; }

    /// <summary>Gets the command of the type, without its slash: <see cref="SlashCommand"/>, or the id with a hyphen for its dot.</summary>
    public string Command => SlashCommand ?? Id.Replace('.', '-');

    /// <summary>Gets a message that says why the contribution is not valid, or <see langword="null"/> when it is.</summary>
    /// <returns>The reason, in a sentence.</returns>
    public string? Validate()
    {
        if (!ArtifactManifest.IsTypeId(Id)) return "has an id that is not lowercase letters, digits and hyphens, with one dot after the id of its plugin, such as acme.board";
        if (NameProblem(DisplayName) is { } name) return name;
        if (string.IsNullOrWhiteSpace(Description) || Description.Length > MaximumDescriptionLength || Description.Any(char.IsControl)) return $"has no description, or one longer than {MaximumDescriptionLength} characters or not on one line";
        if (Color is not null && !ArtifactCard.IsColor(Color)) return "has a color that is not #rgb or #rrggbb";
        if (Banner is not null && !ArtifactPath.IsSafe(Banner)) return "has a banner that is not the path of a file inside the package of its plugin";
        if (Icon is not null && (string.IsNullOrWhiteSpace(Icon) || Icon.Length > 256 || Icon.Any(char.IsControl) || (Icon.Contains('/') && !ArtifactPath.IsSafe(Icon)))) return "has an icon that is not the name of an icon or the path of a file inside the package of its plugin";
        if (SkillName is not null && !ArtifactName.IsValid(SkillName)) return "names a skill whose name is not lowercase letters, digits and hyphens";
        if (AgentPromptName is not null && !ArtifactName.IsValid(AgentPromptName)) return "names an agent prompt whose id is not lowercase letters, digits and hyphens";
        if (SchemaProblem(CreateInputSchema) is { } schema) return "has a creation input whose schema " + schema;
        if (!ArtifactName.IsValid(Command) || Command.Length > 32) return $"has a command '{Command}' that is not 1 to 32 lowercase letters, digits and hyphens";
        if (MinTypeVersion < 1 || CurrentTypeVersion < MinTypeVersion) return "has versions that are not 1 or more, the oldest first";
        if (Editor is { } editor && (!editor.HasEntry || editor.Modules is null || editor.Modules.Count >= PluginScript.MaximumModules || editor.Source is { Length: > PluginScript.MaximumSourceLength }
            || editor.Modules.Any(static module => module.Value is not { Length: <= PluginScript.MaximumSourceLength })))
        {
            return "has an editor whose script names no entry, or has more modules or longer ones than a script may";
        }

        if (Handler is null) return "has no handler";
        var operations = Handler.Operations;
        if (operations is null) return "has no list of operations";
        foreach (var operation in operations)
        {
            if (operation?.Validate() is { } reason) return $"has an operation '{operation.Name}' that {reason}";
            if (operation is null) return "has an operation that is null";
        }

        return operations.Select(static operation => operation.Name).Distinct(StringComparer.Ordinal).Count() == operations.Count ? null : "names an operation twice";
    }

    // The name a contribution to artifacts is shown by: on one line, and short.
    internal static string? NameProblem(string? displayName)
        => string.IsNullOrWhiteSpace(displayName) || displayName.Length > MaximumDisplayNameLength || displayName.Any(char.IsControl)
            ? $"has no display name, or one longer than {MaximumDisplayNameLength} characters or not on one line"
            : null;

    // A schema a contribution gives as text is JSON, and an object.
    internal static string? SchemaProblem(string? schema)
    {
        if (schema is null) return null;
        try
        {
            using var document = JsonDocument.Parse(schema);
            return document.RootElement.ValueKind == JsonValueKind.Object ? null : "is not a JSON object";
        }
        catch (JsonException)
        {
            return "is not JSON";
        }
    }
}

/// <summary>
/// Thrown by an operation of a type of artifact, or by its creation, for what its caller got wrong: a slide that does
/// not exist, a value out of its range. The host gives its code and its message to the caller as they are; any other
/// exception is a fault of the type.
/// </summary>
public sealed class ArtifactOperationException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="code">A stable code the caller can test, such as <c>slide.notFound</c>.</param>
    /// <param name="message">What is wrong, for a person or an agent.</param>
    public ArtifactOperationException(string code, string message)
        : base(message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
    }

    /// <summary>Gets the stable code of what is wrong.</summary>
    public string Code { get; }
}

/// <summary>
/// What a type of artifact does. Only <see cref="CreateAsync"/> has to be written: a type that checks nothing, has one
/// version and no operation of its own is a type all the same.
/// </summary>
/// <remarks>
/// <para>
/// A member receives the folder of the artifact and writes nowhere else. It never writes <c>artifact.json</c>: it gives
/// back the manifest, and the host writes it. The manifest it receives is a copy: changing it changes nothing.
/// </para>
/// <para>
/// A type is code the user trusts, as any plugin is: the host cannot keep it from writing elsewhere. What the host does
/// hold is what it can see: an operation that says it only reads and leaves the artifact changed is refused, a manifest
/// that is given back is checked before it is written, and an operation that asks for it runs on a copy of the artifact.
/// </para>
/// <para>
/// A member added to this interface later comes with what it does by default, so that a plugin written before it still
/// compiles.
/// </para>
/// </remarks>
public interface IArtifactType
{
    /// <summary>Gets the operations that change or read an artifact of the type, which its editor, agents and scripts all run.</summary>
    IReadOnlyList<ArtifactOperation> Operations => [];

    /// <summary>Writes the files of a new artifact of the type: its page, and what the type keeps beside it.</summary>
    /// <param name="context">The new artifact: its folder, which is empty, and the manifest the host made for it.</param>
    /// <param name="cancellationToken">A token to cancel the creation.</param>
    /// <returns>The manifest of the artifact, with what the type sets in it: its entry, its type data, what its page asks.</returns>
    ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken);

    /// <summary>Checks what only the type knows of an artifact: the shape of its type data, the files it must have.</summary>
    /// <param name="context">The artifact.</param>
    /// <param name="cancellationToken">A token to cancel the check.</param>
    /// <returns>What is wrong; empty when nothing is.</returns>
    ValueTask<IReadOnlyList<ArtifactProblem>> ValidateAsync(ArtifactTypeContext context, CancellationToken cancellationToken) => new([]);

    /// <summary>
    /// Upgrades an artifact of an older version of the type to <see cref="ArtifactMigrateContext.ToVersion"/>. The host
    /// calls it on a copy of the artifact, which replaces the artifact only when the upgrade ended: a failure leaves the
    /// artifact as it was.
    /// </summary>
    /// <param name="context">The copy of the artifact and the versions.</param>
    /// <param name="cancellationToken">A token to cancel the upgrade.</param>
    /// <returns>The manifest of the upgraded artifact. The host sets its type version.</returns>
    /// <exception cref="NotSupportedException">The type has one version and upgrades nothing.</exception>
    ValueTask<ArtifactManifest> MigrateAsync(ArtifactMigrateContext context, CancellationToken cancellationToken)
        => throw new NotSupportedException("This type of artifact has no older version to upgrade from.");

    /// <summary>Describes what an artifact holds, in Markdown, for an agent that has not read its files.</summary>
    /// <param name="context">The artifact.</param>
    /// <param name="cancellationToken">A token to cancel the description.</param>
    /// <returns>The description, or <see langword="null"/> when the type has nothing to add to the card.</returns>
    ValueTask<string?> DescribeAsync(ArtifactTypeContext context, CancellationToken cancellationToken) => new((string?)null);
}

/// <summary>An artifact, as a member of its type receives it.</summary>
/// <param name="Folder">The full path of the folder of the artifact. A member writes nowhere else.</param>
/// <param name="Manifest">The manifest of the artifact.</param>
public sealed record ArtifactTypeContext(string Folder, ArtifactManifest Manifest);

/// <summary>A new artifact, as the type that creates it receives it.</summary>
/// <param name="Folder">The full path of the folder of the artifact, which exists and is empty.</param>
/// <param name="Manifest">The manifest the host made: the identity, the type and its version, the card.</param>
public sealed record ArtifactCreateContext(string Folder, ArtifactManifest Manifest)
{
    /// <summary>Gets what the caller gave the type to start from, as the type defines it; null for an artifact that starts empty.</summary>
    public JsonElement? Input { get; init; }
}

/// <summary>An artifact to upgrade, as its type receives it.</summary>
/// <param name="Folder">The full path of a copy of the artifact, which the type changes in place.</param>
/// <param name="Manifest">The manifest of the artifact, of the version <paramref name="FromVersion"/>.</param>
/// <param name="FromVersion">The version of the type the artifact was written with.</param>
/// <param name="ToVersion">The version to upgrade to: the one the plugin writes.</param>
public sealed record ArtifactMigrateContext(string Folder, ArtifactManifest Manifest, int FromVersion, int ToVersion);

/// <summary>Runs an operation of a type on an artifact.</summary>
/// <param name="context">The artifact and the input of the operation.</param>
/// <param name="cancellationToken">A token to cancel the operation.</param>
/// <returns>What the operation changed and answers.</returns>
public delegate ValueTask<ArtifactOperationResult> ArtifactOperationHandler(ArtifactOperationContext context, CancellationToken cancellationToken);

/// <summary>
/// An operation of a type of artifact: one named change, or one named read, such as adding a slide or listing the tokens
/// of a design system. The editor of the type and <c>alta artifact op</c> run the same operation, so that what a person
/// does in the window and what an agent or a script does are the same change.
/// </summary>
public sealed record ArtifactOperation
{
    /// <summary>Gets the name of the operation: 1 to 64 lowercase letters, digits and hyphens, such as <c>add-slide</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Gets one sentence that says what the operation does, written for an agent.</summary>
    public required string Description { get; init; }

    /// <summary>Gets a JSON Schema, as text, of the input of the operation, or <see langword="null"/> for an operation without input.</summary>
    public string? InputSchema { get; init; }

    /// <summary>Gets a JSON Schema, as text, of what the operation answers (<see cref="ArtifactOperationResult.Output"/>), or <see langword="null"/> when it answers nothing or does not say.</summary>
    public string? OutputSchema { get; init; }

    /// <summary>
    /// Gets a value indicating whether the operation only reads. The host runs such an operation for a caller that may
    /// not change the artifact, and holds it to its word: when the artifact is not the same after it, the operation fails
    /// and says so.
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// Gets a value indicating whether the operation changes several files that belong together, such as the order of
    /// the slides of a deck. The host then runs it on a copy of the artifact, which takes the place of the artifact when
    /// the operation ended: one that fails halfway leaves the artifact as it was. It costs a copy of the artifact.
    /// </summary>
    public bool Staged { get; init; }

    /// <summary>Gets the handler that runs the operation.</summary>
    public required ArtifactOperationHandler Handler { get; init; }

    /// <summary>Gets a message that says why the operation is not valid, or <see langword="null"/> when it is.</summary>
    /// <returns>The reason, in a sentence.</returns>
    public string? Validate()
    {
        if (!ArtifactName.IsValid(Name)) return "has a name that is not 1 to 64 lowercase letters, digits and hyphens";
        if (string.IsNullOrWhiteSpace(Description)) return "has no description";
        if (ArtifactTypeContribution.SchemaProblem(InputSchema) is { } input) return "has an input whose schema " + input;
        if (ArtifactTypeContribution.SchemaProblem(OutputSchema) is { } output) return "has an output whose schema " + output;
        if (ReadOnly && Staged) return "says both that it only reads and that it runs on a copy";
        return Handler is null ? "has no handler" : null;
    }
}

/// <summary>An artifact and the input of an operation, as the handler of the operation receives them.</summary>
/// <param name="Folder">The full path of the folder of the artifact. The handler writes nowhere else, and never <c>artifact.json</c>.</param>
/// <param name="Manifest">The manifest of the artifact.</param>
/// <param name="Input">The input of the operation, as its caller gave it; null for none. The schema of the operation tells callers what to send: the handler checks what it reads.</param>
public sealed record ArtifactOperationContext(string Folder, ArtifactManifest Manifest, JsonElement? Input);

/// <summary>What an operation changed and answers.</summary>
public sealed record ArtifactOperationResult
{
    /// <summary>Gets the result of an operation that changed nothing and answers nothing.</summary>
    public static ArtifactOperationResult None { get; } = new();

    /// <summary>Gets the manifest of the artifact when the operation changed it, which the host writes; null when it is unchanged.</summary>
    public ArtifactManifest? Manifest { get; init; }

    /// <summary>Gets the files the operation wrote or removed, as paths relative to the artifact.</summary>
    public IReadOnlyList<string> Changed { get; init; } = [];

    /// <summary>Gets what the operation answers its caller; null for nothing.</summary>
    public JsonElement? Output { get; init; }
}
