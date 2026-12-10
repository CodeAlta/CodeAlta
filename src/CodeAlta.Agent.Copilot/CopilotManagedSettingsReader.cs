using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace CodeAlta.Agent.Copilot;

/// <summary>
/// Asks the Copilot runtime for the enterprise managed settings that apply to GitHub accounts, through the Copilot SDK
/// (<c>managedSettings.resolve</c>), the way GitHub offers it to the applications that embed Copilot. The runtime runs
/// only while it answers, in a home of its own: it never reads or writes the sign-in or the settings of the user's own
/// Copilot CLI, and it is given the GitHub token of a provider of CodeAlta.
/// </summary>
public sealed class CopilotManagedSettingsReader
{
    /// <summary>The name CodeAlta gives itself to the managed-settings service of GitHub.</summary>
    public const string ClientName = "CodeAlta";

    private readonly string _executable;
    private readonly string _home;
    private readonly string? _preview;

    /// <summary>Initializes a new instance of the <see cref="CopilotManagedSettingsReader"/> class.</summary>
    /// <param name="executable">The runtime's entry point (<see cref="CopilotRuntimeInstallation.Executable"/>).</param>
    /// <param name="home">The folder the runtime keeps its state in (<c>COPILOT_HOME</c>), its cache of policies included.</param>
    /// <exception cref="ArgumentException">An argument is blank.</exception>
    public CopilotManagedSettingsReader(string executable, string home)
        : this(executable, home, preview: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CopilotManagedSettingsReader"/> class that gives, for every account, what
    /// the runtime would enforce for a document of managed settings given as the policy of the organization
    /// (<c>managedSettings.compose</c>): the check of the developer instance, without an enterprise.
    /// </summary>
    /// <param name="executable">The runtime's entry point.</param>
    /// <param name="home">The folder the runtime keeps its state in.</param>
    /// <param name="preview">A <c>managed-settings.json</c> taken as the server policy of every account; null to resolve them.</param>
    /// <exception cref="ArgumentException">The entry point or the home is blank.</exception>
    public CopilotManagedSettingsReader(string executable, string home, string? preview)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(home);
        _executable = executable;
        _home = home;
        _preview = string.IsNullOrWhiteSpace(preview) ? null : preview;
    }

    /// <summary>
    /// Resolves the managed settings of each GitHub token, and those of the computer alone when none is given. The cache
    /// of the runtime's own home is cleared first: an answer that is not <see cref="CopilotManagedSettings.FailClosed"/>
    /// then comes from a live fetch, never from a policy the runtime kept, and CodeAlta keeps its own for when GitHub
    /// cannot be reached. A token that cannot be resolved, or that the runtime resolves to no account, gives settings
    /// marked <see cref="CopilotManagedSettings.FailClosed"/> with the reason, without failing the other tokens.
    /// </summary>
    /// <param name="gitHubTokens">The github.com tokens; empty for the computer alone. Tokens from other hosts require the host overload.</param>
    /// <param name="cancellationToken">Stops the reading and the runtime.</param>
    /// <returns>The settings of each token, in the same order, or the one of the computer when no token is given.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="gitHubTokens"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The runtime could not be started, or refused a request.</exception>
    /// <exception cref="OperationCanceledException">The reading was canceled.</exception>
    public Task<IReadOnlyList<CopilotManagedSettings>> ReadAsync(IReadOnlyList<string> gitHubTokens, CancellationToken cancellationToken)
        => ReadAsync(CopilotDirectAuthUtilities.PublicHost, gitHubTokens, cancellationToken);

    /// <summary>Resolves settings for tokens issued by one GitHub origin, in a runtime and cache bound to that host.</summary>
    /// <param name="gitHubHost">The issuer's HTTPS origin or host name (github.com for public GitHub).</param>
    /// <param name="gitHubTokens">Only tokens for that origin; empty to resolve the computer's settings.</param>
    /// <param name="cancellationToken">Stops the reading and the runtime.</param>
    /// <returns>One result per token in order, or a single device result if none are supplied.</returns>
    /// <exception cref="ArgumentException">The host or a token is blank.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="gitHubTokens"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The origin is invalid or the runtime cannot answer.</exception>
    /// <exception cref="OperationCanceledException">The reading was canceled.</exception>
    public async Task<IReadOnlyList<CopilotManagedSettings>> ReadAsync(string gitHubHost, IReadOnlyList<string> gitHubTokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gitHubTokens);
        var options = CreateClientOptions(gitHubHost);
        var client = new CopilotClient(options);
        await using (client.ConfigureAwait(false))
        {
            await client.StartAsync(cancellationToken).ConfigureAwait(false);
            // A policy the runtime kept could stand in for a failed fetch without saying so in its answer: none is kept.
            await client.Rpc.ManagedSettings.ClearCacheAsync(cancellationToken).ConfigureAwait(false);
            var settings = new List<CopilotManagedSettings>(Math.Max(1, gitHubTokens.Count));
            // The document of a check is added to what the accounts resolve, never in their place: it only narrows.
            CopilotManagedSettings? preview = null;
            if (_preview is { } path)
            {
                using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));
                preview = CopilotManagedSettings.From(await client.Rpc.ManagedSettings.ComposeAsync(
                    [new ManagedSettingsComposeLayer { Source = ManagedSettingsChannel.Server, Settings = document.RootElement.Clone() }], cancellationToken).ConfigureAwait(false));
            }

            if (gitHubTokens.Count == 0)
            {
                var request = new ManagedSettingsResolveRequest { ClientName = ClientName };
                settings.Add(CopilotManagedSettings.From(await client.Rpc.ManagedSettings.ResolveAsync(request, cancellationToken).ConfigureAwait(false)));
            }

            foreach (var token in gitHubTokens)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(token, nameof(gitHubTokens));
                try
                {
                    var request = new ManagedSettingsResolveRequest { ClientName = ClientName, GitHubToken = token.Trim() };
                    var resolved = CopilotManagedSettings.From(await client.Rpc.ManagedSettings.ResolveAsync(request, cancellationToken).ConfigureAwait(false));
                    // Without an account, only the computer was read: the policy of the account is not known.
                    settings.Add(resolved.Account is null ? resolved with { FailClosed = true, Diagnostics = [.. resolved.Diagnostics, "The account of a token could not be resolved."] } : resolved);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // An expired token of one provider does not keep the policies of the others from applying.
                    settings.Add(new CopilotManagedSettings { FailClosed = true, Diagnostics = [$"The policy of an account could not be read: {exception.Message}"] });
                }
            }

            return preview is null ? settings : [.. settings.Select(resolved => resolved.Strictest(preview))];
        }
    }

    internal CopilotClientOptions CreateClientOptions(string gitHubHost)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gitHubHost);
        var host = CopilotDirectAuthUtilities.NormalizeGitHubHost(gitHubHost);
        var home = Directory.CreateDirectory(Path.Combine(_home, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(host))))).FullName;

        // SDK 2.0.11 passes a replacement environment. Runtime 1.0.124 resolves both the token and the
        // server policy using COPILOT_GH_HOST; COPILOT_DEBUG_GITHUB_API_URL overrides even that origin.
        // Forward only system, transport and trust settings, never ambient auth or endpoint overrides.
        var environment = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        {
            ["COPILOT_GH_HOST"] = host,
            ["COPILOT_TELEMETRY_DISABLED"] = "true",
        };
        foreach (var name in (string[])["PATH", "HOME", "USERPROFILE", "SystemRoot", "ProgramData", "TEMP", "TMP", "TMPDIR",
            "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "all_proxy", "no_proxy",
            "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS"])
        {
            if (Environment.GetEnvironmentVariable(name) is { } value) environment[name] = value;
        }
        return new CopilotClientOptions
        {
            Mode = CopilotClientMode.Empty,
            Runtime = RuntimeConnection.ForSpawnedStdio(path: _executable, environment: environment, workingDirectory: home, baseDirectory: home),
            GitHub = new ClientGitHubOptions { UseLoggedInUser = false },
        };
    }
}
