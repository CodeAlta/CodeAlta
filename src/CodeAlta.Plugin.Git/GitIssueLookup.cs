using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using XenoAtom.Logging;

namespace CodeAlta.Plugin.Git;

/// <summary>
/// Detects the hosted repository of a folder (GitHub, GitLab or Azure DevOps) and queries its issues
/// for a prompt issue picker.
/// </summary>
/// <remarks>
/// One instance serves concurrent callers. Repository detection (per folder), the list of recently
/// updated issues (per repository) and the credentials (per provider host) are kept in the instance for
/// <see cref="GitIssueLookupOptions.CacheDuration"/>, so a picker that queries on every keystroke does
/// not run git, a provider CLI or refetch the list each time. The <see cref="HttpClient"/> is borrowed:
/// the caller owns and disposes it.
/// </remarks>
public sealed class GitIssueLookup
{
    private const int MaximumCacheEntries = 64;

    // The resource every Azure DevOps organization accepts Microsoft Entra tokens for.
    private const string AzureDevOpsResource = "499b84ac-1321-427f-aa17-267ca6975798";

    private readonly HttpClient _client;
    private readonly TimeSpan _cacheDuration;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, CancellationToken, IAsyncEnumerable<string>> _remoteUrlReader;
    private readonly Func<GitRepositoryReference, CancellationToken, ValueTask<GitRemoteCredential?>>? _credentialProvider;
    private readonly IReadOnlyCollection<string> _gitLabHosts;
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, CacheEntry<GitRepositoryReference?>> _repositories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CacheEntry<IReadOnlyList<GitIssueReferenceItem>>> _recentIssues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CacheEntry<IReadOnlyList<GitIssueReferenceItem>>> _recentPullRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CacheEntry<GitReferenceFetch>> _recentReferences = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CacheEntry<GitRemoteCredential?>> _credentials =new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _repositoryGate = new(1, 1);
    private readonly SemaphoreSlim _recentIssuesGate = new(1, 1);
    private readonly SemaphoreSlim _credentialGate = new(1, 1);

    // The teams, sprints and types of a project change seldom; the current sprint changes at most once a day.
    private static readonly TimeSpan FilterValueDuration = TimeSpan.FromMinutes(5);
    private readonly GitHostValueCache _filterValues;

    /// <summary>Initializes a lookup with the default options.</summary>
    /// <param name="client">The borrowed client used for the provider REST requests; see <see cref="CreateHttpClient()"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> is null.</exception>
    public GitIssueLookup(HttpClient client)
        : this(client, new GitIssueLookupOptions())
    {
    }

    /// <summary>Initializes a lookup.</summary>
    /// <param name="client">The borrowed client used for the provider REST requests; see <see cref="CreateHttpClient()"/>.</param>
    /// <param name="options">The cache, clock, git, host and credential behavior.</param>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> or <paramref name="options"/> is null.</exception>
    public GitIssueLookup(HttpClient client, GitIssueLookupOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        _client = client;
        _cacheDuration = options.CacheDuration;
        _timeProvider = options.TimeProvider ?? TimeProvider.System;
        _remoteUrlReader = options.RemoteUrlReader ?? ReadGitRemoteUrlsAsync;
        _credentialProvider = options.CredentialProvider;
        _gitLabHosts = NormalizeHosts(options.GitLabHosts) ?? GitRemoteUrl.ReadGitLabHostsFromEnvironment();
        _filterValues = new GitHostValueCache(_timeProvider, FilterValueDuration);
    }

    /// <summary>Creates a client configured for the provider REST APIs (15 second timeout, user agent).</summary>
    /// <returns>A client the caller owns and disposes.</returns>
    public static HttpClient CreateHttpClient()
        => Configure(new HttpClient());

    /// <summary>Creates a client configured for the provider REST APIs over the specified handler.</summary>
    /// <param name="handler">The handler that sends the requests; the returned client disposes it.</param>
    /// <returns>A client the caller owns and disposes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public static HttpClient CreateHttpClient(HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Configure(new HttpClient(handler));
    }

    /// <summary>
    /// Resolves the credentials of the current user for the provider that hosts a repository, from the
    /// environment first and then from the provider's CLI when it is installed and signed in.
    /// </summary>
    /// <param name="repository">The repository the credentials are for.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The credentials, or <see langword="null"/> when requests must stay unauthenticated.</returns>
    /// <remarks>
    /// <list type="bullet">
    /// <item>GitHub: <c>GITHUB_TOKEN</c>, then <c>GH_TOKEN</c>, then <c>gh auth token</c>.</item>
    /// <item>GitLab: <c>GITLAB_TOKEN</c> or <c>GITLAB_ACCESS_TOKEN</c> for glab's default host of the same variables only
    /// (<c>GITLAB_HOST</c>, else gitlab.com): those of the session first, then those of the application; then <c>glab config get token --host</c> for the
    /// repository's host. A token is never sent to another host than the one it was issued for.</item>
    /// <item>Azure DevOps: <c>AZURE_DEVOPS_EXT_PAT</c>, then <c>az account get-access-token</c>.</item>
    /// <item>Bitbucket: <c>BITBUCKET_ACCESS_TOKEN</c> or <c>BITBUCKET_TOKEN</c> (an access token), else
    /// <c>BITBUCKET_USERNAME</c> or <c>BITBUCKET_EMAIL</c> with <c>BITBUCKET_APP_PASSWORD</c> or <c>BITBUCKET_API_TOKEN</c>.</item>
    /// </list>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="repository"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public static ValueTask<GitRemoteCredential?> ResolveCredentialAsync(GitRepositoryReference repository, CancellationToken cancellationToken = default)
        => ResolveCredentialAsync(repository, null, cancellationToken);

    /// <summary>
    /// Resolves the credentials for the provider that hosts a repository like
    /// <see cref="ResolveCredentialAsync(GitRepositoryReference, CancellationToken)"/>, with the provider CLI run in the
    /// environment of a session: <c>gh auth token</c> reads the profile its <c>GH_CONFIG_DIR</c> names, <c>az</c> the one
    /// its <c>AZURE_CONFIG_DIR</c> names. A token variable the session sets, such as <c>GH_TOKEN</c>, comes before the
    /// one of the application, as it does for the CLIs the session starts.
    /// </summary>
    /// <param name="repository">The repository the credentials are for.</param>
    /// <param name="environment">The variables of the session, over the environment of the application; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The credentials, or <see langword="null"/> when requests must stay unauthenticated.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="repository"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public static async ValueTask<GitRemoteCredential?> ResolveCredentialAsync(GitRepositoryReference repository, AgentProcessEnvironment? environment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        switch (repository.Provider)
        {
            case GitRemoteProvider.GitLab:
            {
                var token = SelectGitLabToken(repository.Host, environment is null ? null : environment.Get, Environment.GetEnvironmentVariable);
                // glab answers the token of its variables for any host: they are emptied, so that it answers the token of this host.
                token ??= await GitCommandLine.TryReadTokenAsync("glab", ["config", "get", "token", "--host", repository.Host], TimeSpan.FromSeconds(5), cancellationToken,
                    new AgentProcessEnvironment([
                        .. (environment?.Variables ?? []).Where(static pair => !GitLabTokenVariables.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)),
                        .. GitLabTokenVariables.Select(static name => new KeyValuePair<string, string>(name, string.Empty)),
                    ])).ConfigureAwait(false);
                return GitRemoteCredential.TryBearer(token);
            }

            case GitRemoteProvider.Bitbucket:
            {
                if (ReadEnvironment(environment, "BITBUCKET_ACCESS_TOKEN", "BITBUCKET_TOKEN") is { } accessToken)
                {
                    return GitRemoteCredential.TryBearer(accessToken);
                }

                return ReadEnvironment(environment, "BITBUCKET_USERNAME", "BITBUCKET_EMAIL") is { } user
                    && ReadEnvironment(environment, "BITBUCKET_APP_PASSWORD", "BITBUCKET_API_TOKEN") is { } secret
                    ? GitRemoteCredential.Basic(user, secret)
                    : null;
            }

            case GitRemoteProvider.AzureDevOps:
            {
                if (ReadEnvironment(environment, "AZURE_DEVOPS_EXT_PAT") is { } personalAccessToken)
                {
                    GitIssueLog.Log?.Debug("Azure DevOps: the personal access token of AZURE_DEVOPS_EXT_PAT is used.");
                    return GitRemoteCredential.Basic(string.Empty, personalAccessToken);
                }

                // The Azure CLI starts a Python interpreter: it needs more time than the other CLIs.
                var token = await GitCommandLine.TryReadTokenAsync(
                    "az", ["account", "get-access-token", "--resource", AzureDevOpsResource, "--query", "accessToken", "--output", "tsv"],
                    TimeSpan.FromSeconds(30), cancellationToken, environment).ConfigureAwait(false);
                return GitRemoteCredential.TryBearer(token);
            }

            default:
            {
                var token = SelectGitHubToken(environment, Environment.GetEnvironmentVariable)
                            ?? await GitCommandLine.TryReadTokenAsync("gh", ["auth", "token", "--hostname", GitRemoteUrl.GitHubHost], TimeSpan.FromSeconds(5), cancellationToken, environment).ConfigureAwait(false);
                return GitRemoteCredential.TryBearer(token);
            }
        }
    }

    /// <summary>
    /// Detects the hosted repository of a folder by running git, without any cache: the folder (or an
    /// ancestor) must contain <c>.git</c>, and <c>origin</c> is preferred over the other remotes.
    /// </summary>
    /// <param name="directory">The folder to inspect.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The repository, or <see langword="null"/> when no remote of the folder names a supported provider.</returns>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public static ValueTask<GitRepositoryReference?> DetectRepositoryAsync(string? directory, CancellationToken cancellationToken = default)
        => DetectRepositoryAsync(directory, ReadGitRemoteUrlsAsync, GitRemoteUrl.ReadGitLabHostsFromEnvironment(), cancellationToken);

    /// <summary>
    /// Resolves the hosted repository of a folder like <see cref="DetectRepositoryAsync(string, CancellationToken)"/>,
    /// through this instance's remote reader, GitLab hosts and cache.
    /// </summary>
    /// <param name="directory">The folder to inspect.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The repository, or <see langword="null"/> when no remote of the folder names a supported provider.</returns>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async ValueTask<GitRepositoryReference?> ResolveRepositoryAsync(string? directory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        if (!IsCaching)
        {
            return await DetectRepositoryAsync(directory, _remoteUrlReader, _gitLabHosts, cancellationToken).ConfigureAwait(false);
        }

        var key = Path.GetFullPath(directory);
        if (TryGetCached(_repositories, key, out var cached))
        {
            return cached;
        }

        // Concurrent queries for one folder wait for the first detection instead of each running git.
        await _repositoryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetCached(_repositories, key, out cached))
            {
                return cached;
            }

            var repository = await DetectRepositoryAsync(key, _remoteUrlReader, _gitLabHosts, cancellationToken).ConfigureAwait(false);
            Store(_repositories, key, repository);
            return repository;
        }
        finally
        {
            _repositoryGate.Release();
        }
    }

    /// <summary>
    /// Gets the issues and the pull requests of the hosted repository of a folder, read with this instance's
    /// client, credentials and cache.
    /// </summary>
    /// <param name="directory">The folder to inspect.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The tracker, or <see langword="null"/> when no remote of the folder names a supported provider.</returns>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async ValueTask<CodeAlta.Plugins.Abstractions.IIssueTracker?> GetTrackerAsync(string? directory, CancellationToken cancellationToken = default)
        => await ResolveRepositoryAsync(directory, cancellationToken).ConfigureAwait(false) is { } repository ? GetTracker(repository) : null;

    /// <summary>Gets the issues and the pull requests of a repository, read with this instance's client, credentials and cache.</summary>
    /// <param name="repository">The repository.</param>
    /// <returns>The tracker.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="repository"/> is null.</exception>
    public CodeAlta.Plugins.Abstractions.IIssueTracker GetTracker(GitRepositoryReference repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        return new GitHostTracker(_client, repository, token => GetAuthorizationAsync(repository, token)) { Cache = _filterValues };
    }

    /// <summary>
    /// Queries the pull requests (merge requests on GitLab) of a repository for the text typed after <c>#</c>:
    /// the most recently updated ones for no text, the ones whose number starts with the digits typed, or the
    /// ones the words match.
    /// </summary>
    /// <param name="repository">The repository to query.</param>
    /// <param name="queryText">The typed text.</param>
    /// <param name="maximumResults">The preferred maximum result count, clamped to 1..100.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The matching pull requests, most recently updated first; none when the provider refuses or cannot be reached.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="repository"/> or <paramref name="queryText"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async ValueTask<IReadOnlyList<GitIssueReferenceItem>> QueryPullRequestsAsync(GitRepositoryReference repository, string queryText, int maximumResults, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(queryText);
        var limit = Math.Clamp(maximumResults, 1, GitIssueSource.MaximumPageSize);
        var text = queryText.Trim();
        var tracker = GetTracker(repository);
        var recent = await GetRecentPullRequestsAsync(tracker, repository, cancellationToken).ConfigureAwait(false);
        if (text.Length == 0)
        {
            return [.. recent.Take(limit)];
        }

        List<GitIssueReferenceItem> found;
        if (text.All(char.IsAsciiDigit))
        {
            found = [.. recent.Where(item => item.Number.ToString(System.Globalization.CultureInfo.InvariantCulture).StartsWith(text, StringComparison.Ordinal))];
            if (found.TrueForAll(item => item.Number.ToString(System.Globalization.CultureInfo.InvariantCulture) != text) &&
                await tracker.ReadAsync(CodeAlta.Plugins.Abstractions.TrackedItemKind.PullRequest, text, cancellationToken).ConfigureAwait(false) is { } exact)
            {
                found.Insert(0, GitIssueReferenceItem.From(exact.Item, repository));
            }
        }
        else
        {
            // The recent ones answer most of what is typed; the search of the provider is asked only for what they miss.
            found = [.. recent.Where(item => item.Title.Contains(text, StringComparison.OrdinalIgnoreCase))];
            if (found.Count < limit && text.Length >= 3)
            {
                var page = await tracker.ListAsync(new(CodeAlta.Plugins.Abstractions.TrackedItemKind.PullRequest, CodeAlta.Plugins.Abstractions.TrackedItemFilter.All, text, limit), cancellationToken).ConfigureAwait(false);
                found.AddRange(page.Items.Select(item => GitIssueReferenceItem.From(item, repository)).Where(item => found.TrueForAll(known => known.Number != item.Number)));
            }
        }

        return [.. found.Take(limit)];
    }

    private async ValueTask<IReadOnlyList<GitIssueReferenceItem>> GetRecentPullRequestsAsync(CodeAlta.Plugins.Abstractions.IIssueTracker tracker, GitRepositoryReference repository, CancellationToken cancellationToken)
    {
        var key = HostKey(repository) + "/" + repository.FullName;
        if (IsCaching && TryGetCached(_recentPullRequests, key, out var cached))
        {
            return cached;
        }

        var page = await tracker.ListAsync(new(CodeAlta.Plugins.Abstractions.TrackedItemKind.PullRequest, CodeAlta.Plugins.Abstractions.TrackedItemFilter.All, null, GitIssueSource.MaximumPageSize), cancellationToken).ConfigureAwait(false);
        IReadOnlyList<GitIssueReferenceItem> items = [.. page.Items.Select(item => GitIssueReferenceItem.From(item, repository))];
        // A listing the provider refused is asked again at the next key: it may be a limit that passes.
        if (IsCaching && page.Problem is null)
        {
            Store(_recentPullRequests, key, items);
        }

        return items;
    }

    /// <summary>Queries the issues of a repository for the text typed after <c>#</c>.</summary>
    /// <param name="repository">The repository to query.</param>
    /// <param name="queryText">The typed text; empty lists the most recently updated issues.</param>
    /// <param name="maximumResults">The preferred maximum result count, clamped to 1..100.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The matching issues (never pull or merge requests), most recently updated first.</returns>
    /// <remarks>
    /// An empty query lists recent issues. A query under three characters or made of digits filters the
    /// recent list (number prefix or title text) and adds the exact issue for a number. A query with
    /// whitespace, <c>:</c> or a quote uses the provider's search. Any other word filters the recent list
    /// and adds search results when there are fewer matches than requested. For Azure DevOps the issues
    /// are the work items of the repository's project, and the search matches their titles.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="repository"/> or <paramref name="queryText"/> is null.</exception>
    /// <exception cref="HttpRequestException">The provider could not be reached.</exception>
    /// <exception cref="JsonException">The provider returned a response that is not valid JSON.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled or the request timed out.</exception>
    public async ValueTask<GitIssueLookupResult> QueryAsync(GitRepositoryReference repository, string queryText, int maximumResults, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(queryText);
        var resultLimit = Math.Clamp(maximumResults, 1, GitIssueSource.MaximumPageSize);
        var query = new GitIssueQuery(_client, repository, await GetAuthorizationAsync(repository, cancellationToken).ConfigureAwait(false));
        var issues = await QueryIssuesAsync(query, queryText.Trim(), resultLimit, cancellationToken).ConfigureAwait(false);
        return new GitIssueLookupResult(issues.OrderByDescending(static issue => issue.UpdatedAt).ToArray(), query.FailureStatusCode);
    }

    /// <summary>
    /// Queries one page of the issues and the pull requests of a repository for the text typed after <c>#</c>, the
    /// most recently updated first.
    /// </summary>
    /// <param name="repository">The repository to query.</param>
    /// <param name="queryText">The typed text; empty lists the most recently updated items.</param>
    /// <param name="includeClosed">Whether closed and merged items are listed beside the open ones.</param>
    /// <param name="maximumResults">The preferred size of the page, clamped to 1..100.</param>
    /// <param name="cursor">The <see cref="GitReferencePage.NextCursor"/> of the page before; null for the first page.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The page; an issue or a pull request named by its exact number is listed whatever its state.</returns>
    /// <remarks>
    /// A signed-in GitHub repository is read with one GraphQL request for both kinds, and has following pages. Another
    /// provider, a visitor, or a GitHub that refuses GraphQL is read as <see cref="QueryAsync"/> and
    /// <see cref="QueryPullRequestsAsync"/> read it, both at once: one page of the items they find.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="repository"/> or <paramref name="queryText"/> is null.</exception>
    /// <exception cref="HttpRequestException">The provider could not be reached.</exception>
    /// <exception cref="JsonException">The provider returned a response that is not valid JSON.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled or the request timed out.</exception>
    public async ValueTask<GitReferencePage> QueryReferencesAsync(GitRepositoryReference repository, string queryText, bool includeClosed, int maximumResults, string? cursor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(queryText);
        var limit = Math.Clamp(maximumResults, 1, GitIssueSource.MaximumPageSize);
        var text = queryText.Trim();
        if (repository.Provider == GitRemoteProvider.GitHub)
        {
            var query = new GitIssueQuery(_client, repository, await GetAuthorizationAsync(repository, cancellationToken).ConfigureAwait(false));
            if (query.Identity != "anonymous" && await QueryGitHubReferencesAsync(query, text, includeClosed, limit, cursor, cancellationToken).ConfigureAwait(false) is { } page)
            {
                return page;
            }
        }

        // Only a GraphQL page names a following one.
        if (cursor is not null)
        {
            return new([], null, null);
        }

        var issues = QueryAsync(repository, text, limit, cancellationToken).AsTask();
        var pulls = QueryPullRequestsOrNoneAsync(repository, text, limit, cancellationToken);
        await Task.WhenAll(issues, pulls).ConfigureAwait(false);
        var found = await issues.ConfigureAwait(false);
        return new([.. Merge(found.Issues, await pulls.ConfigureAwait(false)).Where(item => includeClosed || item.IsOpen).Take(limit)], null, found.FailureStatusCode);
    }

    // The pull requests are found beside the issues: a provider that refuses them still shows its issues.
    private async Task<IReadOnlyList<GitIssueReferenceItem>> QueryPullRequestsOrNoneAsync(GitRepositoryReference repository, string text, int limit, CancellationToken cancellationToken)
    {
        try
        {
            return await QueryPullRequestsAsync(repository, text, limit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            GitIssueLog.Log?.Warn(exception, $"{repository.Provider.GetDisplayName()} {repository.FullName}: the pull requests of a # lookup could not be read.");
            return [];
        }
    }

    // Both lists come in the order they are shown in: the one whose next item changed last gives the next row.
    private static List<GitIssueReferenceItem> Merge(IReadOnlyList<GitIssueReferenceItem> issues, IReadOnlyList<GitIssueReferenceItem> pulls)
    {
        var merged = new List<GitIssueReferenceItem>(issues.Count + pulls.Count);
        int issue = 0, pull = 0;
        while (issue < issues.Count || pull < pulls.Count)
        {
            merged.Add(pull >= pulls.Count || issue < issues.Count && issues[issue].UpdatedAt >= pulls[pull].UpdatedAt ? issues[issue++] : pulls[pull++]);
        }

        return merged;
    }

    // Null when GitHub refused the request and left nothing to show: the REST listings are asked instead.
    private async Task<GitReferencePage?> QueryGitHubReferencesAsync(GitIssueQuery query, string text, bool includeClosed, int limit, string? cursor, CancellationToken cancellationToken)
    {
        if (cursor is not null)
        {
            var following = await GitHubReferenceSearch.SearchAsync(query, text.Length == 0 ? null : text, includeClosed, limit, cursor, cancellationToken).ConfigureAwait(false);
            return new(following?.Items ?? [], following?.NextCursor, query.FailureStatusCode);
        }

        if (text.Length == 0)
        {
            return await GetFirstReferencesAsync(query, includeClosed, limit, cancellationToken).ConfigureAwait(false) is { } first
                ? new(first.Items, first.NextCursor, null)
                : null;
        }

        // A number, or one or two letters: the item of that number, and the recent ones whose number or title has what is typed.
        if (ShouldFilterRecentIssues(text))
        {
            var exact = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
                ? GitHubReferenceSearch.GetAsync(query.Fork(), number, cancellationToken)
                : Task.FromResult<GitIssueReferenceItem?>(null);
            var recent = GetFirstReferencesAsync(query, includeClosed, limit, cancellationToken);
            await Task.WhenAll(exact, recent).ConfigureAwait(false);
            if (await recent.ConfigureAwait(false) is not { } first)
            {
                return null;
            }

            IReadOnlyList<GitIssueReferenceItem> named = await exact.ConfigureAwait(false) is { } item ? [item] : [];
            return new(MergeIssueResults(named, FilterRecentIssues(first.Items, text, limit), limit), null, null);
        }

        // Words: the search of GitHub matches whole words, so the recent items whose title has what is typed so far come too.
        var search = query.Fork();
        var searched = GitHubReferenceSearch.SearchAsync(search, text, includeClosed, limit, null, cancellationToken);
        var listed = IsPlainIssueWordQuery(text) ? GetFirstReferencesAsync(query, includeClosed, limit, cancellationToken) : Task.FromResult<GitReferenceFetch?>(new([], null));
        await Task.WhenAll(searched, listed).ConfigureAwait(false);
        if (await listed.ConfigureAwait(false) is not { } local)
        {
            return null;
        }

        var page = await searched.ConfigureAwait(false);
        var matches = MergeIssueResults(FilterRecentIssues(local.Items, text, limit), page?.Items ?? [], 2 * limit);
        if (page is null && matches.Count == 0)
        {
            return null;
        }

        return new([.. matches.OrderByDescending(static item => item.UpdatedAt)], page?.NextCursor, search.FailureStatusCode);
    }

    // The first page of the items of a repository, which every typed text starts from: kept like the other recent lists.
    private async Task<GitReferenceFetch?> GetFirstReferencesAsync(GitIssueQuery query, bool includeClosed, int limit, CancellationToken cancellationToken)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{HostKey(query.Repository)}/{query.Repository.FullName}|{includeClosed}|{limit}");
        if (IsCaching && TryGetCached(_recentReferences, key, out var cached))
        {
            return cached;
        }

        var fetched = await GitHubReferenceSearch.SearchAsync(query, null, includeClosed, limit, null, cancellationToken).ConfigureAwait(false);
        // A refused listing is never retained: the next query asks the provider again.
        if (IsCaching && fetched is { } page)
        {
            Store(_recentReferences, key, page);
        }

        return fetched;
    }

    private bool IsCaching => _cacheDuration > TimeSpan.Zero;

    private async Task<IReadOnlyList<GitIssueReferenceItem>> QueryIssuesAsync(GitIssueQuery query, string text, int resultLimit, CancellationToken cancellationToken)
    {
        var source = GitIssueSource.For(query.Repository.Provider);
        if (string.IsNullOrWhiteSpace(text))
        {
            return FilterRecentIssues(await GetRecentIssuesAsync(source, query, cancellationToken).ConfigureAwait(false), text, resultLimit);
        }

        if (ShouldFilterRecentIssues(text))
        {
            IReadOnlyList<GitIssueReferenceItem> exactMatches = [];
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0)
            {
                exactMatches = await source.GetAsync(query, number, cancellationToken).ConfigureAwait(false);
            }

            var recentMatches = FilterRecentIssues(await GetRecentIssuesAsync(source, query, cancellationToken).ConfigureAwait(false), text, resultLimit);
            return MergeIssueResults(exactMatches, recentMatches, resultLimit);
        }

        if (!IsPlainIssueWordQuery(text))
        {
            return (await source.SearchAsync(query, text, resultLimit, cancellationToken).ConfigureAwait(false)).Issues;
        }

        var localMatches = FilterRecentIssues(await GetRecentIssuesAsync(source, query, cancellationToken).ConfigureAwait(false), text, resultLimit);
        if (localMatches.Count >= resultLimit)
        {
            return localMatches;
        }

        var searchMatches = (await source.SearchAsync(query, text, resultLimit, cancellationToken).ConfigureAwait(false)).Issues;
        return MergeIssueResults(localMatches, searchMatches, resultLimit);
    }

    private static bool ShouldFilterRecentIssues(string query)
        => query.Length < 3 || query.All(char.IsAsciiDigit);

    private static bool IsPlainIssueWordQuery(string query)
    {
        foreach (var ch in query)
        {
            if (char.IsWhiteSpace(ch) || ch is ':' or '"' or '\'')
            {
                return false;
            }
        }

        return true;
    }

    private static IReadOnlyList<GitIssueReferenceItem> FilterRecentIssues(IReadOnlyList<GitIssueReferenceItem> issues, string query, int maximumResults)
    {
        var filtered = issues;
        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = issues
                .Where(issue => IssueMatchesRecentFilter(issue, query))
                .ToArray();
        }

        return filtered.Count <= maximumResults ? filtered : filtered.Take(maximumResults).ToArray();
    }

    private static bool IssueMatchesRecentFilter(GitIssueReferenceItem issue, string query)
        => issue.Number.ToString(CultureInfo.InvariantCulture).StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
            issue.Title.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<GitIssueReferenceItem> MergeIssueResults(IReadOnlyList<GitIssueReferenceItem> primary, IReadOnlyList<GitIssueReferenceItem> secondary, int maximumResults)
    {
        var results = new List<GitIssueReferenceItem>(maximumResults);
        AddIssues(primary);
        AddIssues(secondary);
        return results.ToArray();

        void AddIssues(IReadOnlyList<GitIssueReferenceItem> source)
        {
            foreach (var issue in source)
            {
                if (results.Count >= maximumResults)
                {
                    return;
                }

                if (results.Any(existing => existing.Number == issue.Number && string.Equals(existing.Repository, issue.Repository, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                results.Add(issue);
            }
        }
    }

    // The list every query shape except a provider search starts from: up to 100 recently updated issues.
    private async Task<IReadOnlyList<GitIssueReferenceItem>> GetRecentIssuesAsync(GitIssueSource source, GitIssueQuery query, CancellationToken cancellationToken)
    {
        if (!IsCaching)
        {
            return (await source.ListRecentAsync(query, GitIssueSource.MaximumPageSize, cancellationToken).ConfigureAwait(false)).Issues;
        }

        var key = HostKey(query.Repository) + "/" + query.Repository.FullName;
        if (TryGetCached(_recentIssues, key, out var cached))
        {
            return cached;
        }

        // Concurrent queries (fast typing) wait for the first fetch instead of each requesting the list.
        await _recentIssuesGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetCached(_recentIssues, key, out cached))
            {
                return cached;
            }

            var fetched = await source.ListRecentAsync(query, GitIssueSource.MaximumPageSize, cancellationToken).ConfigureAwait(false);
            if (fetched.Complete)
            {
                // A refused or partial listing is never retained: the next query asks the provider again.
                Store(_recentIssues, key, fetched.Issues);
            }

            return fetched.Issues;
        }
        finally
        {
            _recentIssuesGate.Release();
        }
    }

    // Resolved once per provider host and kept for the cache window, so typing does not run a CLI per
    // keystroke. A missing credential is kept too: a signed-out CLI is not asked again on every key.
    private async ValueTask<AuthenticationHeaderValue?> GetAuthorizationAsync(GitRepositoryReference repository, CancellationToken cancellationToken)
    {
        if (_credentialProvider is null)
        {
            return null; // The client carries its own credentials, if any.
        }

        if (!IsCaching)
        {
            return (await _credentialProvider(repository, cancellationToken).ConfigureAwait(false))?.ToHeader();
        }

        var key = HostKey(repository);
        if (TryGetCached(_credentials, key, out var cached))
        {
            return cached?.ToHeader();
        }

        await _credentialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetCached(_credentials, key, out cached))
            {
                return cached?.ToHeader();
            }

            var credential = await _credentialProvider(repository, cancellationToken).ConfigureAwait(false);
            // A value that cannot be a header is not a credential: stay unauthenticated.
            credential = credential?.ToHeader() is null ? null : credential;
            Store(_credentials, key, credential);
            return credential?.ToHeader();
        }
        finally
        {
            _credentialGate.Release();
        }
    }

    private static string HostKey(GitRepositoryReference repository)
        => repository.Provider + ":" + repository.Host;

    private bool IsFresh(long storedAt)
        => IsCaching && _timeProvider.GetElapsedTime(storedAt) < _cacheDuration;

    private bool TryGetCached<T>(Dictionary<string, CacheEntry<T>> cache, string key, out T value)
    {
        lock (_cacheLock)
        {
            if (cache.TryGetValue(key, out var entry) && IsFresh(entry.StoredAt))
            {
                value = entry.Value;
                return true;
            }
        }

        value = default!;
        return false;
    }

    private void Store<T>(Dictionary<string, CacheEntry<T>> cache, string key, T value)
    {
        lock (_cacheLock)
        {
            if (cache.Count >= MaximumCacheEntries && !cache.ContainsKey(key))
            {
                foreach (var stale in cache.Where(pair => !IsFresh(pair.Value.StoredAt)).Select(static pair => pair.Key).ToArray())
                {
                    cache.Remove(stale);
                }

                if (cache.Count >= MaximumCacheEntries)
                {
                    cache.Clear();
                }
            }

            cache[key] = new CacheEntry<T>(value, _timeProvider.GetTimestamp());
        }
    }

    private static HttpClient Configure(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CodeAlta-Git-Plugin");
        return client;
    }

    // Either token of the space takes precedence over both tokens of the application.
    internal static string? SelectGitHubToken(AgentProcessEnvironment? environment, Func<string, string?> process)
    {
        var github = environment?.Get("GITHUB_TOKEN");
        var gh = environment?.Get("GH_TOKEN");
        if (!string.IsNullOrWhiteSpace(github)) return github.Trim();
        if (!string.IsNullOrWhiteSpace(gh)) return gh.Trim();
        // An explicitly empty variable masks that same variable of the application.
        github ??= process("GITHUB_TOKEN");
        gh ??= process("GH_TOKEN");
        if (!string.IsNullOrWhiteSpace(github)) return github.Trim();
        return string.IsNullOrWhiteSpace(gh) ? null : gh.Trim();
    }

    // The variables glab reads a token from, whatever the host.
    private static readonly string[] GitLabTokenVariables = ["GITLAB_TOKEN", "GITLAB_ACCESS_TOKEN", "OAUTH_TOKEN"];

    // The GitLab token of the variables for a host, without glab. A token goes only to the default host of the same
    // variables: the session's to the host it names, the application's to the host the application names, each else to gitlab.com.
    internal static string? SelectGitLabToken(string host, Func<string, string?>? session, Func<string, string?> process)
        => (session is null ? null : ReadGitLabToken(session, host)) ?? ReadGitLabToken(process, host);

    // The GitLab token of one set of variables when their default host (GITLAB_HOST, else gitlab.com) is the host asked.
    private static string? ReadGitLabToken(Func<string, string?> read, string host)
    {
        var token = new[] { read("GITLAB_TOKEN"), read("GITLAB_ACCESS_TOKEN") }.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();
        if (token is null) return null;
        // A malformed host must not fall back to gitlab.com. The API only serves the HTTPS root, never a
        // different port or a subpath of the same host. Do not discard those parts of the token's scope.
        var configured = new[] { read("GITLAB_HOST"), read("GITLAB_URI"), read("GL_HOST") }
            .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? GitRemoteUrl.GitLabHost;
        var origin = configured.Contains("://", StringComparison.Ordinal) ? configured : "https://" + configured;
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.IsDefaultPort
            && uri.UserInfo.Length == 0 && uri.PathAndQuery == "/" && uri.Fragment.Length == 0
            && string.Equals(host, uri.Host, StringComparison.OrdinalIgnoreCase) ? token : null;
    }

    // A variable of the session is over the one of the application, as for the processes the session starts.
    private static string? ReadEnvironment(AgentProcessEnvironment? environment, params ReadOnlySpan<string> variables)
    {
        foreach (var variable in variables)
        {
            if ((environment?.Get(variable) ?? Environment.GetEnvironmentVariable(variable)) is { } value && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static IReadOnlyCollection<string>? NormalizeHosts(IReadOnlyCollection<string>? hosts)
    {
        if (hosts is null)
        {
            return null;
        }

        var normalized = new List<string>(hosts.Count);
        foreach (var value in hosts)
        {
            if (GitRemoteUrl.TryNormalizeHost(value, out var host))
            {
                normalized.Add(host);
            }
        }

        return normalized;
    }

    /// <summary>
    /// Detects the hosted repository of a folder like <see cref="DetectRepositoryAsync(string, CancellationToken)"/>, with the
    /// self-managed GitLab hosts a session names (<see cref="GitRemoteUrl.ReadGitLabHosts"/>) beside the ones of the application.
    /// </summary>
    internal static ValueTask<GitRepositoryReference?> DetectRepositoryAsync(string? directory, AgentProcessEnvironment environment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return DetectRepositoryAsync(directory, ReadGitRemoteUrlsAsync,
            [.. GitRemoteUrl.ReadGitLabHosts(environment.Get).Union(GitRemoteUrl.ReadGitLabHostsFromEnvironment(), StringComparer.OrdinalIgnoreCase)], cancellationToken);
    }

    private static async ValueTask<GitRepositoryReference?> DetectRepositoryAsync(
        string? directory,
        Func<string, CancellationToken, IAsyncEnumerable<string>> remoteUrlReader,
        IReadOnlyCollection<string> gitLabHosts,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(directory) || !HasGitPath(directory))
        {
            return null;
        }

        await foreach (var remoteUrl in remoteUrlReader(Path.GetFullPath(directory), cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (GitRemoteUrl.TryParse(remoteUrl, gitLabHosts, out var repository))
            {
                return repository;
            }
        }

        return null;
    }

    // `origin` first, then the other remotes in git's order; each is only read when the previous did not match.
    private static async IAsyncEnumerable<string> ReadGitRemoteUrlsAsync(string workingDirectory, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var originUrl in ReadGitRemoteUrlsAsync(workingDirectory, "origin", cancellationToken).ConfigureAwait(false))
        {
            yield return originUrl;
        }

        var remoteNames = await GitCommandLine.GetGitRemoteNamesAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        foreach (var remoteName in remoteNames)
        {
            if (string.Equals(remoteName, "origin", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            await foreach (var remoteUrl in ReadGitRemoteUrlsAsync(workingDirectory, remoteName, cancellationToken).ConfigureAwait(false))
            {
                yield return remoteUrl;
            }
        }
    }

    // The URL of one remote as configured, then, when it did not match, as an insteadOf rule rewrites it: a rule of the
    // user that sends github.com to an SSH host alias does not hide the repository, and a shorthand is still expanded.
    private static async IAsyncEnumerable<string> ReadGitRemoteUrlsAsync(string workingDirectory, string remoteName, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var configured = await GitCommandLine.TryGetConfiguredRemoteUrlAsync(workingDirectory, remoteName, cancellationToken).ConfigureAwait(false);
        if (configured is not null)
        {
            yield return configured;
        }

        var connected = await GitCommandLine.TryGetGitRemoteUrlAsync(workingDirectory, remoteName, cancellationToken).ConfigureAwait(false);
        if (connected is not null && !string.Equals(connected, configured, StringComparison.Ordinal))
        {
            yield return connected;
        }
    }

    private static bool HasGitPath(string directoryPath)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(directoryPath));
        while (directory is not null)
        {
            var dotGit = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
            {
                return true;
            }

            directory = directory.Parent;
        }

        return false;
    }

    private readonly record struct CacheEntry<T>(T Value, long StoredAt);
}

/// <summary>Configures a <see cref="GitIssueLookup"/>.</summary>
public sealed class GitIssueLookupOptions
{
    /// <summary>
    /// Gets how long a detected repository, the recent issue list and resolved credentials are reused.
    /// Zero disables the cache. The default is 60 seconds.
    /// </summary>
    public TimeSpan CacheDuration { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets the clock that ages cache entries, or <see langword="null"/> for the system clock.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>
    /// Gets the reader of a folder's git remote URLs, most preferred first, or <see langword="null"/>
    /// to run git. It is only called for a folder that is inside a git working tree.
    /// </summary>
    public Func<string, CancellationToken, IAsyncEnumerable<string>>? RemoteUrlReader { get; init; }

    /// <summary>
    /// Gets the provider of the credentials sent with the requests for a repository (see
    /// <see cref="GitIssueLookup.ResolveCredentialAsync(GitRepositoryReference, CancellationToken)"/>), or <see langword="null"/> to send only what
    /// the client itself carries. A provider that returns <see langword="null"/> leaves requests
    /// unauthenticated.
    /// </summary>
    public Func<GitRepositoryReference, CancellationToken, ValueTask<GitRemoteCredential?>>? CredentialProvider { get; init; }

    /// <summary>
    /// Gets the self-managed GitLab hosts, beside gitlab.com and hosts named <c>gitlab.*</c>, or
    /// <see langword="null"/> to read them from <c>GITLAB_HOST</c>, <c>GITLAB_URI</c> and <c>GL_HOST</c>.
    /// </summary>
    public IReadOnlyCollection<string>? GitLabHosts { get; init; }
}

/// <summary>The credentials sent to a provider in the <c>Authorization</c> header.</summary>
/// <remarks>The value is a secret: the type has no text form that shows it.</remarks>
public sealed class GitRemoteCredential
{
    private GitRemoteCredential(string scheme, string parameter)
    {
        Scheme = scheme;
        Parameter = parameter;
    }

    /// <summary>Gets the authorization scheme: <c>Bearer</c> or <c>Basic</c>.</summary>
    public string Scheme { get; }

    /// <summary>Gets the secret value that follows the scheme.</summary>
    public string Parameter { get; }

    /// <summary>Creates bearer credentials from an access token.</summary>
    /// <param name="token">The access token.</param>
    /// <returns>The credentials.</returns>
    /// <exception cref="ArgumentException"><paramref name="token"/> is null or blank.</exception>
    public static GitRemoteCredential Bearer(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        return new GitRemoteCredential("Bearer", token.Trim());
    }

    /// <summary>Creates basic credentials, as an Azure DevOps personal access token needs (with an empty user name).</summary>
    /// <param name="userName">The user name; may be empty.</param>
    /// <param name="password">The password or personal access token.</param>
    /// <returns>The credentials.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="userName"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="password"/> is null or blank.</exception>
    public static GitRemoteCredential Basic(string userName, string password)
    {
        ArgumentNullException.ThrowIfNull(userName);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        return new GitRemoteCredential("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(userName + ":" + password.Trim())));
    }

    /// <inheritdoc />
    public override string ToString() => Scheme;

    internal static GitRemoteCredential? TryBearer(string? token)
        => string.IsNullOrWhiteSpace(token) ? null : Bearer(token);

    internal AuthenticationHeaderValue? ToHeader()
    {
        try
        {
            return new AuthenticationHeaderValue(Scheme, Parameter);
        }
        catch (FormatException)
        {
            return null; // A value with a line break or another separator cannot travel in a header.
        }
    }
}

/// <summary>The issues found by one <see cref="GitIssueLookup.QueryAsync"/> call.</summary>
/// <param name="Issues">The matching issues, most recently updated first.</param>
/// <param name="FailureStatusCode">
/// The status of the first request the provider refused (rate limit, missing access, server error), or
/// <see langword="null"/> when every request succeeded. The issues gathered before or beside the
/// refusal are still returned.
/// </param>
public sealed record GitIssueLookupResult(IReadOnlyList<GitIssueReferenceItem> Issues, HttpStatusCode? FailureStatusCode);

/// <summary>One page of the issues and the pull requests found by a <see cref="GitIssueLookup.QueryReferencesAsync"/> call.</summary>
/// <param name="Items">The matching items of the page, most recently updated first.</param>
/// <param name="NextCursor">What asks for the page that follows; <see langword="null"/> when the provider has no more, or gives one page only.</param>
/// <param name="FailureStatusCode">
/// The status of the first request the provider refused, or <see langword="null"/> when every request succeeded. The
/// items gathered beside the refusal are still returned.
/// </param>
public sealed record GitReferencePage(IReadOnlyList<GitIssueReferenceItem> Items, string? NextCursor, HttpStatusCode? FailureStatusCode);
