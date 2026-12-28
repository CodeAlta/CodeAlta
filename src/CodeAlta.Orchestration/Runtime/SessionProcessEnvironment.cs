using System.Collections.Immutable;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Secrets;
using CodeAlta.Sandbox;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>
/// The variables that tell the programs a session starts (its shell commands, its background jobs, the CLI of its
/// provider) that they run under an agent of CodeAlta, and which session and model: for scripts and tools that behave
/// differently under an agent, in every application of CodeAlta.
/// </summary>
public static class SessionProcessEnvironment
{
    /// <summary>The variable that holds the identifier of the session.</summary>
    public const string SessionIdVariable = "CODEALTA_SESSION_ID";

    /// <summary>The variable that holds the model of the session, as a model reference <c>provider:model@reasoning</c>.</summary>
    public const string ModelVariable = "CODEALTA_MODEL";

    /// <summary>The variable, shared by coding agents, that names the agent a program runs under.</summary>
    public const string AgentVariable = "AI_AGENT";

    /// <summary>The value of <see cref="AgentVariable"/>.</summary>
    public const string AgentName = "codealta";

    // Names are compared as the system compares them: on Windows, PATH and Path are one variable.
    internal static StringComparer NameComparer { get; } = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Gets the variables of a session that set none (<see cref="SessionRuntimeService.SetSessionVariable"/>).</summary>
    internal static ImmutableSortedDictionary<string, string> NoVariables { get; } = ImmutableSortedDictionary.Create<string, string>(NameComparer);

    /// <summary>Tells what is wrong with a variable a session sets for itself.</summary>
    /// <param name="name">The name of the variable.</param>
    /// <param name="value">Its value, as written: text, with <c>${env:NAME}</c> for a variable of the application.</param>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    public static string? VariableProblem(string? name, string? value)
        => VariableProblem(name, value, secretVariables: null);

    /// <summary>Tells what is wrong with a variable a session sets for itself, refusing references to variables known to carry secrets.</summary>
    /// <param name="name">The name of the variable.</param>
    /// <param name="value">Its value, as written: text, with <c>${env:NAME}</c> for a variable of the application.</param>
    /// <param name="secretVariables">Names of variables of the session's identity assigned from secrets; <see langword="null"/> for none.</param>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    public static string? VariableProblem(string? name, string? value, IReadOnlyCollection<string>? secretVariables)
    {
        if (name is null || !SpaceJiraIdentity.IsVariableName(name))
            return $"'{name}' is not the name of a variable: letters, digits and _.";
        if (IsCodeAltaManaged(name)) return $"{name} is given by CodeAlta.";
        // The user names the secrets a session gets, in its project or its space: a session does not take one by itself, and
        // one it would write here stays in its conversation.
        if (IsSecretVariableName(name))
            return $"{name} may hold a secret: a session cannot set a secret; the user sets it in the environment of the project (Settings > Secrets and environment).";
        if (value is not null)
        {
            for (var start = value.IndexOf("${", StringComparison.Ordinal); start >= 0; start = value.IndexOf("${", start + 2, StringComparison.Ordinal))
            {
                if (!SecretReferences.TryReadAt(value, start, out var reference, out _))
                    return $"The value of {name}: ${{...}} is only ${{env:NAME}}, a variable of the session's environment.";
                if (reference.Kind != SecretReferenceKind.Environment)
                    return $"A session gives {name} text and ${{env:NAME}} only, and never a secret: the user sets a secret in the environment of the project (Settings > Secrets and environment).";
                if (IsSecretVariableName(reference.Name) || (secretVariables is not null && secretVariables.Contains(reference.Name, StringComparer.OrdinalIgnoreCase)))
                    return $"The value of {name} cannot read {reference.Name}, which may hold a secret: the user sets a secret in the environment of the project (Settings > Secrets and environment).";
                if (IsCodeAltaManaged(reference.Name))
                    return $"The value of {name} cannot read {reference.Name}, which is given by CodeAlta.";
            }
        }

        return SpaceCliProfile.VariableProblem(name, value);
    }

    private static bool IsSecretVariableName(string name)
        => SpaceCliProfile.IsSecretName(name) || SandboxPolicyBuilder.IsSecretName(name);

    private static bool IsCodeAltaManaged(string name)
        => name.StartsWith("CODEALTA_", StringComparison.OrdinalIgnoreCase) || NameComparer.Equals(name, AgentVariable);

    /// <summary>Gives the value of a variable a session sets for itself, as a shell does: with what it names as it is now.</summary>
    /// <param name="value">The value, as written, without problem (<see cref="VariableProblem"/>).</param>
    /// <param name="environment">The environment of the session, over the one of the application.</param>
    /// <param name="missing">The first variable it names that is not set, or <see langword="null"/>.</param>
    /// <returns>The value, or <see langword="null"/> when a variable it names is not set.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static string? ResolveValue(string value, AgentProcessEnvironment environment, out string? missing)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return SpaceCliProfile.Resolve(value,
            name => environment.Variables.FirstOrDefault(variable => NameComparer.Equals(variable.Key, name)).Value ?? Environment.GetEnvironmentVariable(name),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), OperatingSystem.IsWindows(), out missing);
    }

    // Lays the variables a session set for itself over its environment, whose other variables and revision are kept.
    internal static AgentProcessEnvironment WithVariables(AgentProcessEnvironment environment, ImmutableSortedDictionary<string, string> variables)
        => variables.IsEmpty ? environment
            : new AgentProcessEnvironment([.. environment.Variables.Where(variable => !variables.ContainsKey(variable.Key)), .. variables]) { Revision = environment.Revision };

    /// <summary>Adds the variables of a session to the environment its processes start with.</summary>
    /// <param name="environment">The environment of the session (the identity of its space), whose other variables and revision are kept.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="providerKey">The key of its provider.</param>
    /// <param name="model">Its model, or <see langword="null"/> when it names none.</param>
    /// <param name="reasoningEffort">Its reasoning effort, or <see langword="null"/>.</param>
    /// <returns>The environment with the variables of the session.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="environment"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> or <paramref name="providerKey"/> is blank.</exception>
    public static AgentProcessEnvironment WithMarkers(AgentProcessEnvironment environment, string sessionId, string providerKey, string? model,
        AgentReasoningEffort? reasoningEffort)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        return new AgentProcessEnvironment([
            .. environment.Variables,
            new(SessionIdVariable, sessionId),
            new(ModelVariable, FormatModel(providerKey, model, reasoningEffort)),
            new(AgentVariable, AgentName),
        ]) { Revision = environment.Revision };
    }

    /// <summary>Writes the model of a session as a model reference: <c>provider</c>, <c>provider:model</c> or <c>provider:model@reasoning</c>.</summary>
    /// <param name="providerKey">The key of the provider.</param>
    /// <param name="model">The model, or <see langword="null"/>.</param>
    /// <param name="reasoningEffort">The reasoning effort, or <see langword="null"/>.</param>
    /// <returns>The reference.</returns>
    /// <exception cref="ArgumentException"><paramref name="providerKey"/> is blank.</exception>
    public static string FormatModel(string providerKey, string? model, AgentReasoningEffort? reasoningEffort)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        var reference = string.IsNullOrWhiteSpace(model) ? providerKey.Trim() : providerKey.Trim() + ":" + model.Trim();
        return reasoningEffort is { } effort ? reference + "@" + CodeAltaConfigStore.FormatReasoningEffort(effort) : reference;
    }
}
