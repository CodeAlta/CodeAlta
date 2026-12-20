using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace CodeAlta.Catalog.Scenes;

/// <summary>The ownership scope from which a session scene is discovered.</summary>
public enum SceneScope
{
    /// <summary>Bundled with CodeAlta Desktop (<c>content/scenes/&lt;id&gt;/</c>).</summary>
    BuiltIn,

    /// <summary>User-wide global scene (<c>~/.alta/scenes/&lt;id&gt;/</c>).</summary>
    Global,

    /// <summary>Space-specific scene (<c>~/.alta/spaces/&lt;space-id&gt;/scenes/&lt;id&gt;/</c>).</summary>
    Space,

    /// <summary>Project-local or inherited monorepo scene (<c>&lt;project&gt;/.alta/scenes/&lt;id&gt;/</c>).</summary>
    Project,

    /// <summary>Scene bundled inside an enabled skill (<c>&lt;skillRoot&gt;/scenes/&lt;id&gt;/</c>).</summary>
    Skill,
}

/// <summary>
/// A canonical, scope-qualified reference to a session scene:
/// <c>builtin:&lt;id&gt;</c>, <c>global:&lt;id&gt;</c>, <c>space:&lt;space-id&gt;/&lt;id&gt;</c>,
/// <c>project:&lt;id&gt;</c>, <c>project:&lt;project-id&gt;/&lt;id&gt;</c>, or <c>skill:&lt;skill-name&gt;/&lt;id&gt;</c>.
/// </summary>
/// <param name="Scope">The scope of the scene, or <see langword="null"/> for an unqualified bare id (CLI convenience only).</param>
/// <param name="Owner">Space id, optional project id, or skill name when scoped to one; otherwise <see langword="null"/>.</param>
/// <param name="Id">The scene folder identifier (lowercase ASCII slug).</param>
public sealed record SceneRef(SceneScope? Scope, string? Owner, string Id)
{
    /// <summary>Maximum character length of a scene identifier.</summary>
    public const int MaximumIdLength = 64;

    /// <summary>Maximum character length of a scope owner segment (space id, project id, or skill name).</summary>
    public const int MaximumOwnerLength = 128;

    private static readonly FrozenSet<string> ReservedWindowsNames = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9");

    /// <summary>Gets whether this reference specifies an explicit scope.</summary>
    public bool IsQualified => Scope.HasValue;

    /// <summary>Gets the canonical serialized form of this reference.</summary>
    public string Canonical => Scope switch
    {
        SceneScope.BuiltIn => $"builtin:{Id}",
        SceneScope.Global => $"global:{Id}",
        SceneScope.Space => $"space:{Owner}/{Id}",
        SceneScope.Project => string.IsNullOrEmpty(Owner) ? $"project:{Id}" : $"project:{Owner}/{Id}",
        SceneScope.Skill => $"skill:{Owner}/{Id}",
        _ => Id,
    };

    /// <inheritdoc />
    public override string ToString() => Canonical;

    /// <summary>Creates a canonical built-in scene reference.</summary>
    public static SceneRef BuiltIn(string id) => new(SceneScope.BuiltIn, null, RequireValidId(id));

    /// <summary>Creates a canonical global scene reference.</summary>
    public static SceneRef Global(string id) => new(SceneScope.Global, null, RequireValidId(id));

    /// <summary>Creates a canonical space scene reference.</summary>
    public static SceneRef Space(string spaceId, string id)
        => new(SceneScope.Space, RequireValidOwner(spaceId, nameof(spaceId)), RequireValidId(id));

    /// <summary>Creates a canonical project scene reference (optionally qualified with the owning project id).</summary>
    public static SceneRef Project(string id, string? projectId = null)
        => new(SceneScope.Project, projectId is null ? null : RequireValidOwner(projectId, nameof(projectId)), RequireValidId(id));

    /// <summary>Creates a canonical skill-bundled scene reference.</summary>
    public static SceneRef Skill(string skillName, string id)
        => new(SceneScope.Skill, RequireValidOwner(skillName, nameof(skillName)), RequireValidId(id));

    /// <summary>Attempts to parse a qualified scene reference or an unqualified scene id.</summary>
    /// <param name="text">The reference text.</param>
    /// <param name="result">The parsed reference when valid.</param>
    /// <returns><see langword="true"/> when <paramref name="text"/> is valid.</returns>
    public static bool TryParse(string? text, [NotNullWhen(true)] out SceneRef? result)
        => TryParse(text, allowUnqualified: false, out result);

    /// <summary>Attempts to parse a qualified scene reference, optionally allowing a bare scene id.</summary>
    /// <param name="text">The reference text.</param>
    /// <param name="allowUnqualified">Whether a bare <c>&lt;id&gt;</c> without a scope prefix is accepted.</param>
    /// <param name="result">The parsed reference when valid.</param>
    /// <returns><see langword="true"/> when <paramref name="text"/> is valid.</returns>
    public static bool TryParse(string? text, bool allowUnqualified, [NotNullWhen(true)] out SceneRef? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        var colon = trimmed.IndexOf(':');
        if (colon < 0)
        {
            if (!allowUnqualified) return false;
            var bare = trimmed.ToLowerInvariant();
            if (!IsValidId(bare)) return false;
            result = new SceneRef(null, null, bare);
            return true;
        }

        var prefix = trimmed[..colon].ToLowerInvariant();
        var rest = trimmed[(colon + 1)..];
        if (string.IsNullOrEmpty(rest)) return false;

        switch (prefix)
        {
            case "builtin":
            {
                var id = rest.ToLowerInvariant();
                if (!IsValidId(id)) return false;
                result = new SceneRef(SceneScope.BuiltIn, null, id);
                return true;
            }
            case "global":
            {
                var id = rest.ToLowerInvariant();
                if (!IsValidId(id)) return false;
                result = new SceneRef(SceneScope.Global, null, id);
                return true;
            }
            case "space":
            {
                var slash = rest.IndexOf('/');
                if (slash <= 0 || slash != rest.LastIndexOf('/') || slash == rest.Length - 1) return false;
                var owner = rest[..slash].ToLowerInvariant();
                var id = rest[(slash + 1)..].ToLowerInvariant();
                if (!SpaceDescriptor.IsValidId(owner) || !IsValidId(id)) return false;
                result = new SceneRef(SceneScope.Space, owner, id);
                return true;
            }
            case "project":
            {
                var slash = rest.IndexOf('/');
                if (slash < 0)
                {
                    var id = rest.ToLowerInvariant();
                    if (!IsValidId(id)) return false;
                    result = new SceneRef(SceneScope.Project, null, id);
                    return true;
                }

                if (slash == 0 || slash != rest.LastIndexOf('/') || slash == rest.Length - 1) return false;
                var owner = rest[..slash];
                var idWithOwner = rest[(slash + 1)..].ToLowerInvariant();
                if (!IsValidOwner(owner) || !IsValidId(idWithOwner)) return false;
                result = new SceneRef(SceneScope.Project, owner, idWithOwner);
                return true;
            }
            case "skill":
            {
                var slash = rest.IndexOf('/');
                if (slash <= 0 || slash != rest.LastIndexOf('/') || slash == rest.Length - 1) return false;
                var owner = rest[..slash];
                var id = rest[(slash + 1)..].ToLowerInvariant();
                if (!IsValidOwner(owner) || !IsValidId(id)) return false;
                result = new SceneRef(SceneScope.Skill, owner, id);
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>Returns a diagnostic message if <paramref name="id"/> is not a valid portable scene identifier, else <see langword="null"/>.</summary>
    public static string? IdProblem(string? id)
    {
        const string rule = "A scene id must be 1 to 64 lowercase ASCII letters, digits, dots, hyphens, or underscores starting with a letter or digit.";
        if (string.IsNullOrEmpty(id) || id.Length > MaximumIdLength || !char.IsAsciiLetterLower(id[0]) && !char.IsAsciiDigit(id[0]))
            return rule;
        if (string.Equals(id, ScopedAppearance.SceneNone, StringComparison.Ordinal))
            return $"'{ScopedAppearance.SceneNone}' is reserved and cannot be used as a scene id.";
        foreach (var ch in id)
        {
            if (!char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch is not ('.' or '-' or '_'))
                return rule;
        }

        if (id.EndsWith('.') || id.Contains("..", StringComparison.Ordinal))
            return "A scene id cannot end with a dot or contain '..'.";

        var device = id.Split('.')[0];
        return ReservedWindowsNames.Contains(device) ? "This scene id is reserved on Windows." : null;
    }

    /// <summary>Gets whether <paramref name="id"/> is a valid portable scene identifier.</summary>
    public static bool IsValidId([NotNullWhen(true)] string? id) => IdProblem(id) is null;

    /// <summary>Gets whether <paramref name="owner"/> is a valid owner segment (space id, project id, or skill name).</summary>
    public static bool IsValidOwner([NotNullWhen(true)] string? owner)
    {
        if (string.IsNullOrEmpty(owner) || owner.Length > MaximumOwnerLength) return false;
        if (!char.IsAsciiLetterOrDigit(owner[0])) return false;
        foreach (var ch in owner)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.')) return false;
        }

        return !owner.Contains("..", StringComparison.Ordinal);
    }

    /// <summary>Returns the canonical lowercase scope wire name.</summary>
    public static string ScopeName(SceneScope scope) => scope switch
    {
        SceneScope.BuiltIn => "builtin",
        SceneScope.Global => "global",
        SceneScope.Space => "space",
        SceneScope.Project => "project",
        SceneScope.Skill => "skill",
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown scene scope."),
    };

    /// <summary>Attempts to parse a scope wire name.</summary>
    public static bool TryParseScope(string? value, out SceneScope scope)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "builtin": scope = SceneScope.BuiltIn; return true;
            case "global": scope = SceneScope.Global; return true;
            case "space": scope = SceneScope.Space; return true;
            case "project": scope = SceneScope.Project; return true;
            case "skill": scope = SceneScope.Skill; return true;
            default: scope = default; return false;
        }
    }

    private static string RequireValidId(string id)
    {
        var normalized = id?.Trim().ToLowerInvariant() ?? string.Empty;
        if (IdProblem(normalized) is { } problem) throw new ArgumentException(problem, nameof(id));
        return normalized;
    }

    private static string RequireValidOwner(string owner, string paramName)
    {
        var trimmed = owner?.Trim() ?? string.Empty;
        if (!IsValidOwner(trimmed)) throw new ArgumentException($"'{owner}' is not a valid scene scope owner.", paramName);
        return trimmed;
    }
}
