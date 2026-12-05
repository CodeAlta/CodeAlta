namespace CodeAlta.Catalog;

/// <summary>
/// An archive policy of sessions, as <c>[[sessions.archive_policies]]</c> writes it: the sessions it applies to (those of
/// some labels, or the runs of some automations) and when they are archived (once inactive for some days, beyond the most
/// recent ones, or both). A session is archived, never deleted.
/// </summary>
/// <param name="Labels">The labels for sessions whose sessions it applies to, by their id; a label under one of them counts too.</param>
/// <param name="Automations">The automations whose runs it applies to, by their id or their name.</param>
/// <param name="OlderThan">How long a session stays inactive before it is archived; null for no age.</param>
/// <param name="KeepLast">How many of its sessions, the most recently active, are never archived; null for no such number.</param>
public sealed record SessionArchivePolicy(IReadOnlyList<string> Labels, IReadOnlyList<string> Automations, TimeSpan? OlderThan, int? KeepLast)
{
    /// <summary>The longest age a policy names, in days: ten years.</summary>
    public const int MaximumDays = 3650;

    /// <summary>The most recent sessions a policy keeps at most.</summary>
    public const int MaximumKeepLast = 10_000;

    /// <summary>The most policies one configuration file holds; the others are not read.</summary>
    public const int MaximumPolicies = 64;

    /// <summary>
    /// Reads a policy of a configuration file. A policy that names no label and no automation, or neither an age nor a
    /// number of sessions to keep, would archive what nobody chose: it is not read.
    /// </summary>
    /// <param name="document">The policy as the file writes it.</param>
    /// <param name="policy">The policy read, or <see langword="null"/>.</param>
    /// <param name="problem">What is wrong with it, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the policy can be applied.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is <see langword="null"/>.</exception>
    public static bool TryRead(CodeAltaSessionArchivePolicyDocument document, out SessionArchivePolicy? policy, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(document);
        policy = null;
        var labels = LabelDescriptor.NormalizeIds(document.Labels?.Select(static label => label?.ToLowerInvariant()));
        var automations = (document.Automations ?? []).Where(static name => !string.IsNullOrWhiteSpace(name)).Select(static name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (labels.Count == 0 && automations.Length == 0)
        {
            problem = "An archive policy names the labels (labels = [...]) or the automations (automations = [...]) of the sessions it archives.";
            return false;
        }

        if (document.OlderThanDays is null && document.KeepLast is null)
        {
            problem = "An archive policy says when a session is archived: older_than_days, keep_last, or both.";
            return false;
        }

        if (document.OlderThanDays is { } days && days is < 1 or > MaximumDays)
        {
            problem = $"older_than_days is a number of days from 1 to {MaximumDays}.";
            return false;
        }

        if (document.KeepLast is { } keep && keep is < 1 or > MaximumKeepLast)
        {
            problem = $"keep_last is a number of sessions from 1 to {MaximumKeepLast}.";
            return false;
        }

        problem = null;
        policy = new SessionArchivePolicy(labels, automations, document.OlderThanDays is { } age ? TimeSpan.FromDays(age) : null, document.KeepLast);
        return true;
    }

    /// <summary>Reads the policies of a configuration file: those that can be applied, the first <see cref="MaximumPolicies"/>.</summary>
    /// <param name="documents">The policies as the file writes them; <see langword="null"/> for none.</param>
    /// <returns>The policies read.</returns>
    public static IReadOnlyList<SessionArchivePolicy> ReadAll(IEnumerable<CodeAltaSessionArchivePolicyDocument?>? documents)
        => [.. ReadEntries(documents).Select(static entry => entry.Policy).OfType<SessionArchivePolicy>()];

    /// <summary>
    /// Reads every policy of a configuration file, in the order of the file: the policy that is applied, or why it is not.
    /// </summary>
    /// <param name="documents">The policies as the file writes them; <see langword="null"/> for none.</param>
    /// <returns>One entry per policy of the file.</returns>
    public static IReadOnlyList<SessionArchivePolicyEntry> ReadEntries(IEnumerable<CodeAltaSessionArchivePolicyDocument?>? documents)
    {
        var entries = new List<SessionArchivePolicyEntry>();
        foreach (var document in documents ?? [])
        {
            var written = document ?? new CodeAltaSessionArchivePolicyDocument();
            if (entries.Count >= MaximumPolicies)
                entries.Add(new(written, null, $"A configuration file holds at most {MaximumPolicies} archive policies: this one is not read."));
            else if (TryRead(written, out var policy, out var problem)) entries.Add(new(written, policy, null));
            else entries.Add(new(written, null, problem));
        }

        return entries;
    }

    /// <summary>Writes the policy as a configuration file holds it.</summary>
    /// <returns>The policy of <c>[[sessions.archive_policies]]</c>.</returns>
    public CodeAltaSessionArchivePolicyDocument ToDocument() => new()
    {
        Labels = Labels.Count > 0 ? [.. Labels] : null,
        Automations = Automations.Count > 0 ? [.. Automations] : null,
        OlderThanDays = OlderThan is { } age ? (int)age.TotalDays : null,
        KeepLast = KeepLast,
    };

    /// <summary>Tells whether another policy archives the same sessions at the same time, whatever the order of its names.</summary>
    /// <param name="other">The other policy.</param>
    /// <returns><see langword="true"/> when both name the same labels and automations, the same age and the same number to keep.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="other"/> is <see langword="null"/>.</exception>
    public bool IsSameAs(SessionArchivePolicy other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return OlderThan == other.OlderThan && KeepLast == other.KeepLast
            && Labels.ToHashSet(StringComparer.Ordinal).SetEquals(other.Labels)
            && Automations.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(other.Automations);
    }

    /// <summary>Tells whether two policies are written the same way in a configuration file.</summary>
    /// <param name="left">A policy as a file writes it.</param>
    /// <param name="right">Another one.</param>
    /// <returns><see langword="true"/> when both write the same names in the same order, the same age and the same number to keep.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static bool AreWrittenTheSame(CodeAltaSessionArchivePolicyDocument left, CodeAltaSessionArchivePolicyDocument right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return left.OlderThanDays == right.OlderThanDays && left.KeepLast == right.KeepLast
            && (left.Labels ?? []).SequenceEqual(right.Labels ?? [], StringComparer.Ordinal)
            && (left.Automations ?? []).SequenceEqual(right.Automations ?? [], StringComparer.Ordinal);
    }
}

/// <summary>One policy of a configuration file: as the file writes it, and as it is applied.</summary>
/// <param name="Document">The policy as the file writes it.</param>
/// <param name="Policy">The policy that is applied; <see langword="null"/> when it is not.</param>
/// <param name="Problem">Why it is not applied; <see langword="null"/> when it is.</param>
public sealed record SessionArchivePolicyEntry(CodeAltaSessionArchivePolicyDocument Document, SessionArchivePolicy? Policy, string? Problem);

/// <summary>How a change of the archive policies of a configuration file ended.</summary>
/// <param name="Status">
/// <see cref="Ok"/>; <see cref="Exists"/> for a policy the file already has; <see cref="Full"/> for a file that holds
/// <see cref="SessionArchivePolicy.MaximumPolicies"/> policies; <see cref="NotFound"/> for a policy the file does not have.
/// </param>
/// <param name="Before">The policies of the file before the change.</param>
/// <param name="After">The policies of the file now: those before when nothing changed.</param>
/// <param name="Changed">The policy added or removed, as the file writes it; <see langword="null"/> when nothing changed.</param>
public sealed record SessionArchivePolicyEdit(string Status, IReadOnlyList<SessionArchivePolicyEntry> Before, IReadOnlyList<SessionArchivePolicyEntry> After,
    CodeAltaSessionArchivePolicyDocument? Changed)
{
    /// <summary>The file was changed.</summary>
    public const string Ok = "ok";

    /// <summary>The file already has the policy: nothing was written.</summary>
    public const string Exists = "exists";

    /// <summary>The file holds as many policies as are read: nothing was written.</summary>
    public const string Full = "full";

    /// <summary>The file has no such policy: nothing was written.</summary>
    public const string NotFound = "not_found";
}
