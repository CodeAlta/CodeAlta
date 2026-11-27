using CodeAlta.Catalog;
using CodeAlta.Catalog.Skills;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>Another name a prompt can call a skill by: the command of a type of artifact, such as <c>/page</c>, calls the skill that writes one.</summary>
/// <param name="Name">The name, without its slash.</param>
/// <param name="Skill">The name of the skill it calls.</param>
/// <param name="Title">What it is called for a person.</param>
/// <param name="Description">What it does, in a sentence.</param>
public sealed record PromptSkillAlias(string Name, string Skill, string Title, string Description);

/// <content>The other names a prompt can call a skill by.</content>
public sealed partial class SessionRuntimeService
{
    /// <summary>
    /// Gets or sets what gives the other names of skills for the folder of a project, null for a chat. A host that has
    /// none leaves it null. A skill wins over another name that is spelled as it is, and a name that leads to no skill
    /// a prompt can name is none.
    /// </summary>
    public Func<string?, IReadOnlyList<PromptSkillAlias>>? PromptSkillAliases { get; set; }

    /// <summary>
    /// Lists the other names a prompt of a session can call a skill by, beside the names of the skills themselves
    /// (<see cref="ListPromptSkillsAsync"/>): a send reads them the same way.
    /// </summary>
    /// <param name="project">The project of the session; <see langword="null"/> for a chat.</param>
    /// <param name="spaceId">The space the session records, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The names, each once.</returns>
    /// <exception cref="InvalidDataException">A configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">A configuration file cannot be read.</exception>
    public async Task<IReadOnlyList<PromptSkillAlias>> ListPromptSkillAliasesAsync(ProjectDescriptor? project, string? spaceId, CancellationToken cancellationToken = default)
    {
        var space = await GetSpaceFilterAsync(spaceId, project, cancellationToken).ConfigureAwait(false);
        return AliasesOf(project, (await OfferedPromptSkillsAsync(project, space, cancellationToken).ConfigureAwait(false)).Offered);
    }

    // The other names that lead to a skill a prompt can name: the one place that says which they are, for the send and
    // for the composer.
    private IReadOnlyList<PromptSkillAlias> AliasesOf(ProjectDescriptor? project, IReadOnlyList<SkillDescriptor> offered)
    {
        if (PromptSkillAliases is not { } source) return [];
        IReadOnlyList<PromptSkillAlias> all;
        try
        {
            all = source(project?.ProjectPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            // What cannot be read now gives no other name: the prompt is sent with the skills it names.
            return [];
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. all.Where(alias => SkillPromptMentions.Find("/" + alias.Name) is [var read] && string.Equals(read, alias.Name, StringComparison.Ordinal)
                && !offered.Any(skill => IsNamed(skill, alias.Name)) && offered.Any(skill => string.Equals(skill.Name, alias.Skill, StringComparison.OrdinalIgnoreCase))
                && names.Add(alias.Name)),
        ];
    }

    private static bool IsNamed(SkillDescriptor skill, string name)
        => string.Equals(skill.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(skill.NormalizedName, name, StringComparison.OrdinalIgnoreCase);
}
