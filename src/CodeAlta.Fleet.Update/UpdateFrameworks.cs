using System.Text.Json;

namespace CodeAlta.Fleet.Update;

/// <summary>
/// Whether the shared frameworks a staged version declares in its <c>runtimeconfig.json</c> are installed on the machine it will
/// run on. The packages are framework-dependent: a version that needs a framework the machine lacks (CodeAlta Node 4.5 and
/// <c>Microsoft.AspNetCore.App</c>, for its phone page) is stopped by the .NET host before any of its code runs. The launcher would
/// then see a version that never confirmed, roll it back and mark it bad, and the owner would learn nothing of why. Checked at
/// staging, from the running version, which can still say what to install.
/// </summary>
internal static class UpdateFrameworks
{
    /// <summary>
    /// Gets the first framework of a staged application that the .NET installation lacks, as <c>Microsoft.AspNetCore.App 11.0.0</c>;
    /// null when all are installed, or when nothing can be checked (no <c>runtimeconfig.json</c>, a process that does not run on a
    /// shared runtime). A framework is installed when a compatible version of the same major, not older, is: the roll-forward of the
    /// host, which refuses prerelease runtimes when the application declares a released framework version.
    /// </summary>
    /// <param name="applicationDirectory">The folder of the staged application.</param>
    /// <param name="product">The product, whose <c>runtimeconfig.json</c> is read.</param>
    /// <param name="dotnetRoot">The .NET installation the version runs on; null for none known.</param>
    /// <returns>The framework that is missing, or null.</returns>
    internal static string? FirstMissing(string applicationDirectory, UpdateProduct product, string? dotnetRoot)
    {
        var path = Path.Combine(applicationDirectory, product.AssemblyName + ".runtimeconfig.json");
        if (dotnetRoot is null || !File.Exists(path)) return null;
        foreach (var (name, version) in Declared(path))
        {
            if (!Version.TryParse(Core(version), out var required)) continue;
            var requiredPrerelease = Prerelease(version);
            var installed = Path.Combine(dotnetRoot, "shared", name);
            var found = Directory.Exists(installed) && Directory.EnumerateDirectories(installed).Select(static folder => Path.GetFileName(folder))
                .Any(candidate => IsCompatible(candidate, required, requiredPrerelease));
            if (!found) return $"{name} {version}";
        }

        return null;
    }

    private static bool IsCompatible(string candidate, Version required, string? requiredPrerelease)
    {
        if (!Version.TryParse(Core(candidate), out var have) || have.Major != required.Major || have < required)
            return false;
        var candidatePrerelease = Prerelease(candidate);
        // A released runtimeconfig.json requirement (e.g. 11.0.0) is never satisfied by a prerelease runtime (e.g. 11.0.0-rc.2).
        if (requiredPrerelease is null) return candidatePrerelease is null;
        // A newer minor/patch or a released build of the same version always satisfies a prerelease requirement.
        if (have > required || candidatePrerelease is null) return true;
        return ComparePrerelease(candidatePrerelease, requiredPrerelease) >= 0;
    }

    private static IEnumerable<(string Name, string Version)> Declared(string path)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(File.ReadAllBytes(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            yield break;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("runtimeOptions", out var options) || options.ValueKind != JsonValueKind.Object) yield break;
            // A single "framework", or the list "frameworks" a project with several shared frameworks gets.
            var frameworks = new List<JsonElement>();
            if (options.TryGetProperty("frameworks", out var list) && list.ValueKind == JsonValueKind.Array) frameworks.AddRange(list.EnumerateArray());
            if (options.TryGetProperty("framework", out var single) && single.ValueKind == JsonValueKind.Object) frameworks.Add(single);
            foreach (var framework in frameworks)
            {
                if (framework.ValueKind == JsonValueKind.Object && framework.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                    && framework.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String
                    && name.GetString() is { Length: > 0 } text && version.GetString() is { Length: > 0 } number)
                {
                    yield return (text, number);
                }
            }
        }
    }

    private static string? Prerelease(string version)
    {
        var dash = version.IndexOf('-', StringComparison.Ordinal);
        if (dash < 0) return null;
        var plus = version.IndexOf('+', dash + 1);
        return plus < 0 ? version[(dash + 1)..] : version[(dash + 1)..plus];
    }

    // SemVer 2.0 / hostfxr dot-separated prerelease identifier comparison.
    private static int ComparePrerelease(string left, string right)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var count = Math.Min(leftParts.Length, rightParts.Length);
        for (var i = 0; i < count; i++)
        {
            var leftIsNumeric = long.TryParse(leftParts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var leftNumber);
            var rightIsNumeric = long.TryParse(rightParts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var rightNumber);
            var comparison = (leftIsNumeric, rightIsNumeric) switch
            {
                (true, true) => leftNumber.CompareTo(rightNumber),
                (true, false) => -1,
                (false, true) => 1,
                _ => StringComparer.Ordinal.Compare(leftParts[i], rightParts[i]),
            };
            if (comparison != 0) return comparison;
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private static string Core(string version) => version.Split('-', '+')[0];
}
