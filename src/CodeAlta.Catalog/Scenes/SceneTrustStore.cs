using System.Text.Encodings.Web;
using System.Text.Json;
using CodeAlta.Core.IO;

namespace CodeAlta.Catalog.Scenes;

/// <summary>
/// Profile-local approval store (<c>~/.alta/scene-trust.json</c>) that pins explicit user approvals for:
/// <list type="bullet">
/// <item>Repository-declared <c>.alta/config.toml</c> <c>[appearance]</c> defaults, bound to canonical project path + content SHA-256.</item>
/// <item>Non-built-in custom GLSL (<c>shader.frag</c>) files, bound to canonical scene reference + file path + shader SHA-256.</item>
/// </list>
/// Changing a repository appearance block or editing a custom shader automatically invalidates its prior approval.
/// </summary>
public sealed class SceneTrustStore
{
    private const int CurrentSchemaVersion = 1;
    private const int MaximumEntries = 512;

    private readonly string _path;
    private readonly FilePathLocks _locks = new();

    /// <summary>Creates a trust store backed by <paramref name="filePath"/> (typically <see cref="CatalogOptions.SceneTrustPath"/>).</summary>
    /// <exception cref="ArgumentException"><paramref name="filePath"/> is blank.</exception>
    public SceneTrustStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _path = Path.GetFullPath(filePath);
    }

    /// <summary>Gets whether the exact repository <c>[appearance]</c> digest for <paramref name="projectRoot"/> has been approved.</summary>
    public bool IsRepoAppearanceApproved(string projectRoot, string contentDigest)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(contentDigest)) return false;
        var key = NormalizePathKey(projectRoot);
        var state = Read();
        return state.RepoAppearances.TryGetValue(key, out var approved)
            && string.Equals(approved, contentDigest, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Gets whether the exact custom shader file and SHA-256 for <paramref name="sceneRef"/> have been approved.</summary>
    public bool IsShaderApproved(string sceneRef, string shaderFilePath, string shaderSha256)
    {
        if (string.IsNullOrWhiteSpace(sceneRef) || string.IsNullOrWhiteSpace(shaderFilePath) || string.IsNullOrWhiteSpace(shaderSha256))
            return false;
        var key = ShaderKey(sceneRef, shaderFilePath);
        var state = Read();
        return state.CustomShaders.TryGetValue(key, out var approved)
            && string.Equals(approved, shaderSha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Records explicit approval for a repository's <c>[appearance]</c> digest.</summary>
    public void ApproveRepoAppearance(string projectRoot, string contentDigest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentDigest);
        var key = NormalizePathKey(projectRoot);
        Mutate(state =>
        {
            TrimIfNeeded(state.RepoAppearances);
            state.RepoAppearances[key] = contentDigest.ToLowerInvariant();
        });
    }

    /// <summary>Revokes any approval for a repository's <c>[appearance]</c>.</summary>
    public void RevokeRepoAppearance(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return;
        var key = NormalizePathKey(projectRoot);
        Mutate(state => state.RepoAppearances.Remove(key));
    }

    /// <summary>Records explicit approval for a custom shader's exact SHA-256.</summary>
    public void ApproveShader(string sceneRef, string shaderFilePath, string shaderSha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneRef);
        ArgumentException.ThrowIfNullOrWhiteSpace(shaderFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(shaderSha256);
        var key = ShaderKey(sceneRef, shaderFilePath);
        Mutate(state =>
        {
            TrimIfNeeded(state.CustomShaders);
            state.CustomShaders[key] = shaderSha256.ToLowerInvariant();
        });
    }

    /// <summary>Revokes approval for a custom shader.</summary>
    public void RevokeShader(string sceneRef, string shaderFilePath)
    {
        if (string.IsNullOrWhiteSpace(sceneRef) || string.IsNullOrWhiteSpace(shaderFilePath)) return;
        var key = ShaderKey(sceneRef, shaderFilePath);
        Mutate(state => state.CustomShaders.Remove(key));
    }

    private sealed class TrustState
    {
        public Dictionary<string, string> RepoAppearances { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> CustomShaders { get; } = new(StringComparer.Ordinal);
    }

    private TrustState Read()
    {
        var state = new TrustState();
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (directory is not null) LinkFreePath.Check(directory, _path);
            if (!File.Exists(_path)) return state;
            var bytes = File.ReadAllBytes(_path);
            if (bytes.Length == 0 || bytes.Length > 256 * 1024) return state;
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 6 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return state;
            ReadStringMap(root, "repoAppearances", state.RepoAppearances);
            ReadStringMap(root, "customShaders", state.CustomShaders);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Fail closed: corrupted or unreadable trust file grants no approval.
            return new TrustState();
        }

        return state;
    }

    private void Mutate(Action<TrustState> edit)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        LinkFreePath.Check(directory, _path);

        using var processLock = _locks.Acquire(_path);
        var lockPath = _path + ".lock";
        using var fileLock = LockFile.Acquire(lockPath, TimeSpan.FromSeconds(5));
        var state = Read();
        edit(state);
        WriteAtomic(state);
    }

    private void WriteAtomic(TrustState state)
    {
        var directory = Path.GetDirectoryName(_path)!;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", CurrentSchemaVersion);
            WriteStringMap(writer, "repoAppearances", state.RepoAppearances);
            WriteStringMap(writer, "customShaders", state.CustomShaders);
            writer.WriteEndObject();
        }

        stream.WriteByte((byte)'\n');
        var staging = Path.Combine(directory, $".scene-trust.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(staging, stream.ToArray());
            StagedFileReplacement.MoveOver(staging, _path);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    private static void ReadStringMap(JsonElement root, string name, Dictionary<string, string> target)
    {
        if (!root.TryGetProperty(name, out var map) || map.ValueKind != JsonValueKind.Object) return;
        foreach (var prop in map.EnumerateObject())
        {
            if (target.Count >= MaximumEntries) break;
            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 and <= 128 } val)
                target[prop.Name] = val;
        }
    }

    private static void WriteStringMap(Utf8JsonWriter writer, string name, Dictionary<string, string> map)
    {
        writer.WriteStartObject(name);
        foreach (var (key, val) in map.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            writer.WriteString(key, val);
        }

        writer.WriteEndObject();
    }

    private static void TrimIfNeeded(Dictionary<string, string> map)
    {
        if (map.Count < MaximumEntries) return;
        var oldest = map.Keys.FirstOrDefault();
        if (oldest is not null) map.Remove(oldest);
    }

    private static string NormalizePathKey(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? full.ToLowerInvariant() : full;
    }

    private static string ShaderKey(string sceneRef, string shaderFilePath)
        => $"{sceneRef.Trim()}|{NormalizePathKey(shaderFilePath)}";
}
