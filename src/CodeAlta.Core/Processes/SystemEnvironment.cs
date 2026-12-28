using System.Collections;
using System.Collections.Frozen;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace CodeAlta.Core.Processes;

/// <summary>How a reload of the environment variables of the system ended.</summary>
public enum SystemEnvironmentReloadStatus
{
    /// <summary>The variables were read and applied; nothing may have changed.</summary>
    Reloaded,

    /// <summary>The variables cannot be read on this system.</summary>
    NotSupported,

    /// <summary>The variables could not be read: the environment is as it was.</summary>
    ReadFailed,
}

/// <summary>What a reload changed: names only, since a value can be a secret.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Updated">The names of the variables that were added or got another value, sorted.</param>
/// <param name="Removed">The names of the variables that were removed, sorted.</param>
public sealed record SystemEnvironmentReload(SystemEnvironmentReloadStatus Status, IReadOnlyList<string> Updated, IReadOnlyList<string> Removed)
{
    /// <summary>Gets whether a variable was added, changed or removed.</summary>
    public bool HasChanges => Updated.Count > 0 || Removed.Count > 0;
}

/// <summary>A variable as the system keeps it.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Value">Its value as written, its references to other variables not expanded.</param>
/// <param name="Expands">Whether its value refers to other variables (<c>%NAME%</c>).</param>
internal readonly record struct StoredVariable(string Name, string Value, bool Expands = false);

/// <summary>The variables the system keeps for the computer and for the user.</summary>
/// <param name="Machine">Those of the computer.</param>
/// <param name="User">Those of the user, which win but for <c>Path</c>, where they follow those of the computer.</param>
internal sealed record StoredEnvironment(IReadOnlyList<StoredVariable> Machine, IReadOnlyList<StoredVariable> User);

/// <summary>
/// The environment variables the system keeps (on Windows, those of the computer and of the user in the registry), laid
/// over those this process was started with. A process reads its environment once, when it starts: what an installer
/// changed since is only in the system.
/// </summary>
/// <remarks>
/// A saved value wins. A variable that is no longer saved is removed only while the process has the value the system gave
/// it, and one the system never had stays: it came from what started the process. <c>Path</c> follows the same rules, one
/// folder at a time. An instance keeps what the system gave when it was created, then at each reload: create it when the
/// application starts.
/// </remarks>
public sealed class SystemEnvironment
{
    private const string PathVariable = "Path";

    // What Windows gives a process at sign-in, from the account rather than from the registry, where the variables of the
    // computer name its own account (USERNAME=SYSTEM).
    private static readonly FrozenSet<string> SignInVariables = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "USERNAME", "USERDOMAIN", "USERDOMAIN_ROAMINGPROFILE", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "HOMESHARE",
        "APPDATA", "LOCALAPPDATA", "LOGONSERVER", "COMPUTERNAME", "SESSIONNAME", "CLIENTNAME");

    private readonly Lock _gate = new();
    private readonly FrozenSet<string> _pinned;
    private readonly Func<StoredEnvironment?>? _read;
    private readonly Func<Dictionary<string, string>> _readProcess;
    private readonly Action<string, string?> _set;
    // What the system gave last, its references expanded.
    private IReadOnlyDictionary<string, string> _known = new Dictionary<string, string>();

    /// <summary>Reads what the system gives now, to know later what was removed from it.</summary>
    /// <param name="pinned">The variables this process chose for itself, which a reload never changes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="pinned"/> is null.</exception>
    public SystemEnvironment(IEnumerable<string> pinned)
        : this(pinned, OperatingSystem.IsWindows() ? ReadRegistry : null, GetProcessVariables, Environment.SetEnvironmentVariable)
    {
    }

    internal SystemEnvironment(IEnumerable<string> pinned, Func<StoredEnvironment?>? read, Func<Dictionary<string, string>> readProcess, Action<string, string?> set)
    {
        ArgumentNullException.ThrowIfNull(pinned);
        _pinned = pinned.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        (_read, _readProcess, _set) = (read, readProcess, set);
        if (read?.Invoke() is { } stored) _known = Merge(readProcess(), _known, stored, _pinned).Stored;
    }

    /// <summary>Gets whether the variables of the system can be read again here.</summary>
    public bool IsSupported => _read is not null;

    /// <summary>Gets the variables of this process with those the system has now laid over them, without changing the process.</summary>
    /// <returns>The variables; those of the process alone where the system cannot be read.</returns>
    public Dictionary<string, string> GetCurrentVariables()
    {
        if (_read is null) return _readProcess();
        lock (_gate)
        {
            var process = _readProcess();
            return _read() is { } stored ? Merge(process, _known, stored, _pinned).Variables : process;
        }
    }

    /// <summary>Applies the variables the system has now to this process: the programs it starts afterwards inherit them.</summary>
    /// <param name="adjust">
    /// Sets what this process decides itself in the variables before they are applied, such as its proxy; null for nothing.
    /// </param>
    /// <returns>What changed.</returns>
    public SystemEnvironmentReload Reload(Action<IDictionary<string, string>>? adjust)
    {
        if (_read is null) return new(SystemEnvironmentReloadStatus.NotSupported, [], []);
        lock (_gate)
        {
            if (_read() is not { } stored) return new(SystemEnvironmentReloadStatus.ReadFailed, [], []);
            var process = _readProcess();
            var (variables, known) = Merge(process, _known, stored, _pinned);
            adjust?.Invoke(variables);
            var updated = new List<string>();
            var removed = new List<string>();
            var nextKnown = new Dictionary<string, string>(_known, StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var (name, value) in variables)
                {
                    if (_pinned.Contains(name) || (process.TryGetValue(name, out var current) && current == value))
                    {
                        if (known.TryGetValue(name, out var knownValue)) nextKnown[name] = knownValue;
                        else nextKnown.Remove(name);
                        continue;
                    }

                    _set(name, value);
                    updated.Add(name);
                    if (known.TryGetValue(name, out var appliedKnown)) nextKnown[name] = appliedKnown;
                    else nextKnown.Remove(name);
                }

                foreach (var name in process.Keys.Where(name => !variables.ContainsKey(name)).ToList())
                {
                    _set(name, null);
                    removed.Add(name);
                    nextKnown.Remove(name);
                }

                _known = known;
            }
            catch
            {
                // Keep ownership aligned with the updates and removals that already mutated the process environment.
                _known = nextKnown;
                throw;
            }

            updated.Sort(StringComparer.OrdinalIgnoreCase);
            removed.Sort(StringComparer.OrdinalIgnoreCase);
            return new(SystemEnvironmentReloadStatus.Reloaded, updated, removed);
        }
    }

    /// <summary>Lays what the system has now over the variables of a process.</summary>
    /// <param name="process">The variables of the process.</param>
    /// <param name="known">What the system gave before, expanded.</param>
    /// <param name="stored">What the system has now.</param>
    /// <param name="pinned">The variables whose value the process keeps when it has one.</param>
    /// <returns>The variables the process should have, and what the system gives now, expanded.</returns>
    internal static (Dictionary<string, string> Variables, Dictionary<string, string> Stored) Merge(IReadOnlyDictionary<string, string> process,
        IReadOnlyDictionary<string, string> known, StoredEnvironment stored, IReadOnlySet<string> pinned)
    {
        var variables = new Dictionary<string, string>(process, StringComparer.OrdinalIgnoreCase);
        var saved = new Dictionary<string, StoredVariable>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in stored.Machine.Concat(stored.User))
        {
            if (!SignInVariables.Contains(variable.Name) && !IsPath(variable.Name)) saved[variable.Name] = variable;
        }

        // Before the values are expanded: one that names a removed variable does not get its old value.
        foreach (var (name, value) in known)
        {
            if (!saved.ContainsKey(name) && !IsPath(name) && !pinned.Contains(name) && variables.TryGetValue(name, out var current) && current == value)
                variables.Remove(name);
        }

        var given = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in saved.Values) given[variable.Name] = Resolve(variable, NoneActive());
        // The path of a user comes after the one of the computer, unless an expandable user Path already expands %PATH%.
        var machinePathParts = stored.Machine.Where(static variable => IsPath(variable.Name))
            .Select(variable => Resolve(variable, NoneActive()).Trim(';'))
            .Where(static value => value.Length > 0).ToList();
        var userExpandedMachinePath = false;
        var userPathParts = stored.User.Where(static variable => IsPath(variable.Name))
            .Select(variable => Resolve(variable, NoneActive(), () => userExpandedMachinePath = true).Trim(';'))
            .Where(static value => value.Length > 0).ToList();
        var path = userExpandedMachinePath
            ? string.Join(';', userPathParts)
            : string.Join(';', machinePathParts.Concat(userPathParts));

        foreach (var (name, value) in given)
        {
            if (!pinned.Contains(name) || !variables.TryGetValue(name, out var chosen) || string.IsNullOrWhiteSpace(chosen)) variables[name] = value;
        }

        var processPath = variables.GetValueOrDefault(PathVariable);
        if (MergePath(processPath, known.GetValueOrDefault(PathVariable), path) is { } merged)
        {
            if (merged.Length > 0) variables[PathVariable] = merged;
            else if (processPath is { Length: > 0 } && !pinned.Contains(PathVariable)) variables.Remove(PathVariable);
        }
        if (path.Length > 0) given[PathVariable] = path;
        return (variables, given);

        string Resolve(StoredVariable variable, HashSet<string> active, Action? onSelfReference = null)
        {
            if (!variable.Expands) return variable.Value;
            var entered = active.Add(variable.Name);
            var value = Expand(variable.Value, name =>
            {
                // A value of the user that names itself extends the one of the computer: %PATHEXT%;.PY
                if (name.Equals(variable.Name, StringComparison.OrdinalIgnoreCase))
                {
                    if (stored.Machine.FirstOrDefault(other => other.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Name: not null } below && below != variable)
                    {
                        onSelfReference?.Invoke();
                        var belowValue = Resolve(below, active);
                        return IsPath(name) ? belowValue.TrimEnd(';') : belowValue;
                    }

                    return null;
                }

                return active.Contains(name) ? null
                    : saved.TryGetValue(name, out var other) ? Resolve(other, active)
                    : variables.GetValueOrDefault(name);
            });
            if (entered) active.Remove(variable.Name);
            return value;
        }

        static HashSet<string> NoneActive() => new(StringComparer.OrdinalIgnoreCase);
    }

    // The folders of the system in their order, and around them those only the process has: what started it put them before
    // or after. A folder the system gave before and no longer has is dropped.
    private static string? MergePath(string? process, string? known, string saved)
    {
        if (process is null) return saved;
        var ofSystem = Folders(known).Concat(Folders(saved)).Select(Comparable).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> before = [], after = [];
        var reached = false;
        foreach (var folder in Folders(process))
        {
            if (ofSystem.Contains(Comparable(folder))) reached = true;
            else (reached ? after : before).Add(folder);
        }

        var merged = string.Join(';', [.. before, .. Folders(saved), .. after]);
        // The same folders written another way (a last separator) are no change.
        return Folders(merged).Select(Comparable).SequenceEqual(Folders(process).Select(Comparable), StringComparer.OrdinalIgnoreCase) ? process : merged;

        static string[] Folders(string? path) => (path ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        static string Comparable(string folder) => folder.Trim('"').TrimEnd('\\', '/');
    }

    // Replaces each %NAME% that has a value, as Windows does: one without stays as it is written.
    private static string Expand(string text, Func<string, string?> valueOf)
    {
        var result = new StringBuilder(text.Length);
        var position = 0;
        while (position < text.Length)
        {
            var start = text.IndexOf('%', position);
            var end = start < 0 ? -1 : text.IndexOf('%', start + 1);
            if (end < 0) break;
            result.Append(text, position, start - position);
            if (end > start + 1 && valueOf(text[(start + 1)..end]) is { } value)
            {
                result.Append(value);
                position = end + 1;
            }
            else
            {
                // The second sign may begin a name.
                result.Append(text, start, end - start);
                position = end;
            }
        }

        return result.Append(text, position, text.Length - position).ToString();
    }

    private static bool IsPath(string name) => name.Equals(PathVariable, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets the variables of this process.</summary>
    /// <returns>A copy, whose names ignore the case where those of the system do.</returns>
    public static Dictionary<string, string> GetProcessVariables()
    {
        var variables = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string { Length: > 0 } name && entry.Value is string value) variables[name] = value;
        }

        return variables;
    }

    // Null when a part cannot be read: its variables would look removed. The values are read as written, because the system
    // expands them with the variables of this process, which are the old ones.
    [SupportedOSPlatform("windows")]
    private static StoredEnvironment? ReadRegistry()
    {
        try
        {
            using var machine = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment");
            using var user = Registry.CurrentUser.OpenSubKey("Environment");
            return machine is null ? null : new StoredEnvironment(Read(machine), user is null ? [] : Read(user));
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }

        static List<StoredVariable> Read(RegistryKey key)
        {
            var variables = new List<StoredVariable>();
            foreach (var name in key.GetValueNames())
            {
                if (name.Length == 0 || name.AsSpan().ContainsAny('=', '\0')) continue;
                if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value && !value.Contains('\0'))
                    variables.Add(new(name, value, key.GetValueKind(name) == RegistryValueKind.ExpandString));
            }

            return variables;
        }
    }
}
