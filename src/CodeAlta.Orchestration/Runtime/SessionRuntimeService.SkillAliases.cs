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
    /// Gets or sets what gives the other names of skills for the folder of a project (null for a chat) and the id of
    /// the space of the session (null for none): a plugin brings its names to the spaces it is assigned to. A host
    /// that has none leaves it null. A skill wins over another name that is spelled as it is, and a name that leads
    /// to no skill a prompt can name is none.
    /// </summary>
    public Func<string?, string?, IReadOnlyList<PromptSkillAlias>>? PromptSkillAliases { get; set; }

    /// <summary>
    /// Gives the other names a prompt of a session can call a skill by, beside the names of the skills that were listed
    /// for it (<see cref="ListPromptSkillsAsync"/>): a send reads them the same way, from the same list.
    /// </summary>
    /// <param name="project">The project of the session; <see langword="null"/> for a chat.</param>
    /// <param name="offered">The skills a prompt of that session can name, as they were listed.</param>
    /// <returns>The names, each once: none is the name of one of those skills, and each leads to one of them.</returns>
    public IReadOnlyList<PromptSkillAlias> PromptSkillAliasesOf(ProjectDescriptor? project, IReadOnlyList<SkillDescriptor> offered)
        => PromptSkillAliasesOf(project, offered, spaceId: null);

    /// <summary>Gives the other names a prompt of a session of a space can call a skill by (<see cref="PromptSkillAliasesOf(ProjectDescriptor?, IReadOnlyList{SkillDescriptor})"/>).</summary>
    /// <param name="project">The project of the session; <see langword="null"/> for a chat.</param>
    /// <param name="offered">The skills a prompt of that session can name, as they were listed for that space.</param>
    /// <param name="spaceId">The id of the space of the session; <see langword="null"/> for none.</param>
    /// <returns>The names, each once: none is the name of one of those skills, and each leads to one of them.</returns>
    public IReadOnlyList<PromptSkillAlias> PromptSkillAliasesOf(ProjectDescriptor? project, IReadOnlyList<SkillDescriptor> offered, string? spaceId)
    {
        ArgumentNullException.ThrowIfNull(offered);
        return AliasesOf(project, offered, spaceId);
    }

    // The other names that lead to a skill a prompt can name: the one place that says which they are, for the send and
    // for the composer.
    private IReadOnlyList<PromptSkillAlias> AliasesOf(ProjectDescriptor? project, IReadOnlyList<SkillDescriptor> offered, string? spaceId)
    {
        if (PromptSkillAliases is not { } source) return [];
        IReadOnlyList<PromptSkillAlias> all;
        try
        {
            all = source(project?.ProjectPath, spaceId);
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
