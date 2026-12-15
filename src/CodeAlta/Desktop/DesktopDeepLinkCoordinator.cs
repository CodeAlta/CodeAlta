using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.LiveTool;

namespace CodeAlta.Desktop;

/// <summary>Dependencies injected into <see cref="DesktopDeepLinkCoordinator"/> for testability.</summary>
internal sealed class DesktopDeepLinkHost
{
    public required Func<bool> IsEnabled { get; init; }
    public required Func<string?> PolicyBlockedBy { get; init; }
    public required Func<CancellationToken, Task<IReadOnlyList<ProjectDescriptor>>> LoadProjects { get; init; }
    public required Func<CancellationToken, Task<IReadOnlyList<SpaceDescriptor>>> LoadSpaces { get; init; }
    public required Func<CancellationToken, Task<IReadOnlyDictionary<string, DateTimeOffset>>> ProjectLastUsedUtc { get; init; }
    public required Func<string, CancellationToken, Task<string?>> ReadRepositoryKey { get; init; }
    public required Func<IReadOnlyList<string>, Task<AltaCommandResult>> InvokeAlta { get; init; }
    public Func<string, bool> DirectoryExists { get; init; } = Directory.Exists;
    public Func<string, bool> IsLocalDrive { get; init; } = static root => new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram;
    public Func<string, string> StoredPath { get; init; } = CodeAlta.Core.IO.PhysicalPath.AsStored;
    public Func<string, string?> ResolveLinkTarget { get; init; } = DefaultResolveLinkTarget;
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public bool IsWindows { get; init; } = OperatingSystem.IsWindows();

    private static string? DefaultResolveLinkTarget(string path)
    {
        // Never ask for the final target: doing so can already follow a junction onto a share.
        if (OperatingSystem.IsWindows() && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return null;
        var target = new DirectoryInfo(path).LinkTarget;
        if (OperatingSystem.IsWindows() && target is null) throw new IOException("Unknown reparse point.");
        return target;
    }
}

/// <summary>
/// Processes incoming <c>codealta://</c> deep links and CLI <c>--prompt</c> requests in order once the host is ready:
/// checks user setting and Fleet organization policy, resolves space/project/repo/folder safely, requires explicit UI
/// confirmation before adding any unknown folder from an external link, and opens a new session with the prompt
/// prefilled in the composer (never sending automatically).
/// </summary>
internal sealed class DesktopDeepLinkCoordinator
{
    internal const int MaxPendingConfirmations = 8;
    internal static readonly TimeSpan ConfirmationTtl = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Queue<DesktopDeepLinkLaunchPayload> _pending = new();
    private readonly List<PendingFolderConfirmation> _confirmations = [];
    private readonly Action<DesktopShellNewSession> _openNewSession;
    private readonly Action<DesktopShellDeepLinkConfirm> _confirmFolder;
    private readonly Action<DesktopShellDeepLinkRejected> _reject;
    private readonly Action<string> _warn;
    private DesktopDeepLinkHost? _host;
    private Task _work = Task.CompletedTask;
    private bool _draining;
    private int _generation;
    private readonly SemaphoreSlim _approval = new(1, 1);

    internal DesktopDeepLinkCoordinator(
        Action<DesktopShellNewSession> openNewSession,
        Action<DesktopShellDeepLinkConfirm> confirmFolder,
        Action<DesktopShellDeepLinkRejected> reject,
        Action<string> warn)
    {
        ArgumentNullException.ThrowIfNull(openNewSession);
        ArgumentNullException.ThrowIfNull(confirmFolder);
        ArgumentNullException.ThrowIfNull(reject);
        ArgumentNullException.ThrowIfNull(warn);
        _openNewSession = openNewSession;
        _confirmFolder = confirmFolder;
        _reject = reject;
        _warn = warn;
    }

    /// <summary>Gets a task that finishes once all requests queued so far have been processed.</summary>
    internal Task Completion { get { lock (_gate) return _work; } }

    /// <summary>Enqueues an external <c>codealta://</c> URL.</summary>
    internal void RequestUrl(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return;
        Request(new DesktopDeepLinkLaunchPayload(DesktopDeepLinkLaunchPayload.KindDeepLink, Url: rawUrl));
    }

    /// <summary>Enqueues a CLI <c>alta [folders...] [--space ...] --prompt "..."</c> request.</summary>
    internal void RequestCliPrompt(IReadOnlyList<string> folders, IReadOnlyList<string> spaces, string prompt)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(spaces);
        ArgumentNullException.ThrowIfNull(prompt);
        Request(new DesktopDeepLinkLaunchPayload(DesktopDeepLinkLaunchPayload.KindCliPrompt, Folders: [.. folders], Spaces: [.. spaces], Prompt: prompt));
    }

    /// <summary>Enqueues a decoded IPC payload.</summary>
    internal void Request(DesktopDeepLinkLaunchPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        lock (_gate)
        {
            if (_pending.Count >= 16) _pending.Dequeue();
            _pending.Enqueue(payload);
            Drain();
        }
    }

    internal void InvalidateExternalRequests()
    {
        lock (_gate)
        {
            _generation++;
            _confirmations.Clear();
            for (var left = _pending.Count; left > 0; left--)
            {
                var item = _pending.Dequeue();
                if (item.Kind == DesktopDeepLinkLaunchPayload.KindCliPrompt) _pending.Enqueue(item);
            }
        }
    }

    /// <summary>Attaches the host services and drains any requests queued during startup.</summary>
    internal void Attach(DesktopDeepLinkHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        lock (_gate)
        {
            _host = host;
            Drain();
        }
    }

    /// <summary>
    /// Resolves a pending unknown-folder confirmation asked by <c>deep-link-confirm-folder</c>.
    /// Re-verifies user setting, Fleet policy, and folder safety before adding the project.
    /// </summary>
    internal async Task<(string Status, string? Message)> ResolveFolderConfirmationAsync(string? requestId, bool approve, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return ("invalid", "Missing confirmation request id.");
        DesktopDeepLinkHost? host;
        PendingFolderConfirmation entry;
        lock (_gate)
        {
            host = _host;
            PruneExpiredLocked(host?.Time ?? TimeProvider.System);
            var index = _confirmations.FindIndex(item => string.Equals(item.RequestId, requestId, StringComparison.Ordinal));
            if (index < 0) return ("not_found", "This link confirmation has expired or was already handled.");
            entry = _confirmations[index];
            _confirmations.RemoveAt(index);
        }

        if (!approve) return ("canceled", null);
        if (host is null) return ("unavailable", "CodeAlta is not ready yet.");

        await _approval.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ApproveAsync(host, entry, cancellationToken).ConfigureAwait(false);
        }
        finally { _approval.Release(); }
    }

    private async Task<(string Status, string? Message)> ApproveAsync(DesktopDeepLinkHost host, PendingFolderConfirmation entry, CancellationToken cancellationToken)
    {
        if (Blocked(host, entry.Generation) is { } blocked) return blocked;
        if (entry.SpaceId is { } id && !(await host.LoadSpaces(cancellationToken).ConfigureAwait(false))
            .Any(space => space.Id == id && space.Name == entry.SpaceName))
            return ("not_found", "The requested space has changed.");

        var projects = await host.LoadProjects(cancellationToken).ConfigureAwait(false);
        if (FindProjectByFolder(host, projects, entry.Folder) is not null)
            return ("not_found", "The project catalog changed. Open the link again.");
        cancellationToken.ThrowIfCancellationRequested();
        if (entry.CreatedAtUtc <= host.Time.GetUtcNow() - ConfirmationTtl) return ("not_found", null);
        if (!TryResolveFolder(host, entry.OriginalFolder, out var current) || current != entry.Folder)
            return ("invalid_folder", "The folder changed or is no longer available.");
        if (Blocked(host, entry.Generation) is { } changed) return changed;

        string[] args = entry.SpaceId is { Length: > 0 } spaceId && !string.Equals(spaceId, SpaceDescriptor.DefaultId, StringComparison.Ordinal)
            ? ["project", "add", entry.Folder, "--space", spaceId]
            : ["project", "add", entry.Folder];
        var result = await host.InvokeAlta(args).ConfigureAwait(false);
        if (result.ExitCode != 0 || ParseAddedProject(result.Stdout) is not { } added)
        {
            var reason = Reason(result);
            _warn($"The folder '{entry.Folder}' from a codealta:// link was not added as a project: {reason}");
            return ("failed", reason);
        }

        if (added.Path is null || !TryResolveFolder(host, added.Path, out var addedFolder) || addedFolder != entry.Folder)
            return ("invalid_folder", "The added project does not match the confirmed folder.");
        if (Blocked(host, entry.Generation) is { } afterAdd) return afterAdd;
        var openSpace = entry.SpaceId ?? added.SpaceId;
        _openNewSession(new DesktopShellNewSession(added.ProjectId, openSpace, entry.Prompt, ExternalLink: true, entry.PromptTruncated, entry.OriginalPromptLength));
        return ("ok", null);
    }

    private void Drain()
    {
        if (_draining || _host is not { } host) return;
        _draining = true;
        _work = Task.Run(async () =>
        {
            while (true)
            {
                DesktopDeepLinkLaunchPayload payload;
                int generation;
                lock (_gate)
                {
                    if (_pending.Count == 0)
                    {
                        _draining = false;
                        return;
                    }
                    generation = _generation;
                    payload = _pending.Dequeue();
                }
                await ProcessAsync(host, payload, generation).ConfigureAwait(false);
            }
        });
    }

    private async Task ProcessAsync(DesktopDeepLinkHost host, DesktopDeepLinkLaunchPayload payload, int generation)
    {
        try
        {
            if (payload.Kind == DesktopDeepLinkLaunchPayload.KindCliPrompt)
            {
                await ProcessCliPromptAsync(host, payload).ConfigureAwait(false);
                return;
            }

            await ProcessDeepLinkAsync(host, payload.Url, generation).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _warn($"Could not open link request: {exception.Message}");
            _reject(new DesktopShellDeepLinkRejected("failed", exception.Message));
        }
    }

    private async Task ProcessCliPromptAsync(DesktopDeepLinkHost host, DesktopDeepLinkLaunchPayload payload)
    {
        var folders = payload.Folders ?? [];
        var spaces = payload.Spaces ?? [];
        var prompt = DesktopDeepLink.SanitizePrompt(payload.Prompt, out var truncated, out var originalLength);
        string? promptText = string.IsNullOrWhiteSpace(prompt) ? null : prompt;

        if (folders.Length == 0)
        {
            _openNewSession(new DesktopShellNewSession(null, null, promptText, ExternalLink: false, truncated, originalLength));
            return;
        }

        string? shown = null;
        string? space = null;
        foreach (var folder in folders)
        {
            var result = await host.InvokeAlta(["project", "add", folder, .. spaces.SelectMany(static name => new[] { "--space", name })]).ConfigureAwait(false);
            if (result.ExitCode != 0 || ParseAddedProject(result.Stdout) is not { } added)
            {
                _warn($"The folder '{folder}' was not added as a project: {Reason(result)}");
                continue;
            }

            shown ??= added.ProjectId;
            if (spaces.Length > 0) space ??= added.SpaceId;
        }

        if (shown is not null)
        {
            _openNewSession(new DesktopShellNewSession(shown, space, promptText, ExternalLink: false, truncated, originalLength));
        }
    }

    private (string Status, string Message)? Blocked(DesktopDeepLinkHost host, int generation)
    {
        if (generation != Volatile.Read(ref _generation)) return ("not_found", "This link has expired.");
        var server = host.PolicyBlockedBy();
        if (server is null && host.IsEnabled()) return null;
        var message = server is not null ? $"External codealta:// links are disabled by the policy of {server}."
            : "External codealta:// links are turned off in Settings.";
        _reject(new DesktopShellDeepLinkRejected(server is null ? "disabled" : "policy", message));
        return (server is null ? "disabled" : "blocked_by_policy", message);
    }

    private async Task ProcessDeepLinkAsync(DesktopDeepLinkHost host, string? rawUrl, int generation)
    {
        if (Blocked(host, generation) is not null) return;

        if (!DesktopDeepLink.TryParse(rawUrl, host.IsWindows, out var link, out var parseError, out var parseMessage) || link is null)
        {
            _warn($"Rejected codealta:// link ({parseError}): {parseMessage}");
            _reject(new DesktopShellDeepLinkRejected(ErrorCodeOf(parseError), parseMessage));
            return;
        }

        // Resolve optional space (must already exist; external links never create spaces).
        SpaceDescriptor? resolvedSpace = null;
        if (link.Space is { } spaceRef)
        {
            var spaces = await host.LoadSpaces(CancellationToken.None).ConfigureAwait(false);
            resolvedSpace = ResolveSpace(spaces, spaceRef);
            if (resolvedSpace is null)
            {
                var message = $"No space matching '{spaceRef}' was found.";
                _warn(message);
                _reject(new DesktopShellDeepLinkRejected("space_not_found", message));
                return;
            }
        }

        if (link.Folder is null && link.Project is null && link.Repo is null)
        {
            if (Blocked(host, generation) is null)
                _openNewSession(new DesktopShellNewSession(null, resolvedSpace?.Id, link.Prompt, ExternalLink: true, link.PromptTruncated, link.OriginalPromptLength));
            return;
        }

        var catalog = await host.LoadProjects(CancellationToken.None).ConfigureAwait(false);
        if (Blocked(host, generation) is not null) return;
        var projects = catalog.Where(static project => !project.Archived).ToArray();

        // Case 2: Existing project by id / slug / display name / name.
        if (link.Project is { } projectRef)
        {
            var matched = await ResolveProjectAsync(projects, projectRef, resolvedSpace?.Id, host.ProjectLastUsedUtc, CancellationToken.None).ConfigureAwait(false);
            if (matched is null)
            {
                var message = $"No project matching '{projectRef}' was found.";
                _warn(message);
                _reject(new DesktopShellDeepLinkRejected("project_not_found", message));
                return;
            }

            OpenExisting(matched);
            return;
        }

        // Case 3: Existing project by git remote repository (owner/name or host/owner/name).
        if (link.Repo is { } repoRef)
        {
            var matched = await ResolveProjectByRepoAsync(host, projects, repoRef, resolvedSpace?.Id, CancellationToken.None).ConfigureAwait(false);
            if (matched is null)
            {
                var message = $"No project with git remote matching '{repoRef}' was found.";
                _warn(message);
                _reject(new DesktopShellDeepLinkRejected("repo_not_found", message));
                return;
            }

            OpenExisting(matched);
            return;
        }

        // Case 4: Folder path.
        if (!TryResolveFolder(host, link.Folder!, out var folder))
        {
            _reject(new DesktopShellDeepLinkRejected("invalid_folder", "The folder is not an available local directory."));
            return;
        }

        var existing = FindProjectByFolder(host, catalog, folder);
        if (existing is not null)
        {
            OpenExisting(existing, folder);
            return;
        }

        if (Blocked(host, generation) is not null) return;
        // Unknown folder from an external link: NEVER add silently. Ask explicit user confirmation in the UI.
        var requestId = Guid.NewGuid().ToString("N");
        var now = host.Time.GetUtcNow();
        var confirmation = new PendingFolderConfirmation(requestId, link.Folder!, folder, resolvedSpace?.Id, resolvedSpace?.Name, link.Prompt, link.PromptTruncated, link.OriginalPromptLength, now, generation);
        lock (_gate)
        {
            PruneExpiredLocked(host.Time);
            // Never replace a confirmation the user may be about to approve.
            if (generation != _generation || _confirmations.Count >= MaxPendingConfirmations) return;
            _confirmations.Add(confirmation);
        }

        _confirmFolder(new DesktopShellDeepLinkConfirm(requestId, folder, resolvedSpace?.Name, link.Prompt, link.PromptTruncated, link.OriginalPromptLength));

        void OpenExisting(ProjectDescriptor project, string? expected = null)
        {
            if (Blocked(host, generation) is not null) return;
            // A project the user added opens where they keep it, a network share included. Only a folder the
            // link names has to resolve to the very folder of the project.
            var available = expected is null ? host.DirectoryExists(project.ProjectPath)
                : TryResolveFolder(host, project.ProjectPath, out var path) && path == expected;
            if (project.Archived || !available)
            {
                _reject(new DesktopShellDeepLinkRejected("project_not_found", "The project is archived or unavailable."));
                return;
            }
            _openNewSession(new DesktopShellNewSession(project.Id, SpaceForExistingProject(project, resolvedSpace), link.Prompt, ExternalLink: true, link.PromptTruncated, link.OriginalPromptLength));
        }
    }

    // Validate every hop before accessing its children. PhysicalPath.Resolve follows links to check existence,
    // which is unsafe here: a Windows junction can point to an attacker-controlled network share.
    internal static bool TryResolveFolder(DesktopDeepLinkHost host, string path, out string folder)
    {
        folder = string.Empty;
        var rootLength = host.IsWindows ? 3 : 1;
        var separator = host.IsWindows ? '\\' : '/';
        try
        {
            for (var links = 0; links <= 40; links++)
            {
                if (!DesktopDeepLink.TryValidateFolderPath(path, host.IsWindows, out var normalized, out _) || normalized is null) return false;
                var parent = normalized[..rootLength];
                if (host.IsWindows && !host.IsLocalDrive(parent)) return false;
                var redirected = false;
                for (var start = rootLength; start < normalized.Length;)
                {
                    var end = normalized.IndexOf(separator, start);
                    if (end < 0) end = normalized.Length;
                    var current = normalized[..end];
                    if (host.ResolveLinkTarget(current) is { } target)
                    {
                        if (target.Length == 0 || DesktopDeepLink.IsUncOrDevicePath(target)) return false;
                        if (!target.StartsWith(separator) && !(host.IsWindows && target.Length > 1 && target[1] == ':'))
                            target = parent.TrimEnd(separator) + separator + target;
                        path = target + normalized[end..];
                        redirected = true;
                        break;
                    }
                    parent = current;
                    start = end + 1;
                }

                if (redirected) continue;
                if (!host.DirectoryExists(normalized)) return false;
                var stored = host.StoredPath(normalized);
                if (!DesktopDeepLink.TryValidateFolderPath(stored, host.IsWindows, out _, out _)) return false;
                folder = stored;
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // An inaccessible component or an unreadable reparse point is not a trusted folder.
        }
        return false;
    }

    private static ProjectDescriptor? FindProjectByFolder(DesktopDeepLinkHost host, IReadOnlyList<ProjectDescriptor> projects, string folder)
        // ProjectCatalog treats case variants as the same key even on case-sensitive volumes.
        // Check that candidate first: OpenExisting also requires an exact physical match, and
        // a conflicting key must never fall through to a project add.
        => projects.FirstOrDefault(project => string.Equals(project.ProjectPath, folder, StringComparison.OrdinalIgnoreCase))
            ?? projects.FirstOrDefault(project => TryResolveFolder(host, project.ProjectPath, out var path) && path == folder);

    private static SpaceDescriptor? ResolveSpace(IReadOnlyList<SpaceDescriptor> spaces, string reference)
    {
        // Exact id match first.
        var exactId = spaces.FirstOrDefault(space => string.Equals(space.Id, reference, StringComparison.OrdinalIgnoreCase));
        if (exactId is not null) return exactId;

        // Exact name match.
        var nameMatches = spaces.Where(space => string.Equals(space.Name, reference, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (nameMatches.Length == 1) return nameMatches[0];

        // Unique id prefix match (like `alta project add --space`).
        var prefixMatches = spaces.Where(space => space.Id.StartsWith(reference, StringComparison.OrdinalIgnoreCase)).ToArray();
        return prefixMatches.Length == 1 ? prefixMatches[0] : null;
    }

    private static async Task<ProjectDescriptor?> ResolveProjectAsync(IReadOnlyList<ProjectDescriptor> projects, string reference, string? spaceId,
        Func<CancellationToken, Task<IReadOnlyDictionary<string, DateTimeOffset>>> lastUsedFactory, CancellationToken cancellationToken)
    {
        var byId = projects.FirstOrDefault(project => string.Equals(project.Id, reference, StringComparison.OrdinalIgnoreCase));
        if (byId is not null) return byId;

        var bySlug = projects.Where(project => string.Equals(project.Slug, reference, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (bySlug.Length > 0) return await PickPreferredProjectAsync(bySlug, spaceId, lastUsedFactory, cancellationToken).ConfigureAwait(false);

        var byName = projects.Where(project =>
            string.Equals(project.DisplayName, reference, StringComparison.OrdinalIgnoreCase)
            || string.Equals(project.Name, reference, StringComparison.OrdinalIgnoreCase)).ToArray();
        return byName.Length > 0 ? await PickPreferredProjectAsync(byName, spaceId, lastUsedFactory, cancellationToken).ConfigureAwait(false) : null;
    }

    private static async Task<ProjectDescriptor?> ResolveProjectByRepoAsync(DesktopDeepLinkHost host, IReadOnlyList<ProjectDescriptor> projects, string repoSpec,
        string? spaceId, CancellationToken cancellationToken)
    {
        var matches = new List<ProjectDescriptor>();
        foreach (var project in projects)
        {
            // The remotes of the projects the user added, wherever they keep them.
            if (!host.DirectoryExists(project.ProjectPath)) continue;
            if (host.PolicyBlockedBy() is not null || !host.IsEnabled()) break;
            var key = await host.ReadRepositoryKey(project.ProjectPath, cancellationToken).ConfigureAwait(false);
            if (DesktopDeepLink.MatchesRepositoryKey(repoSpec, key)) matches.Add(project);
        }

        return matches.Count > 0 ? await PickPreferredProjectAsync(matches, spaceId, host.ProjectLastUsedUtc, cancellationToken).ConfigureAwait(false) : null;
    }

    private static async Task<ProjectDescriptor> PickPreferredProjectAsync(IReadOnlyList<ProjectDescriptor> candidates, string? spaceId,
        Func<CancellationToken, Task<IReadOnlyDictionary<string, DateTimeOffset>>> lastUsedFactory, CancellationToken cancellationToken)
    {
        if (candidates.Count == 1) return candidates[0];
        var pool = candidates;
        if (spaceId is { Length: > 0 } && !string.Equals(spaceId, SpaceDescriptor.DefaultId, StringComparison.Ordinal))
        {
            var inSpace = candidates.Where(project => project.Spaces.Contains(spaceId, StringComparer.Ordinal)).ToArray();
            if (inSpace.Length > 0) pool = inSpace;
        }

        if (pool.Count == 1) return pool[0];
        var lastUsed = await lastUsedFactory(cancellationToken).ConfigureAwait(false);
        return pool
            .OrderByDescending(project => lastUsed.TryGetValue(project.Id, out var timestamp) ? timestamp : DateTimeOffset.MinValue)
            .ThenBy(static project => project.Id, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private static string? SpaceForExistingProject(ProjectDescriptor project, SpaceDescriptor? requestedSpace)
    {
        if (requestedSpace is null) return null;
        if (requestedSpace.IsDefault || project.Spaces.Contains(requestedSpace.Id, StringComparer.Ordinal)) return requestedSpace.Id;
        return null;
    }

    private void PruneExpiredLocked(TimeProvider time)
    {
        var cutoff = time.GetUtcNow() - ConfirmationTtl;
        _confirmations.RemoveAll(item => item.CreatedAtUtc <= cutoff);
    }

    private static string ErrorCodeOf(DesktopDeepLinkError error) => error switch
    {
        DesktopDeepLinkError.TooLong => "too_long",
        DesktopDeepLinkError.UnsupportedScheme => "unsupported_scheme",
        DesktopDeepLinkError.UnsupportedAction => "unsupported_action",
        DesktopDeepLinkError.AmbiguousTarget => "ambiguous_target",
        DesktopDeepLinkError.InvalidFolder => "invalid_folder",
        DesktopDeepLinkError.InvalidProject => "invalid_project",
        DesktopDeepLinkError.InvalidRepo => "invalid_repo",
        DesktopDeepLinkError.InvalidSpace => "invalid_space",
        DesktopDeepLinkError.InvalidPrompt => "invalid_prompt",
        _ => "invalid_url",
    };

    private static (string ProjectId, string? SpaceId, string? Path)? ParseAddedProject(string transcript)
    {
        foreach (var line in transcript.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var record = JsonDocument.Parse(line);
                var root = record.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.GetString() != "alta.project.added"
                    || !root.TryGetProperty("projectId", out var id) || id.GetString() is not { Length: > 0 } projectId) continue;
                var spaceId = root.TryGetProperty("spaces", out var spaces) && spaces.ValueKind == JsonValueKind.Array
                    ? spaces.EnumerateArray().Select(static item => item.ValueKind == JsonValueKind.String ? item.GetString() : null).FirstOrDefault(static item => !string.IsNullOrEmpty(item))
                    : null;
                var path = root.TryGetProperty("projectPath", out var folder) && folder.ValueKind == JsonValueKind.String ? folder.GetString() : null;
                return (projectId, spaceId, path);
            }
            catch (JsonException)
            {
                // Ignore non-JSON lines.
            }
        }

        return null;
    }

    private static string Reason(AltaCommandResult result)
    {
        var text = string.IsNullOrWhiteSpace(result.Stderr) ? result.Stdout : result.Stderr;
        text = text.Trim();
        return text.Length > 400 ? text[..400] : text.Length == 0 ? $"exit code {result.ExitCode}" : text;
    }

    private sealed record PendingFolderConfirmation(
        string RequestId,
        string OriginalFolder,
        string Folder,
        string? SpaceId,
        string? SpaceName,
        string? Prompt,
        bool PromptTruncated,
        int OriginalPromptLength,
        DateTimeOffset CreatedAtUtc,
        int Generation);
}
