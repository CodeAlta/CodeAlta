using System.Security.Cryptography;

namespace CodeAlta.Catalog;

/// <summary>
/// The rules of the id of an instance of CodeAlta (<c>[instance] id</c> of the user's configuration): the name under which
/// it takes work shared through a repository, written in labels and git refs that everyone with access to the
/// repository sees.
/// </summary>
public static class InstanceIds
{
    /// <summary>The longest id, in characters.</summary>
    public const int MaximumLength = 40;

    /// <summary>The start of an id CodeAlta makes up.</summary>
    public const string GeneratedPrefix = "worker-";

    /// <summary>Makes up a neutral id: <c>worker-</c> and four random hexadecimal digits.</summary>
    public static string Create() => GeneratedPrefix + RandomNumberGenerator.GetHexString(4, lowercase: true);

    /// <summary>Gives an id as it is kept: trimmed and in lowercase; null for no text.</summary>
    public static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    /// <summary>Says why an id, once normalized, cannot be used; null when it can.</summary>
    /// <param name="value">The id, normalized or not.</param>
    public static string? GetError(string? value)
    {
        var id = Normalize(value);
        if (id is null) return "The instance id is empty.";
        if (id.Length > MaximumLength) return $"The instance id takes at most {MaximumLength} characters.";
        foreach (var character in id)
        {
            if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
                return "The instance id takes only the letters a to z, the digits 0 to 9 and '-'.";
        }

        return null;
    }
}

/// <summary>
/// Who this CodeAlta is to the others that share a repository: the id of its instance, kept in the user's configuration
/// and the same at every start.
/// </summary>
/// <remarks>
/// The instance id is made up and saved the first time it is read. A read-only store reads the id of the user's file
/// but never writes it; a store that ignores the user's file neither reads nor writes it. When either has no id to
/// read, the one made up holds for this object only.
/// </remarks>
public sealed class InstanceIdentity
{
    private readonly CodeAltaConfigStore _store;
    private readonly Lock _gate = new();
    private string? _unsaved;

    /// <summary>Creates the identity over the user's configuration.</summary>
    /// <param name="store">The configuration that keeps the instance id.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is null.</exception>
    public InstanceIdentity(CodeAltaConfigStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>Gets the id of the instance, made up and saved the first time.</summary>
    /// <exception cref="InvalidDataException">The configuration is invalid, or the id it has is not valid.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    public string InstanceId
    {
        get
        {
            if (!_store.IsReadOnly && !_store.ConfigOptions.IgnoreUserConfig) return _store.LoadOrCreateGlobalInstanceId();
            lock (_gate) return _unsaved ??= _store.LoadGlobalInstanceId() ?? InstanceIds.Create();
        }
    }

    /// <summary>Changes the id of the instance.</summary>
    /// <param name="value">The id; it is trimmed and put in lowercase.</param>
    /// <returns>Why the id was refused, or null when it is saved.</returns>
    /// <exception cref="InvalidDataException">The existing configuration is invalid.</exception>
    /// <exception cref="IOException">The configuration cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the configuration is denied.</exception>
    /// <exception cref="InvalidOperationException">The store is read-only, or ignores the user's file.</exception>
    public string? SetInstanceId(string? value)
    {
        if (InstanceIds.GetError(value) is { } error) return error;
        _store.SaveGlobalInstanceId(InstanceIds.Normalize(value)!);
        return null;
    }
}
