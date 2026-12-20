using System.Text;
using System.Text.Json.Serialization;
using CodeAlta.Catalog.Scenes;
using SharpYaml;
using SharpYaml.Serialization;

namespace CodeAlta.Catalog;

[YamlSourceGenerationOptions(DefaultIgnoreCondition = YamlIgnoreCondition.WhenWritingNull)]
[YamlSerializable(typeof(CatalogYamlSerializer.SpaceFrontMatter), TypeInfoPropertyName = "Space")]
internal partial class SpaceYamlContext : YamlSerializerContext
{
}

/// <summary>
/// Serializes and deserializes project and machine metadata.
/// </summary>
public sealed class CatalogYamlSerializer
{
    // The value of `for` in the file of a label given to sessions.
    private const string LabelForSessions = "sessions";

    private sealed class ProjectFrontMatter
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("kind")]
        public string? Kind { get; set; }

        [JsonPropertyName("slug")]
        public string? Slug { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("display_name")]
        public string? DisplayName { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("path")]
        public string? Path { get; set; }

        [JsonPropertyName("repo_url")]
        public string? LegacyRepoUrl { get; set; }

        [JsonPropertyName("default_branch")]
        public string? DefaultBranch { get; set; }

        [JsonPropertyName("tags")]
        public List<string>? Tags { get; set; }

        [JsonPropertyName("archived")]
        public bool? Archived { get; set; }

        [JsonPropertyName("checkout")]
        public CheckoutFrontMatter? Checkout { get; set; }

        // Left out of a file whose project is in no space: such a file stays as it was before spaces.
        [JsonPropertyName("spaces")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Spaces { get; set; }

        // Left out of a file whose project has no label.
        [JsonPropertyName("labels")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Labels { get; set; }

        [JsonPropertyName("sandbox")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Sandbox { get; set; }

        // The folders of skills the user added for the project: in the user's file, never in the repository.
        [JsonPropertyName("skill_folders")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? SkillFolders { get; set; }

        [JsonPropertyName("appearance")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AppearanceFrontMatter? Appearance { get; set; }

        // The entry of a project map a project added by hand was recognized as: <repository id>/<key>.
        [JsonPropertyName("declared_as")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DeclaredAs { get; set; }
    }

    private sealed class LabelFrontMatter
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("kind")]
        public string? Kind { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("icon")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Icon { get; set; }

        [JsonPropertyName("color")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Color { get; set; }

        [JsonPropertyName("order")]
        public int? Order { get; set; }

        [JsonPropertyName("parent")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Parent { get; set; }

        [JsonPropertyName("favorite")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Favorite { get; set; }

        [JsonPropertyName("space")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Space { get; set; }

        // What the label is given to: `sessions`, or nothing for projects.
        [JsonPropertyName("for")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? For { get; set; }
    }

    internal sealed class SpaceFrontMatter
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("kind")]
        public string? Kind { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("icon")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Icon { get; set; }

        [JsonPropertyName("color")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Color { get; set; }

        [JsonPropertyName("order")]
        public int? Order { get; set; }

        // The settings of a space: each is left out of a file that does not set it, which stays as it was.
        [JsonPropertyName("new_sessions")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceNewSessionsFrontMatter? NewSessions { get; set; }

        [JsonPropertyName("identity")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceIdentityFrontMatter? Identity { get; set; }

        [JsonPropertyName("tools")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceToolsFrontMatter? Tools { get; set; }

        [JsonPropertyName("skills")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceSkillsFrontMatter? Skills { get; set; }

        [JsonPropertyName("fleet")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceFleetFrontMatter? Fleet { get; set; }

        [JsonPropertyName("links")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceLinksFrontMatter? Links { get; set; }

        [JsonPropertyName("memory")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceMemoryFrontMatter? Memory { get; set; }

        [JsonPropertyName("attribution")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceAttributionFrontMatter? Attribution { get; set; }

        [JsonPropertyName("appearance")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AppearanceFrontMatter? Appearance { get; set; }
    }

    internal sealed class AppearanceFrontMatter
    {
        [JsonPropertyName("scene")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Scene { get; set; }

        [JsonPropertyName("match_scene_theme")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? MatchSceneTheme { get; set; }

        [JsonPropertyName("theme")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Theme { get; set; }

        [JsonPropertyName("darker")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Darker { get; set; }

        [JsonPropertyName("color_scheme")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ColorScheme { get; set; }

        [JsonPropertyName("timeline_opacity")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TimelineOpacity { get; set; }

        [JsonPropertyName("prompt_opacity")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? PromptOpacity { get; set; }
    }

    internal sealed class SpaceAttributionFrontMatter
    {
        [JsonPropertyName("co_author")]
        public bool? CoAuthor { get; set; }

        [JsonPropertyName("co_author_trailer")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CoAuthorTrailer { get; set; }

        [JsonPropertyName("external_writing")]
        public bool? ExternalWriting { get; set; }

        [JsonPropertyName("external_writing_instruction")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ExternalWritingInstruction { get; set; }
    }

    internal sealed class SpaceMemoryFrontMatter
    {
        [JsonPropertyName("enabled")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Enabled { get; set; }
    }

    internal sealed class SpaceLinksFrontMatter
    {
        [JsonPropertyName("browser")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Browser { get; set; }

        [JsonPropertyName("profile")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Profile { get; set; }
    }

    internal sealed class SpaceFleetFrontMatter
    {
        [JsonPropertyName("server")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Server { get; set; }

        [JsonPropertyName("organization")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Organization { get; set; }
    }

    internal sealed class SpaceNewSessionsFrontMatter
    {
        [JsonPropertyName("agent_prompt")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AgentPrompt { get; set; }

        [JsonPropertyName("tiers")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceTiersFrontMatter? Tiers { get; set; }

        [JsonPropertyName("custom_tiers")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<CodeAltaModelCustomTierDocument>? CustomTiers { get; set; }

        [JsonPropertyName("fallback")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceFallbackFrontMatter? Fallback { get; set; }

        [JsonPropertyName("adaptive")]
        public CodeAltaModelAdaptiveDocument? Adaptive { get; set; }

        [JsonPropertyName("sandbox")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Sandbox { get; set; }
    }

    // The fallback of a space, as [models.fallback] writes it: enabled, the failures it falls back on, and the resume
    // after a limit.
    internal sealed class SpaceFallbackFrontMatter
    {
        [JsonPropertyName("enabled")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Enabled { get; set; }

        [JsonPropertyName("on")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? On { get; set; }

        [JsonPropertyName("resume")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Resume { get; set; }

        [JsonPropertyName("max_resumes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MaxResumes { get; set; }
    }

    internal sealed class SpaceTiersFrontMatter
    {
        [JsonPropertyName("complex")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Complex { get; set; }

        [JsonPropertyName("standard")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Standard { get; set; }

        [JsonPropertyName("quick")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Quick { get; set; }
    }

    internal sealed class SpaceIdentityFrontMatter
    {
        [JsonPropertyName("git")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceGitFrontMatter? Git { get; set; }

        [JsonPropertyName("github")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceGitHubFrontMatter? GitHub { get; set; }

        [JsonPropertyName("jira")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpaceJiraFrontMatter? Jira { get; set; }

        // The profiles of other command line tools, by name, in the order of the file.
        [JsonPropertyName("cli")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, SpaceCliFrontMatter?>? Cli { get; set; }
    }

    internal sealed class SpaceCliFrontMatter
    {
        [JsonPropertyName("env")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string?>? Env { get; set; }

        [JsonPropertyName("check")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Check { get; set; }

        [JsonPropertyName("login")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Login { get; set; }
    }

    internal sealed class SpaceGitFrontMatter
    {
        [JsonPropertyName("name")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; set; }

        [JsonPropertyName("email")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Email { get; set; }

        [JsonPropertyName("ssh_key")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SshKey { get; set; }

        [JsonPropertyName("sign")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Sign { get; set; }

        [JsonPropertyName("signing_key")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SigningKey { get; set; }

        [JsonPropertyName("signoff")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? SignOff { get; set; }
    }

    internal sealed class SpaceGitHubFrontMatter
    {
        [JsonPropertyName("config_dir")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ConfigDir { get; set; }
    }

    internal sealed class SpaceJiraFrontMatter
    {
        [JsonPropertyName("site")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Site { get; set; }

        [JsonPropertyName("email")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Email { get; set; }

        [JsonPropertyName("token_env")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? TokenEnv { get; set; }
    }

    internal sealed class SpaceSkillsFrontMatter
    {
        [JsonPropertyName("folders")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Folders { get; set; }
    }

    internal sealed class SpaceToolsFrontMatter
    {
        [JsonPropertyName("disabled")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Disabled { get; set; }
    }

    private sealed class CheckoutFrontMatter
    {
        [JsonPropertyName("path_template")]
        public string? PathTemplate { get; set; }
    }

    /// <summary>
    /// Deserializes a project descriptor from YAML.
    /// </summary>
    /// <param name="yaml">The YAML text.</param>
    /// <returns>The project descriptor.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="yaml"/> is <see langword="null"/>.</exception>
    public ProjectDescriptor DeserializeProject(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        var descriptor = YamlSerializer.Deserialize<ProjectDescriptor>(yaml) ?? new ProjectDescriptor();
        descriptor.Tags ??= [];
        descriptor.Spaces ??= [];
        descriptor.Labels ??= [];
        return descriptor;
    }

    /// <summary>
    /// Deserializes a machine profile from YAML.
    /// </summary>
    /// <param name="yaml">The YAML text.</param>
    /// <returns>The machine profile.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="yaml"/> is <see langword="null"/>.</exception>
    public MachineProfile DeserializeMachineProfile(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);

        var profile = YamlSerializer.Deserialize<MachineProfile>(yaml) ?? new MachineProfile();
        profile.ProjectOverrides ??= new Dictionary<string, MachineProjectOverride>(StringComparer.OrdinalIgnoreCase);
        return profile;
    }

    /// <summary>
    /// Serializes a project descriptor to YAML.
    /// </summary>
    /// <param name="descriptor">The project descriptor.</param>
    /// <returns>Serialized YAML text.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="descriptor"/> is <see langword="null"/>.</exception>
    public string SerializeProject(ProjectDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return YamlSerializer.Serialize(descriptor);
    }

    /// <summary>
    /// Deserializes a project descriptor from markdown frontmatter.
    /// </summary>
    /// <param name="markdown">The markdown content.</param>
    /// <returns>The project descriptor.</returns>
    public ProjectDescriptor DeserializeProjectMarkdown(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var document = ParseFrontMatter(markdown);
        var frontMatter = YamlSerializer.Deserialize<ProjectFrontMatter>(document.FrontMatter) ?? new ProjectFrontMatter();
        var projectPath = frontMatter.Path ?? frontMatter.LegacyRepoUrl ?? string.Empty;
        var inferredDisplayName = ProjectPathNameFormatter.InferDisplayName(projectPath);
        var displayName = frontMatter.DisplayName ??
            (!string.IsNullOrWhiteSpace(inferredDisplayName) &&
             !ProjectPathNameFormatter.IsValidProjectName(inferredDisplayName)
                ? inferredDisplayName
                : frontMatter.Name ?? inferredDisplayName);

        return new ProjectDescriptor
        {
            Id = frontMatter.Id ?? string.Empty,
            Slug = frontMatter.Slug ?? string.Empty,
            Name = frontMatter.Name ?? ProjectPathNameFormatter.InferName(projectPath),
            DisplayName = displayName,
            Description = frontMatter.Description,
            ProjectPath = projectPath,
            DefaultBranch = frontMatter.DefaultBranch ?? "main",
            Tags = frontMatter.Tags ?? [],
            Spaces = SpaceDescriptor.NormalizeIds(frontMatter.Spaces),
            Labels = LabelDescriptor.NormalizeIds(frontMatter.Labels),
            Archived = frontMatter.Archived ?? false,
            Sandbox = SpaceNewSessions.IsSandboxName(frontMatter.Sandbox?.Trim()) ? frontMatter.Sandbox!.Trim() : null,
            SkillFolders = [.. ProjectDescriptor.NormalizeSkillFolders(frontMatter.SkillFolders ?? [])],
            Appearance = ReadAppearance(frontMatter.Appearance),
            DeclaredAs = string.IsNullOrWhiteSpace(frontMatter.DeclaredAs) ? null : frontMatter.DeclaredAs.Trim(),
            Checkout = new CheckoutRule
            {
                PathTemplate = frontMatter.Checkout?.PathTemplate ?? string.Empty,
            },
            MarkdownBody = document.Body,
        };
    }

    /// <summary>
    /// Serializes a project descriptor to markdown frontmatter.
    /// </summary>
    /// <param name="descriptor">The project descriptor.</param>
    /// <returns>Markdown text.</returns>
    public string SerializeProjectMarkdown(ProjectDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var frontMatter = new ProjectFrontMatter
        {
            Id = descriptor.Id,
            Kind = "project",
            Slug = descriptor.Slug,
            Name = descriptor.Name,
            DisplayName = descriptor.DisplayName,
            Description = descriptor.Description,
            Path = descriptor.ProjectPath,
            DefaultBranch = descriptor.DefaultBranch,
            Tags = descriptor.Tags,
            Archived = descriptor.Archived,
            Checkout = string.IsNullOrWhiteSpace(descriptor.Checkout.PathTemplate)
                ? null
                : new CheckoutFrontMatter { PathTemplate = descriptor.Checkout.PathTemplate },
            Spaces = SpaceDescriptor.NormalizeIds(descriptor.Spaces) is { Count: > 0 } spaces ? spaces : null,
            Labels = LabelDescriptor.NormalizeIds(descriptor.Labels) is { Count: > 0 } labels ? labels : null,
            Sandbox = SpaceNewSessions.IsSandboxName(descriptor.Sandbox?.Trim()) ? descriptor.Sandbox!.Trim() : null,
            SkillFolders = ProjectDescriptor.NormalizeSkillFolders(descriptor.SkillFolders) is { Count: > 0 } skillFolders ? [.. skillFolders] : null,
            Appearance = WriteAppearance(descriptor.Appearance),
            DeclaredAs = string.IsNullOrWhiteSpace(descriptor.DeclaredAs) ? null : descriptor.DeclaredAs.Trim(),
        };

        return SerializeMarkdown(frontMatter, descriptor.MarkdownBody, descriptor.DisplayName);
    }

    /// <summary>
    /// Deserializes a space from the Markdown file that describes it: its front matter, and its body, which
    /// is the description of the space.
    /// </summary>
    /// <param name="markdown">The markdown content.</param>
    /// <returns>The space, not yet validated.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="markdown"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">Thrown when the text has no front matter.</exception>
    public SpaceDescriptor DeserializeSpaceMarkdown(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var document = ParseFrontMatter(markdown);
        var frontMatter = YamlSerializer.Deserialize(document.FrontMatter, SpaceYamlContext.Default.Space) ?? new SpaceFrontMatter();
        var description = document.Body.Trim();
        var settings = ReadSpaceSettings(frontMatter, out var modelTierProblem);
        return new SpaceDescriptor
        {
            Id = frontMatter.Id ?? string.Empty,
            Name = frontMatter.Name?.Trim() ?? string.Empty,
            Icon = string.IsNullOrWhiteSpace(frontMatter.Icon) ? null : frontMatter.Icon.Trim().ToLowerInvariant(),
            Color = string.IsNullOrWhiteSpace(frontMatter.Color) ? null : frontMatter.Color.Trim(),
            Order = frontMatter.Order ?? 0,
            Description = description.Length == 0 ? null : description,
            Settings = settings,
            ModelTierProblem = modelTierProblem,
        };
    }

    // The settings as the file writes them, before any validation: a target of a tier that cannot be read is left out.
    private static SpaceSettings ReadSpaceSettings(SpaceFrontMatter frontMatter, out string? modelTierProblem)
    {
        static IReadOnlyList<ModelTiers.ModelTierTarget> Targets(List<string>? values)
            => [.. (values ?? []).Select(static value => ModelTiers.ModelTierTarget.TryParse(value, out var target, out _) ? target : null).OfType<ModelTiers.ModelTierTarget>()];
        static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        var sessions = frontMatter.NewSessions;
        modelTierProblem = null;
        SpaceModelTiers? tiers = null;
        if (sessions?.Tiers is not null || sessions?.CustomTiers is not null)
        {
            var errors = new List<string>();
            ModelTiers.ModelSettings.ValidateCustomTiers(errors, "new_sessions.custom_tiers", sessions.CustomTiers);
            if (errors.Count != 0) modelTierProblem = string.Join(Environment.NewLine, errors);
            var written = sessions.Tiers;
            var customTiers = ModelTiers.ModelSettings.ReadValidCustomTiers(sessions.CustomTiers);
            tiers = new SpaceModelTiers(Targets(written?.Complex), Targets(written?.Standard), Targets(written?.Quick))
            {
                CustomTiers = customTiers,
                KeepEmpty = sessions.CustomTiers is { Count: 0 } || (modelTierProblem is not null && customTiers.Count == 0),
            };
        }
        // A failure the fallback does not know is left out; without "on", it falls back on both.
        var on = sessions?.Fallback?.On?.Select(static trigger => trigger?.Trim().ToLowerInvariant()).ToArray();
        var fallback = sessions?.Fallback is { } own
            ? new ModelTiers.ModelFallbackSettings(own.Enabled ?? false,
                on is null || on.Contains(ModelTiers.ModelFallbackSettings.QuotaTrigger),
                on is null || on.Contains(ModelTiers.ModelFallbackSettings.UnavailableTrigger))
            {
                Resume = own.Resume ?? false,
                MaxResumes = ModelTiers.ModelFallbackSettings.ClampMaxResumes(own.MaxResumes),
            }
            : null;
        var identity = frontMatter.Identity;
        var git = identity?.Git is { } g
            ? new SpaceGitIdentity(Text(g.Name), Text(g.Email), Text(g.SshKey), SpaceGitIdentity.ParseSign(g.Sign), Text(g.SigningKey), g.SignOff)
            : null;
        return new SpaceSettings(
            sessions is null ? null : new SpaceNewSessions(Text(sessions.AgentPrompt), tiers, fallback, Text(sessions.Sandbox))
            {
                Adaptive = ModelTiers.AdaptiveModelSettings.Read(sessions.Adaptive),
            },
            identity is null ? null : new SpaceIdentity(git,
                identity.GitHub is { } github ? new SpaceGitHubIdentity(Text(github.ConfigDir)) : null,
                identity.Jira is { } jira ? new SpaceJiraIdentity(Text(jira.Site), Text(jira.Email), Text(jira.TokenEnv)) : null,
                identity.Cli is { Count: > 0 } cli
                    ? [.. cli.Select(static entry => new SpaceCliProfile(entry.Key?.Trim() ?? string.Empty,
                        [.. (entry.Value?.Env ?? []).Select(static variable => new KeyValuePair<string, string>(variable.Key?.Trim() ?? string.Empty, variable.Value?.Trim() ?? string.Empty))],
                        Text(entry.Value?.Check), Text(entry.Value?.Login)))]
                    : null),
            frontMatter.Tools is { } tools ? new SpaceTools([.. (tools.Disabled ?? []).Select(static name => name?.Trim() ?? string.Empty)]) : null,
            frontMatter.Skills is { } skills ? new SpaceSkills([.. (skills.Folders ?? []).Select(static folder => folder?.Trim() ?? string.Empty)]) : null,
            frontMatter.Fleet is { } fleet && Text(fleet.Server) is { } server ? new SpaceFleet(server, Text(fleet.Organization)) : null,
            frontMatter.Links is { } links ? new SpaceLinks(Text(links.Browser), Text(links.Profile)) : null,
            frontMatter.Memory is { Enabled: not null } memory ? new SpaceMemory(memory.Enabled) : null)
        {
            Attribution = frontMatter.Attribution is { } attribution
                ? AttributionSettings.FromValues(attribution.CoAuthor, attribution.CoAuthorTrailer, attribution.ExternalWriting, attribution.ExternalWritingInstruction)
                : null,
            Appearance = ReadAppearance(frontMatter.Appearance),
        };
    }

    private static ScopedAppearance? ReadAppearance(AppearanceFrontMatter? fm)
    {
        if (fm is null) return null;
        return new ScopedAppearance(fm.Scene, fm.MatchSceneTheme, fm.Theme, fm.Darker, fm.ColorScheme, fm.TimelineOpacity, fm.PromptOpacity).Sanitized();
    }

    private static AppearanceFrontMatter? WriteAppearance(ScopedAppearance? appearance)
    {
        var sanitized = appearance?.Sanitized();
        if (sanitized is null) return null;
        return new AppearanceFrontMatter
        {
            Scene = sanitized.Scene,
            MatchSceneTheme = sanitized.MatchSceneTheme,
            Theme = sanitized.Theme,
            Darker = sanitized.Darker,
            ColorScheme = sanitized.ColorScheme,
            TimelineOpacity = sanitized.TimelineOpacity,
            PromptOpacity = sanitized.PromptOpacity,
        };
    }

    // What the file writes of the settings: nothing for what is not set.
    private static void WriteSpaceSettings(SpaceFrontMatter frontMatter, SpaceSettings settings)
    {
        static List<string>? Targets(IReadOnlyList<ModelTiers.ModelTierTarget> targets) => targets.Count == 0 ? null : [.. targets.Select(static target => target.Format())];

        if (settings.NewSessions is { IsEmpty: false } sessions)
        {
            frontMatter.NewSessions = new SpaceNewSessionsFrontMatter
            {
                AgentPrompt = sessions.AgentPrompt,
                Tiers = sessions.Tiers is { } tiers && (tiers.Complex.Count != 0 || tiers.Standard.Count != 0 || tiers.Quick.Count != 0)
                    ? new SpaceTiersFrontMatter { Complex = Targets(tiers.Complex), Standard = Targets(tiers.Standard), Quick = Targets(tiers.Quick) }
                    : null,
                CustomTiers = sessions.Tiers?.ToTierSettings().CustomTiersToDocument()
                    ?? (sessions.Tiers?.KeepEmpty == true ? [] : null),
                // Written whole, "enabled: false" included: a fallback in the file is the space's own.
                Fallback = sessions.Fallback is { } fallback
                    ? new SpaceFallbackFrontMatter
                    {
                        Enabled = fallback.Enabled,
                        On = fallback.OnQuota && fallback.OnUnavailable ? null : [.. fallback.Triggers()],
                        Resume = fallback.Resume ? true : null,
                        MaxResumes = fallback.MaxResumes == ModelTiers.ModelFallbackSettings.DefaultMaxResumes ? null : fallback.MaxResumes,
                    }
                    : null,
                Adaptive = sessions.Adaptive?.ToDocument(),
                Sandbox = sessions.Sandbox,
            };
        }

        if (settings.Identity is { IsEmpty: false } identity)
        {
            frontMatter.Identity = new SpaceIdentityFrontMatter
            {
                Git = identity.Git is { IsEmpty: false } git
                    ? new SpaceGitFrontMatter
                    {
                        Name = git.Name, Email = git.Email, SshKey = git.SshKey, Sign = SpaceGitIdentity.FormatSign(git.Sign),
                        SigningKey = git.SigningKey, SignOff = git.SignOff,
                    }
                    : null,
                GitHub = identity.GitHub is { IsEmpty: false } github ? new SpaceGitHubFrontMatter { ConfigDir = github.ConfigDir } : null,
                Jira = identity.Jira is { IsEmpty: false } jira ? new SpaceJiraFrontMatter { Site = jira.Site, Email = jira.Email, TokenEnv = jira.TokenEnv } : null,
                Cli = identity.Cli is { Count: > 0 } cli
                    ? cli.ToDictionary(static profile => profile.Name, static profile => (SpaceCliFrontMatter?)new SpaceCliFrontMatter
                    {
                        Env = profile.Environment.ToDictionary(static variable => variable.Key, static variable => (string?)variable.Value, StringComparer.Ordinal),
                        Check = profile.Check,
                        Login = profile.Login,
                    }, StringComparer.Ordinal)
                    : null,
            };
        }

        if (settings.Tools is { IsEmpty: false } tools)
        {
            frontMatter.Tools = new SpaceToolsFrontMatter { Disabled = [.. tools.Disabled] };
        }

        if (settings.Skills is { IsEmpty: false } skills)
        {
            frontMatter.Skills = new SpaceSkillsFrontMatter { Folders = [.. skills.Folders] };
        }

        if (settings.Fleet is { IsEmpty: false } fleet)
        {
            frontMatter.Fleet = new SpaceFleetFrontMatter { Server = fleet.Server, Organization = fleet.Organization };
        }

        if (settings.Links is { IsEmpty: false } links)
        {
            frontMatter.Links = new SpaceLinksFrontMatter { Browser = links.Browser, Profile = links.Profile };
        }

        if (settings.Memory is { IsEmpty: false } memory)
        {
            frontMatter.Memory = new SpaceMemoryFrontMatter { Enabled = memory.Enabled };
        }

        if (settings.Attribution is { } attribution)
        {
            frontMatter.Attribution = new SpaceAttributionFrontMatter
            {
                CoAuthor = attribution.CoAuthor,
                CoAuthorTrailer = attribution.CoAuthorTrailer == AttributionSettings.DefaultCoAuthorTrailer ? null : attribution.CoAuthorTrailer,
                ExternalWriting = attribution.ExternalWriting,
                ExternalWritingInstruction = attribution.ExternalWritingInstruction == AttributionSettings.DefaultExternalWritingInstruction ? null : attribution.ExternalWritingInstruction,
            };
        }

        if (WriteAppearance(settings.Appearance) is { } appearance)
        {
            frontMatter.Appearance = appearance;
        }
    }

    /// <summary>
    /// Serializes a space to the Markdown file that describes it.
    /// </summary>
    /// <param name="descriptor">The space.</param>
    /// <returns>Markdown text.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="descriptor"/> is <see langword="null"/>.</exception>
    public string SerializeSpaceMarkdown(SpaceDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var frontMatter = new SpaceFrontMatter
        {
            Id = descriptor.Id,
            Kind = "space",
            Name = descriptor.Name,
            Icon = descriptor.Icon,
            Color = descriptor.Color,
            Order = descriptor.Order,
        };
        WriteSpaceSettings(frontMatter, descriptor.Settings);
        var yaml = YamlSerializer.Serialize(frontMatter, SpaceYamlContext.Default.Space).Trim();
        var description = descriptor.Description?.Trim();
        return string.IsNullOrEmpty(description) ? $"---\n{yaml}\n---\n" : $"---\n{yaml}\n---\n\n{description}\n";
    }

    /// <summary>
    /// Deserializes a label from the Markdown file that describes it: its front matter, and its body, which is the
    /// description of the label.
    /// </summary>
    /// <param name="markdown">The markdown content.</param>
    /// <returns>The label, not yet validated.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="markdown"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">Thrown when the text has no front matter.</exception>
    public LabelDescriptor DeserializeLabelMarkdown(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var document = ParseFrontMatter(markdown);
        var frontMatter = YamlSerializer.Deserialize<LabelFrontMatter>(document.FrontMatter) ?? new LabelFrontMatter();
        var description = document.Body.Trim();
        static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return new LabelDescriptor
        {
            Id = frontMatter.Id ?? string.Empty,
            Name = frontMatter.Name?.Trim() ?? string.Empty,
            Icon = Text(frontMatter.Icon)?.ToLowerInvariant(),
            Color = Text(frontMatter.Color),
            Order = frontMatter.Order ?? 0,
            Parent = Text(frontMatter.Parent),
            Favorite = frontMatter.Favorite ?? false,
            Space = Text(frontMatter.Space),
            Target = string.Equals(Text(frontMatter.For), LabelForSessions, StringComparison.OrdinalIgnoreCase) ? LabelTarget.Sessions : LabelTarget.Projects,
            Description = description.Length == 0 ? null : description,
        };
    }

    /// <summary>Serializes a label to the Markdown file that describes it.</summary>
    /// <param name="descriptor">The label.</param>
    /// <returns>Markdown text.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="descriptor"/> is <see langword="null"/>.</exception>
    public string SerializeLabelMarkdown(LabelDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var frontMatter = new LabelFrontMatter
        {
            Id = descriptor.Id,
            Kind = "label",
            Name = descriptor.Name,
            Icon = descriptor.Icon,
            Color = descriptor.Color,
            Order = descriptor.Order,
            Parent = descriptor.Parent,
            Favorite = descriptor.Favorite ? true : null,
            // A sub-label is in the space of its top-level label, and for the same things: its own file names neither.
            Space = descriptor.Parent is null ? descriptor.Space : null,
            For = descriptor.Parent is null && descriptor.IsForSessions ? LabelForSessions : null,
        };
        var yaml = YamlSerializer.Serialize(frontMatter).Trim();
        var description = descriptor.Description?.Trim();
        return string.IsNullOrEmpty(description) ? $"---\n{yaml}\n---\n" : $"---\n{yaml}\n---\n\n{description}\n";
    }

    private static (string FrontMatter, string Body) ParseFrontMatter(string markdown)
    {
        using var reader = new StringReader(markdown.Replace("\r\n", "\n", StringComparison.Ordinal));
        if (!string.Equals(reader.ReadLine(), "---", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Markdown metadata must start with YAML frontmatter.");
        }

        var frontMatter = new StringBuilder();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.Equals(line, "---", StringComparison.Ordinal))
            {
                var body = reader.ReadToEnd();
                return (frontMatter.ToString(), body.TrimStart('\n'));
            }

            frontMatter.AppendLine(line);
        }

        throw new InvalidDataException("Markdown metadata frontmatter was not closed.");
    }

    private static string SerializeMarkdown<T>(T frontMatter, string? body, string? title)
    {
        var yaml = YamlSerializer.Serialize(frontMatter).Trim();
        var markdownBody = string.IsNullOrWhiteSpace(body)
            ? $"# {title}"
            : body!.Trim();

        return $"---\n{yaml}\n---\n\n{markdownBody}\n";
    }

}
