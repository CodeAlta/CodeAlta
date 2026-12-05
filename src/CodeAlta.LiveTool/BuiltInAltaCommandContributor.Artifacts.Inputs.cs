using CodeAlta.Artifacts;
using XenoAtom.CommandLine;

namespace CodeAlta.LiveTool;

internal sealed partial class BuiltInAltaCommandContributor
{
    private static Command CreateArtifactInputsCommand(AltaCommandContext context)
    {
        var group = Group("inputs", "Inspect, preview, bind, update and detach typed input artifacts materialized under `inputs/<slot>/`.");

        string? listRef = null;
        var list = Leaf("list", "List the declared input slots, pinned bindings, payload digests and upstream drift status of an artifact.");
        list.Add("<ref>", "Consumer artifact id, key, project id or slug, or folder path.", value => listRef = value);
        list.Add(async (_, _) => await HandleArtifactInputsListAsync(context, listRef).ConfigureAwait(false));
        group.Add(list);

        string? previewRef = null, previewSlot = null, previewProvider = null, previewKey = null, previewProtocol = null;
        var preview = Leaf("preview", "Preview binding or updating an input slot without writing files: shows added/changed/removed files, digests and warnings.");
        preview.Add("<ref>", "Consumer artifact id, key, project id or slug, or folder path.", value => previewRef = value);
        preview.Add("<slot>", "Input slot name declared by the consumer's type (e.g. `theme`, `partner`, `dataset`).", value => previewSlot = value);
        preview.Add("<provider>?", "Optional provider artifact ref; omitted previews updating the currently bound upstream provider.", value => previewProvider = value);
        preview.Add("key=", "Instance mount key for multi-instance slots.", value => previewKey = value);
        preview.Add("protocol=", "Protocol id to negotiate (defaults to the first compatible protocol).", value => previewProtocol = value);
        preview.Add(async (_, _) => await HandleArtifactInputsPreviewAsync(context, previewRef, previewSlot, previewProvider, previewKey, previewProtocol).ConfigureAwait(false));
        group.Add(preview);

        string? bindRef = null, bindSlot = null, bindProvider = null, bindKey = null, bindProtocol = null, bindRevision = null;
        var bind = Leaf("bind", "Atomically materialize a provider artifact's projection into `inputs/<key>/` and pin it in `artifact.json`.");
        bind.Add("<ref>", "Consumer artifact id, key, project id or slug, or folder path.", value => bindRef = value);
        bind.Add("<slot>", "Input slot name declared by the consumer's type.", value => bindSlot = value);
        bind.Add("<provider>", "Provider artifact id, key, project id or slug, or folder path.", value => bindProvider = value);
        bind.Add("key=", "Instance mount key for multi-instance slots.", value => bindKey = value);
        bind.Add("protocol=", "Protocol id to negotiate (defaults to the first compatible protocol).", value => bindProtocol = value);
        bind.Add("expected-revision=", "The consumer revision read with `alta artifact show`: refused when it changed since.", value => bindRevision = value);
        bind.Add(async (_, _) => await HandleArtifactInputsBindAsync(context, bindRef, bindSlot, bindProvider, bindKey, bindProtocol, bindRevision).ConfigureAwait(false));
        group.Add(bind);

        string? updateRef = null, updateSlot = null, updateKey = null, updateRevision = null;
        var update = Leaf("update", "Refresh a pinned input binding from its resolved upstream provider artifact.");
        update.Add("<ref>", "Consumer artifact id, key, project id or slug, or folder path.", value => updateRef = value);
        update.Add("<slot>", "Input slot name to update.", value => updateSlot = value);
        update.Add("key=", "Instance mount key when the slot has multiple bindings.", value => updateKey = value);
        update.Add("expected-revision=", "The consumer revision read with `alta artifact show`: refused when it changed since.", value => updateRevision = value);
        update.Add(async (_, _) => await HandleArtifactInputsUpdateAsync(context, updateRef, updateSlot, updateKey, updateRevision).ConfigureAwait(false));
        group.Add(update);

        string? detachRef = null, detachSlot = null, detachKey = null, detachRevision = null;
        var detach = Leaf("detach", "Remove an optional input binding and its materialized `inputs/<key>/` folder. Required slots cannot be detached.");
        detach.Add("<ref>", "Consumer artifact id, key, project id or slug, or folder path.", value => detachRef = value);
        detach.Add("<slot>", "Input slot name to detach.", value => detachSlot = value);
        detach.Add("key=", "Instance mount key when the slot has multiple bindings.", value => detachKey = value);
        detach.Add("expected-revision=", "The consumer revision read with `alta artifact show`: refused when it changed since.", value => detachRevision = value);
        detach.Add(async (_, _) => await HandleArtifactInputsDetachAsync(context, detachRef, detachSlot, detachKey, detachRevision).ConfigureAwait(false));
        group.Add(detach);

        AddHelpText(group,
            "Bindings materialize validated, data-only files under `inputs/<key>/` and pin their deterministic SHA-256 content digest in `artifact.json`.",
            "Editing a provider artifact never silently mutates bound consumers; run `preview` and `update` to refresh a pin.",
            "Examples: `alta artifact inputs list q4-report`; `alta artifact inputs bind q4-report theme brand-ds`; `alta artifact inputs update q4-report theme`.");
        return group;
    }

    private static async Task<(IReadOnlyList<ArtifactInputBindingRequest> Requests, int ExitCode)> ResolveCreateUsesAsync(
        AltaCommandContext context, List<string> specs, string commandPath)
    {
        if (specs.Count == 0) return ([], AltaExitCodes.Success);
        var requests = new List<ArtifactInputBindingRequest>(specs.Count);
        foreach (var raw in specs)
        {
            var eq = raw.IndexOf('=');
            if (eq <= 0 || eq == raw.Length - 1)
            {
                return ([], UsageError(context, "usage.invalidUse",
                    $"Invalid `--use` value '{raw}': expected `<slot>=<provider-ref>` or `<slot>:<key>=<provider-ref>`.", commandPath));
            }

            var left = raw[..eq].Trim();
            var providerRef = raw[(eq + 1)..].Trim();
            string slot;
            string? key = null;
            var colon = left.IndexOf(':');
            if (colon >= 0)
            {
                slot = left[..colon].Trim();
                key = left[(colon + 1)..].Trim();
                if (string.IsNullOrEmpty(slot) || string.IsNullOrEmpty(key))
                {
                    return ([], UsageError(context, "usage.invalidUse",
                        $"Invalid `--use` slot specification '{left}': expected `<slot>` or `<slot>:<key>`.", commandPath));
                }
            }
            else
            {
                slot = left;
            }

            var (provider, _, providerExit) = await ResolveArtifactAsync(context, providerRef, commandPath).ConfigureAwait(false);
            if (provider is null) return ([], providerExit);
            requests.Add(new ArtifactInputBindingRequest
            {
                Slot = slot,
                Key = key,
                ProviderFolder = provider.Folder,
                ProviderProject = provider.Repository?.Slug ?? provider.Repository?.Id,
                ProviderKey = provider.Key,
                ProviderProjectPath = provider.Scope,
            });
        }

        return (requests, AltaExitCodes.Success);
    }

    private static async ValueTask<int> HandleArtifactInputsListAsync(AltaCommandContext context, string? reference)
    {
        const string CommandPath = "alta artifact inputs list";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        try
        {
            var refs = CreateReferenceService(context, artifacts, caller);
            var slots = await refs.GetInputStatusesAsync(target.Folder, target.Repository?.ProjectPath ?? target.Scope, context.CancellationToken).ConfigureAwait(false);
            foreach (var slot in slots)
            {
                AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["type"] = "alta.artifact.inputSlot",
                    ["version"] = 1,
                    ["correlationId"] = context.CorrelationId,
                    ["slot"] = slot.Slot,
                    ["displayName"] = slot.DisplayName,
                    ["description"] = slot.Description,
                    ["required"] = slot.Required,
                    ["maxCount"] = slot.MaxCount,
                    ["accepts"] = slot.Accepts,
                    ["bindings"] = slot.Bindings.Select(static status => new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["slot"] = status.Binding.Slot,
                        ["key"] = status.Binding.EffectiveKey,
                        ["protocol"] = status.Binding.Protocol,
                        ["policy"] = status.Binding.Policy,
                        ["providerId"] = status.Binding.Source?.Id,
                        ["providerName"] = status.ProviderTitle ?? status.Binding.Source?.Name,
                        ["providerProject"] = status.ProviderProjectSlug ?? status.Binding.Source?.Project,
                        ["providerKey"] = status.ProviderKey ?? status.Binding.Source?.Key,
                        ["mountPath"] = status.Binding.Lock?.Path,
                        ["pinnedDigest"] = status.Binding.Lock?.Digest,
                        ["release"] = status.Binding.Lock?.Release,
                        ["state"] = BindingStateName(status.State),
                        ["hasUpstreamUpdate"] = status.HasUpstreamUpdate,
                        ["upstreamDigest"] = status.UpstreamDigest,
                        ["upstreamFolder"] = status.UpstreamFolder,
                    }).ToArray(),
                });
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.inputs.summary",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["path"] = target.Folder,
                ["slotCount"] = slots.Count,
                ["bindingCount"] = slots.Sum(static s => s.Bindings.Count),
                ["updatesAvailable"] = slots.Sum(static s => s.Bindings.Count(static b => b.HasUpstreamUpdate)),
            });
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactInputsPreviewAsync(
        AltaCommandContext context, string? reference, string? slotRef, string? providerRef, string? keyRef, string? protocolRef)
    {
        const string CommandPath = "alta artifact inputs preview";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (NormalizeOptionalText(slotRef) is not { } slot)
            return UsageError(context, "usage.missingSlot", "An input slot name is required.", CommandPath);

        try
        {
            string providerFolder;
            string? providerProject = null;
            string? providerKey = null;
            string? providerScope = null;
            var key = NormalizeOptionalText(keyRef);
            var protocol = NormalizeOptionalText(protocolRef);

            if (NormalizeOptionalText(providerRef) is { } explicitProvider)
            {
                var (provider, _, providerExit) = await ResolveArtifactAsync(context, explicitProvider, CommandPath).ConfigureAwait(false);
                if (provider is null) return providerExit;
                providerFolder = provider.Folder;
                providerProject = provider.Repository?.Slug ?? provider.Repository?.Id;
                providerKey = provider.Key;
                providerScope = provider.Scope;
            }
            else
            {
                var snapshot = artifacts.Open(target.Folder, target.Scope);
                var existing = (snapshot.Manifest.Manifest?.Uses ?? [])
                    .Where(b => string.Equals(b.Slot, slot, StringComparison.Ordinal) && (key is null || string.Equals(b.EffectiveKey, key, StringComparison.Ordinal)))
                    .ToArray();
                if (existing.Length == 0)
                    return NotFound(context, "artifact.inputNotFound", $"No input is bound in slot `{slot}`. Pass `<provider>` to preview binding a new provider.");
                if (existing.Length > 1)
                    return UsageError(context, "usage.ambiguousInput", $"Slot `{slot}` has {existing.Length} bindings: specify `--key`.", CommandPath);
                var refs = CreateReferenceService(context, artifacts, caller);
                var resolved = await refs.ResolveProviderAsync(existing[0].Source, target.Repository?.ProjectPath ?? target.Scope, context.CancellationToken).ConfigureAwait(false);
                if (resolved.Ambiguous)
                    return UsageError(context, "artifact.inputAmbiguous", $"Multiple artifacts match provider `{existing[0].Source?.Id}`. Pass an explicit `<provider>` ref.", CommandPath);
                if (resolved.Provider is not { } upstream)
                    return NotFound(context, "artifact.providerNotFound", $"The upstream provider `{existing[0].Source?.Name ?? existing[0].Source?.Id}` was not found.");
                providerFolder = upstream.Folder;
                providerProject = upstream.ProjectSlug ?? upstream.ProjectId;
                providerKey = upstream.Key;
                providerScope = upstream.ProjectPath;
                key ??= existing[0].Key;
                protocol ??= existing[0].Protocol;
            }

            var preview = await artifacts.PreviewInputAsync(target.Folder, new ArtifactInputBindingRequest
            {
                Slot = slot,
                Key = key,
                Protocol = protocol,
                ProviderFolder = providerFolder,
                ProviderProject = providerProject,
                ProviderKey = providerKey,
                ProviderProjectPath = providerScope,
            }, target.Scope, context.CancellationToken).ConfigureAwait(false);

            AltaJsonlWriter.WriteRecord(context.Stdout, PreviewRecord(context, "alta.artifact.inputPreview", target, preview));
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactInputsBindAsync(
        AltaCommandContext context, string? reference, string? slotRef, string? providerRef, string? keyRef, string? protocolRef, string? expectedRevision)
    {
        const string CommandPath = "alta artifact inputs bind";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (RefuseArtifactChange(context, caller, target.Folder, "bind an input on an artifact") is { } refused) return refused;
        if (NormalizeOptionalText(slotRef) is not { } slot)
            return UsageError(context, "usage.missingSlot", "An input slot name is required.", CommandPath);
        if (NormalizeOptionalText(providerRef) is not { } providerText)
            return UsageError(context, "usage.missingProvider", "A provider artifact reference is required.", CommandPath);

        var (provider, _, providerExit) = await ResolveArtifactAsync(context, providerText, CommandPath).ConfigureAwait(false);
        if (provider is null) return providerExit;

        try
        {
            var outcome = await artifacts.BindInputAsync(target.Folder, new ArtifactInputBindingRequest
            {
                Slot = slot,
                Key = NormalizeOptionalText(keyRef),
                Protocol = NormalizeOptionalText(protocolRef),
                ProviderFolder = provider.Folder,
                ProviderProject = provider.Repository?.Slug ?? provider.Repository?.Id,
                ProviderKey = provider.Key,
                ProviderProjectPath = provider.Scope,
            }, NormalizeOptionalText(expectedRevision), target.Scope, context.CancellationToken).ConfigureAwait(false);

            var record = PreviewRecord(context, "alta.artifact.inputBound", target, outcome.Preview);
            record["revision"] = outcome.Artifact.Revision;
            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            NotifyArtifactsChanged(context);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactInputsUpdateAsync(
        AltaCommandContext context, string? reference, string? slotRef, string? keyRef, string? expectedRevision)
    {
        const string CommandPath = "alta artifact inputs update";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (RefuseArtifactChange(context, caller, target.Folder, "update an input on an artifact") is { } refused) return refused;
        if (NormalizeOptionalText(slotRef) is not { } slot)
            return UsageError(context, "usage.missingSlot", "An input slot name is required.", CommandPath);

        try
        {
            var refs = CreateReferenceService(context, artifacts, caller);
            var outcome = await refs.UpdateInputAsync(target.Folder, slot, NormalizeOptionalText(keyRef), NormalizeOptionalText(expectedRevision), target.Repository?.ProjectPath ?? target.Scope, context.CancellationToken).ConfigureAwait(false);
            var record = PreviewRecord(context, "alta.artifact.inputUpdated", target, outcome.Preview);
            record["revision"] = outcome.Artifact.Revision;
            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            NotifyArtifactsChanged(context);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactInputsDetachAsync(
        AltaCommandContext context, string? reference, string? slotRef, string? keyRef, string? expectedRevision)
    {
        const string CommandPath = "alta artifact inputs detach";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (RefuseArtifactChange(context, caller, target.Folder, "detach an input from an artifact") is { } refused) return refused;
        if (NormalizeOptionalText(slotRef) is not { } slot)
            return UsageError(context, "usage.missingSlot", "An input slot name is required.", CommandPath);

        try
        {
            var (artifact, detached) = await artifacts.DetachInputAsync(target.Folder, slot, NormalizeOptionalText(keyRef), NormalizeOptionalText(expectedRevision), target.Scope, context.CancellationToken).ConfigureAwait(false);
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.inputDetached",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["path"] = target.Folder,
                ["revision"] = artifact.Revision,
                ["slot"] = detached.Slot,
                ["key"] = detached.EffectiveKey,
                ["providerId"] = detached.Source?.Id,
                ["providerName"] = detached.Source?.Name,
            });
            NotifyArtifactsChanged(context);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static ArtifactReferenceService CreateReferenceService(AltaCommandContext context, ArtifactService artifacts, ArtifactCaller caller)
        => new(artifacts, async token =>
        {
            var targets = await ListArtifactTargetsAsync(context, caller).ConfigureAwait(false);
            var list = new List<ArtifactProviderCandidate>(targets.Count);
            foreach (var t in targets)
            {
                token.ThrowIfCancellationRequested();
                // Real CodeAlta project artifacts only (never installed/external copies or scratch drafts).
                if (t.Installed || t.Scratch || t.Project is { Archived: true }) continue;
                var read = ManifestOf(t.Folder);
                if (read.Manifest is not { Id: { Length: > 0 } id, Type: { Length: > 0 } typeId } manifest || read.State == ArtifactManifestState.Invalid) continue;
                var type = artifacts.GetTypes(t.Scope).FirstOrDefault(reg => string.Equals(reg.Contribution.Id, typeId, StringComparison.Ordinal));
                var offered = type?.Contribution.OfferedProtocols.Select(static p => p.Protocol).ToArray() ?? [];
                list.Add(new(
                    Folder: t.Folder,
                    Id: id,
                    Title: manifest.Card?.Title ?? t.Key ?? id,
                    Description: manifest.Card?.Description,
                    Type: typeId,
                    Key: t.Key,
                    ProjectId: t.Repository?.Id,
                    ProjectSlug: t.Repository?.Slug,
                    ProjectName: t.Repository?.DisplayName,
                    ProjectPath: t.Repository?.ProjectPath,
                    SameProject: false,
                    OfferedProtocols: offered,
                    Color: manifest.Card?.Color,
                    Icon: manifest.Card?.Icon));
            }

            return list;
        });

    private static object?[] UsesRecords(IReadOnlyList<ArtifactInputBinding> uses)
        => [.. uses.Select(static binding => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["slot"] = binding.Slot,
            ["key"] = binding.EffectiveKey,
            ["protocol"] = binding.Protocol,
            ["policy"] = binding.Policy,
            ["source"] = binding.Source is null ? null : new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = binding.Source.Id,
                ["name"] = binding.Source.Name,
                ["project"] = binding.Source.Project,
                ["key"] = binding.Source.Key,
            },
            ["lock"] = binding.Lock is null ? null : new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["digest"] = binding.Lock.Digest,
                ["path"] = binding.Lock.Path,
                ["release"] = binding.Lock.Release,
            },
        })];

    private static Dictionary<string, object?> PreviewRecord(AltaCommandContext context, string type, ArtifactTarget target, ArtifactInputPreview preview)
        => new(StringComparer.Ordinal)
        {
            ["type"] = type,
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["path"] = target.Folder,
            ["slot"] = preview.Slot,
            ["key"] = preview.Key,
            ["protocol"] = preview.Protocol,
            ["mountPath"] = preview.MountPath,
            ["providerId"] = preview.ProviderId,
            ["providerName"] = preview.ProviderName,
            ["currentDigest"] = preview.CurrentDigest,
            ["newDigest"] = preview.NewDigest,
            ["hasChanges"] = preview.HasChanges,
            ["added"] = preview.Added,
            ["changed"] = preview.Changed,
            ["removed"] = preview.Removed,
            ["projectedBytes"] = preview.ProjectedBytes,
            ["release"] = preview.Release,
            ["warnings"] = preview.Warnings,
        };

    private static string BindingStateName(ArtifactInputBindingState state) => state switch
    {
        ArtifactInputBindingState.Pinned => "pinned",
        ArtifactInputBindingState.UpstreamChanged => "upstreamChanged",
        ArtifactInputBindingState.ProviderMissing => "providerMissing",
        ArtifactInputBindingState.AmbiguousProvider => "ambiguousProvider",
        ArtifactInputBindingState.MissingMount => "missingMount",
        ArtifactInputBindingState.DigestMismatch => "digestMismatch",
        _ => "unknown",
    };
}
