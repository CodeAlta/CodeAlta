using CodeAlta.Fleet.Protocol;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Server.Storage.Sqlite;

// Access control: teams, service identities, grants, owners of resources, transfers, the signed access document and the
// proposals of agents (the migration "access").
public sealed partial class SqliteCoordinatorStore : IAccessStore
{
    private const string TeamColumns = "SELECT id, organization_id, name, runs_member_automations, created_at, created_by_person_id, dissolved_at, version FROM teams";

    private const string GrantColumns = "SELECT id, organization_id, subject_kind, subject_id, capability, scope_kind, scope_id, status, created_at, created_by_person_id, " +
        "expires_at, revoked_at FROM grants";

    private const string OwnerColumns = "SELECT organization_id, resource_kind, resource_id, owner_kind, owner_id, author_person_id, author_session_id, paused, updated_at " +
        "FROM resource_owners";

    private const string TransferColumns = "SELECT id, organization_id, resource_kind, resource_id, from_kind, from_id, to_kind, to_id, state, reason, offered_by_person_id, " +
        "offered_at, decided_by_person_id, decided_at, EXISTS (SELECT 1 FROM transfer_handovers h WHERE h.transfer_id = transfers.id) FROM transfers";

    private const string AccessDocumentColumns = "SELECT organization_id, number, payload, signature, signer_device_id, hash, recorded_at FROM access_documents";

    private const string ProposalColumns = "SELECT id, organization_id, person_id, session_id, kind, summary, payload, state, created_at, decided_by_person_id, decided_at " +
        "FROM access_proposals";

    /// <inheritdoc />
    public ValueTask<AccessSnapshot> ReadAccessAsync(string organizationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        return ReadAsync(connection => new AccessSnapshot(
            QueryList(connection, null, PersonColumns + " FROM people WHERE organization_id = $org ORDER BY created_at, id", ReadPerson, ("$org", organizationId)),
            QueryList(connection, null, TeamColumns + " WHERE organization_id = $org ORDER BY name, id", ReadTeam, ("$org", organizationId)),
            QueryList(connection, null, "SELECT m.team_id, m.person_id, m.role, m.added_at FROM team_members m JOIN teams t ON t.id = m.team_id WHERE t.organization_id = $org " +
                "ORDER BY m.team_id, m.added_at", static reader => new TeamMemberRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2), FromTime(reader.GetInt64(3))),
                ("$org", organizationId)),
            QueryList(connection, null, GrantColumns + " WHERE organization_id = $org AND status <> $revoked ORDER BY created_at, id", ReadGrant, ("$org", organizationId),
                ("$revoked", FleetGrantStatuses.Revoked)),
            QueryList(connection, null, "SELECT id, organization_id, name, owner_kind, owner_id, enabled, created_at, created_by_person_id FROM service_identities " +
                "WHERE organization_id = $org ORDER BY name, id", static reader => new ServiceIdentityRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), reader.GetInt64(5) != 0, FromTime(reader.GetInt64(6)), reader.GetString(7)), ("$org", organizationId)),
            QueryList(connection, null, OwnerColumns + " WHERE organization_id = $org", ReadOwner, ("$org", organizationId))), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> AddPersonAsync(PersonRecord person, EnrollmentTokenRecord invitation, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(person);
        ArgumentNullException.ThrowIfNull(invitation);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            if (NameTaken(connection, transaction, person.OrganizationId, person.Id, person.DisplayName)) return false;
            InsertPerson(connection, transaction, person);
            InsertInvitation(connection, transaction, invitation);
            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken);
    }

    private static void InsertInvitation(SqliteConnection connection, SqliteTransaction transaction, EnrollmentTokenRecord invitation)
    {
        Execute(connection, transaction,
            "INSERT INTO enrollment_tokens (id, organization_id, token_hash, label, owner_person_id, created_by_device_id, created_at, expires_at, used_at, used_by_device_id) " +
            "VALUES ($id, $org, $hash, $label, $owner, $by, $created, $expires, NULL, NULL)",
            ("$id", invitation.Id), ("$org", invitation.OrganizationId), ("$hash", invitation.TokenHash), ("$label", invitation.Label), ("$owner", invitation.OwnerPersonId),
            ("$by", invitation.CreatedByDeviceId), ("$created", ToTime(invitation.CreatedAt)), ("$expires", ToTime(invitation.ExpiresAt)));
    }

    // Serialize the case-insensitive check with the write. SQLite NOCASE folds only ASCII.
    private static bool NameTaken(SqliteConnection connection, SqliteTransaction transaction, string organizationId, string personId, string displayName)
    {
        using var command = Create(connection, transaction, "SELECT display_name FROM people WHERE organization_id = $org AND id <> $id AND status = $active",
            ("$org", organizationId), ("$id", personId), ("$active", FleetPersonStatuses.Active));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (string.Equals(reader.GetString(0), displayName, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // Only the person whose role and name the caller checked may be changed or named in the audit.
    private static bool Unchanged(SqliteConnection connection, SqliteTransaction transaction, PersonRecord person)
        => QuerySingle(connection, transaction, PersonColumns + " FROM people WHERE id = $id AND organization_id = $org", ReadPerson,
            ("$id", person.Id), ("$org", person.OrganizationId)) == person;

    // Refusing a pending device leaves the invitation replaceable. Revoking a device that was approved does not.
    private const string ReplaceableInvitations =
        "SELECT t.owner_person_id, t.expires_at, t.used_at FROM enrollment_tokens t JOIN people p ON p.id = t.owner_person_id " +
        "WHERE p.organization_id = $org AND p.status = $active AND t.rowid IN " +
        "(SELECT MAX(rowid) FROM enrollment_tokens WHERE organization_id = $org AND label = $label GROUP BY owner_person_id) " +
        "AND NOT EXISTS (SELECT 1 FROM devices d WHERE d.owner_person_id = p.id AND (d.status <> $revoked OR d.approved_at IS NOT NULL))";

    /// <inheritdoc />
    public ValueTask<IReadOnlyDictionary<string, DateTimeOffset?>> ListReplaceableInvitationsAsync(string organizationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        return ReadAsync<IReadOnlyDictionary<string, DateTimeOffset?>>(connection => QueryList(connection, null, ReplaceableInvitations,
                static reader => (Person: reader.GetString(0), ExpiresAt: reader.IsDBNull(2) ? FromTime(reader.GetInt64(1)) : (DateTimeOffset?)null),
                ("$org", organizationId), ("$label", EnrollmentTokenRecord.InvitationLabel), ("$active", FleetPersonStatuses.Active), ("$revoked", DeviceStatuses.Revoked))
            .ToDictionary(static row => row.Person, static row => row.ExpiresAt, StringComparer.Ordinal), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> ReplaceInvitationAsync(PersonRecord person, EnrollmentTokenRecord invitation, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(person);
        ArgumentNullException.ThrowIfNull(invitation);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            if (person.Id != invitation.OwnerPersonId || person.OrganizationId != invitation.OrganizationId || !Unchanged(connection, transaction, person)) return false;
            using var eligible = Create(connection, transaction, ReplaceableInvitations + " AND p.id = $person",
                ("$org", person.OrganizationId), ("$label", EnrollmentTokenRecord.InvitationLabel), ("$active", FleetPersonStatuses.Active),
                ("$revoked", DeviceStatuses.Revoked), ("$person", person.Id));
            if (eligible.ExecuteScalar() is null) return false;
            // Expiring at the request time would still admit an enrollment that read the clock before this write.
            Execute(connection, transaction, "DELETE FROM enrollment_tokens WHERE organization_id = $org AND owner_person_id = $person AND label = $label AND used_at IS NULL",
                ("$org", person.OrganizationId), ("$person", person.Id), ("$label", EnrollmentTokenRecord.InvitationLabel));
            InsertInvitation(connection, transaction, invitation);
            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken);
    }

    // Where a person is named by id: a person found in none of them never joined and holds nothing, so that deleting them
    // hands nothing over and leaves no row pointing to nobody. A table that names people must be added here.
    private static readonly (string Table, string Column)[] PersonReferences =
    [
        ("devices", "owner_person_id"), ("metadata_keys", "person_id"), ("recovery_keys", "person_id"), ("logins", "person_id"), ("passkeys", "person_id"),
        ("fleet_secrets", "owner_person_id"), ("fleet_secrets", "set_by_person_id"), ("fleet_environments", "owner_person_id"), ("automations", "owner_person_id"),
        ("budgets", "owner_person_id"), ("hooks", "owner_person_id"), ("sessions", "person_id"),
        ("teams", "created_by_person_id"), ("team_members", "person_id"), ("service_identities", "owner_id"), ("service_identities", "created_by_person_id"),
        ("grants", "subject_id"), ("grants", "created_by_person_id"), ("resource_owners", "owner_id"), ("resource_owners", "author_person_id"),
        ("transfers", "from_id"), ("transfers", "to_id"), ("transfers", "offered_by_person_id"), ("transfers", "decided_by_person_id"),
        ("access_proposals", "person_id"), ("access_proposals", "decided_by_person_id"), ("oncall_rotations", "updated_by_person_id"),
        ("scope_providers", "owner_id"), ("scope_providers", "updated_by_person_id"),
    ];

    // The JSON that may name a person: the signed access documents, the approvers of environments, on-call rotations, the
    // proposals of agents. Ids are quoted there.
    private static readonly (string Table, string Column)[] PersonMentions =
        [("access_documents", "payload"), ("fleet_environments", "payload"), ("oncall_rotations", "people"), ("access_proposals", "payload")];

    /// <inheritdoc />
    public ValueTask<bool> DeletePersonAsync(PersonRecord person, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(person);
        var organizationId = person.OrganizationId;
        var personId = person.Id;
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            if (!Unchanged(connection, transaction, person)) return false;
            if (PersonReferences.Any(reference => CountWhere(connection, transaction, reference.Table, reference.Column, personId) > 0)) return false;
            var quoted = $"\"{personId}\"";
            foreach (var (table, column) in PersonMentions)
            {
                using var mentions = Create(connection, transaction, $"SELECT COUNT(*) FROM {table} WHERE organization_id = $org AND instr({column}, $quoted) > 0",
                    ("$org", organizationId), ("$quoted", quoted));
                if (mentions.ExecuteScalar() is long count && count > 0) return false;
            }
            // Their invitations and the notifications addressed to them go with them: nobody else reads them.
            Execute(connection, transaction, "DELETE FROM enrollment_tokens WHERE organization_id = $org AND owner_person_id = $id", ("$org", organizationId), ("$id", personId));
            Execute(connection, transaction, "DELETE FROM notifications WHERE organization_id = $org AND person_id = $id", ("$org", organizationId), ("$id", personId));
            if (Execute(connection, transaction, "DELETE FROM people WHERE id = $id AND organization_id = $org", ("$id", personId), ("$org", organizationId)) == 0) return false;
            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> RenamePersonAsync(PersonRecord person, string displayName, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(person);
        var organizationId = person.OrganizationId;
        var personId = person.Id;
        ArgumentException.ThrowIfNullOrEmpty(displayName);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            if (!Unchanged(connection, transaction, person) || NameTaken(connection, transaction, organizationId, personId, displayName)) return false;
            if (Execute(connection, transaction, "UPDATE people SET display_name = $name WHERE id = $id AND organization_id = $org",
                    ("$name", displayName), ("$id", personId), ("$org", organizationId)) == 0)
                return false;
            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<RoleChangeOutcome> SetPersonRoleAsync(string organizationId, string personId, string role, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        ArgumentException.ThrowIfNullOrEmpty(personId);
        ArgumentException.ThrowIfNullOrEmpty(role);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            var person = QuerySingle(connection, transaction, PersonColumns + " FROM people WHERE id = $id AND organization_id = $org", ReadPerson,
                ("$id", personId), ("$org", organizationId));
            if (person is null) return RoleChangeOutcome.NotFound;
            if (person.Role == PersonRoles.Owner && role != PersonRoles.Owner && person.IsActive && ActiveOwners(connection, transaction, organizationId) <= 1)
                return RoleChangeOutcome.LastOwner;
            Execute(connection, transaction, "UPDATE people SET role = $role WHERE id = $id", ("$role", role), ("$id", personId));
            AppendAudit(connection, transaction, audit);
            return RoleChangeOutcome.Changed;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> ApplyGroupRoleAsync(PersonRecord person, string role, AuditEntry audit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(person);
        ArgumentNullException.ThrowIfNull(audit);
        if (!person.IsActive || person.Role == PersonRoles.Owner || role == PersonRoles.Owner || role == person.Role) return ValueTask.FromResult(false);
        return WriteAsync((connection, transaction) =>
        {
            // A promotion to owner or suspension since the token was read wins over the group mapping.
            if (Execute(connection, transaction, "UPDATE people SET role = $role WHERE id = $id AND organization_id = $org AND role = $before AND status = $status",
                    ("$role", role), ("$id", person.Id), ("$org", person.OrganizationId), ("$before", person.Role), ("$status", person.Status)) == 0) return false;
            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<RoleChangeOutcome> SuspendPersonAsync(string organizationId, string personId, DateTimeOffset now, IReadOnlyList<TransferRecord> transfers,
        IReadOnlyList<ResourceOwnerRecord> owners, IReadOnlyList<AuditEntry> audit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        ArgumentException.ThrowIfNullOrEmpty(personId);
        ArgumentNullException.ThrowIfNull(transfers);
        ArgumentNullException.ThrowIfNull(owners);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            var person = QuerySingle(connection, transaction, PersonColumns + " FROM people WHERE id = $id AND organization_id = $org", ReadPerson,
                ("$id", personId), ("$org", organizationId));
            if (person is null) return RoleChangeOutcome.NotFound;
            if (person.Role == PersonRoles.Owner && person.IsActive && ActiveOwners(connection, transaction, organizationId) <= 1) return RoleChangeOutcome.LastOwner;
            Execute(connection, transaction, "UPDATE people SET status = $status, suspended_at = $at WHERE id = $id",
                ("$status", FleetPersonStatuses.Suspended), ("$at", ToTime(now)), ("$id", personId));
            // A person removed instead of deleted must not be able to enroll with their outstanding code.
            Execute(connection, transaction, "DELETE FROM enrollment_tokens WHERE organization_id = $org AND owner_person_id = $id AND used_at IS NULL",
                ("$org", organizationId), ("$id", personId));
            // Their teams raise their versions: the next signed document says they left.
            Execute(connection, transaction, "UPDATE teams SET version = version + 1 WHERE id IN (SELECT team_id FROM team_members WHERE person_id = $id)", ("$id", personId));
            Execute(connection, transaction, "DELETE FROM team_members WHERE person_id = $id", ("$id", personId));
            Execute(connection, transaction, "DELETE FROM grant_keys WHERE grant_id IN (SELECT id FROM grants WHERE organization_id = $org AND subject_kind = $person " +
                "AND subject_id = $id) OR device_id IN (SELECT id FROM devices WHERE owner_person_id = $id)", ("$org", organizationId), ("$person", FleetPrincipalKinds.Person),
                ("$id", personId));
            Execute(connection, transaction, "UPDATE grants SET status = $revoked, revoked_at = $at WHERE organization_id = $org AND subject_kind = $person AND subject_id = $id " +
                "AND status <> $revoked", ("$revoked", FleetGrantStatuses.Revoked), ("$at", ToTime(now)), ("$org", organizationId), ("$person", FleetPrincipalKinds.Person),
                ("$id", personId));
            // An offer they made or were made ends with them.
            Execute(connection, transaction, "UPDATE transfers SET state = $cancelled, decided_at = $at WHERE organization_id = $org AND state = $offered " +
                "AND ((from_kind = $person AND from_id = $id) OR (to_kind = $person AND to_id = $id))", ("$cancelled", FleetTransferStates.Cancelled), ("$at", ToTime(now)),
                ("$org", organizationId), ("$offered", FleetTransferStates.Offered), ("$person", FleetPrincipalKinds.Person), ("$id", personId));
            foreach (var transfer in transfers) InsertTransfer(connection, transaction, transfer);
            foreach (var owner in owners) UpsertOwner(connection, transaction, owner);
            foreach (var entry in audit) AppendAudit(connection, transaction, entry);
            return RoleChangeOutcome.Changed;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> PutTeamAsync(TeamRecord team, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(team);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            var held = QuerySingle(connection, transaction, TeamColumns + " WHERE id = $id", ReadTeam, ("$id", team.Id));
            if (held is null ? team.Version != 1 : held.OrganizationId != team.OrganizationId || held.Version != team.Version - 1) return false;
            Execute(connection, transaction,
                "INSERT INTO teams (id, organization_id, name, runs_member_automations, created_at, created_by_person_id, dissolved_at, version) " +
                "VALUES ($id, $org, $name, $runs, $created, $by, $dissolved, $version) ON CONFLICT (id) DO UPDATE SET name = excluded.name, " +
                "runs_member_automations = excluded.runs_member_automations, dissolved_at = excluded.dissolved_at, version = excluded.version",
                ("$id", team.Id), ("$org", team.OrganizationId), ("$name", team.Name), ("$runs", team.RunsMemberAutomations ? 1L : 0L), ("$created", ToTime(team.CreatedAt)),
                ("$by", team.CreatedByPersonId), ("$dissolved", ToNullableTime(team.DissolvedAt)), ("$version", team.Version));
            if (team.DissolvedAt is not null) Execute(connection, transaction, "DELETE FROM team_members WHERE team_id = $id", ("$id", team.Id));
            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> SetTeamMemberAsync(string teamId, string personId, string? role, DateTimeOffset now, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(teamId);
        ArgumentException.ThrowIfNullOrEmpty(personId);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            var held = QuerySingle(connection, transaction, "SELECT role FROM team_members WHERE team_id = $team AND person_id = $person", static reader => reader.GetString(0),
                ("$team", teamId), ("$person", personId));
            if (held == role) return false;
            if (role is null)
            {
                Execute(connection, transaction, "DELETE FROM team_members WHERE team_id = $team AND person_id = $person", ("$team", teamId), ("$person", personId));
            }
            else
            {
                Execute(connection, transaction, "INSERT INTO team_members (team_id, person_id, role, added_at) VALUES ($team, $person, $role, $at) " +
                    "ON CONFLICT (team_id, person_id) DO UPDATE SET role = excluded.role", ("$team", teamId), ("$person", personId), ("$role", role), ("$at", ToTime(now)));
            }

            Execute(connection, transaction, "UPDATE teams SET version = version + 1 WHERE id = $team", ("$team", teamId));
            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask PutServiceIdentityAsync(ServiceIdentityRecord identity, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(audit);
        return new ValueTask(WriteAsync((connection, transaction) =>
        {
            Execute(connection, transaction,
                "INSERT INTO service_identities (id, organization_id, name, owner_kind, owner_id, enabled, created_at, created_by_person_id) " +
                "VALUES ($id, $org, $name, $kind, $owner, $enabled, $created, $by) ON CONFLICT (id) DO UPDATE SET name = excluded.name, enabled = excluded.enabled",
                ("$id", identity.Id), ("$org", identity.OrganizationId), ("$name", identity.Name), ("$kind", identity.OwnerKind), ("$owner", identity.OwnerId),
                ("$enabled", identity.Enabled ? 1L : 0L), ("$created", ToTime(identity.CreatedAt)), ("$by", identity.CreatedByPersonId));
            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken).AsTask());
    }

    /// <inheritdoc />
    public ValueTask AddGrantAsync(GrantRecord grant, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentNullException.ThrowIfNull(audit);
        return new ValueTask(WriteAsync((connection, transaction) =>
        {
            Execute(connection, transaction,
                "INSERT INTO grants (id, organization_id, subject_kind, subject_id, capability, scope_kind, scope_id, status, created_at, created_by_person_id, expires_at, revoked_at) " +
                "VALUES ($id, $org, $sk, $sid, $cap, $scope, $scopeId, $status, $created, $by, $expires, NULL)",
                ("$id", grant.Id), ("$org", grant.OrganizationId), ("$sk", grant.SubjectKind), ("$sid", grant.SubjectId), ("$cap", grant.Capability),
                ("$scope", grant.ScopeKind), ("$scopeId", grant.ScopeId), ("$status", grant.Status), ("$created", ToTime(grant.CreatedAt)), ("$by", grant.CreatedByPersonId),
                ("$expires", ToNullableTime(grant.ExpiresAt)));
            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken).AsTask());
    }

    /// <inheritdoc />
    public ValueTask<GrantRecord?> SetGrantStatusAsync(string grantId, string expected, string status, DateTimeOffset at, AuditEntry audit,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(grantId);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            var changed = Execute(connection, transaction, "UPDATE grants SET status = $status, revoked_at = $revokedAt WHERE id = $id AND status = $expected",
                ("$status", status), ("$revokedAt", status == FleetGrantStatuses.Revoked ? ToTime(at) : null), ("$id", grantId), ("$expected", expected));
            if (changed == 0) return null;
            if (status == FleetGrantStatuses.Revoked) Execute(connection, transaction, "DELETE FROM grant_keys WHERE grant_id = $id", ("$id", grantId));
            AppendAudit(connection, transaction, audit);
            return QuerySingle(connection, transaction, GrantColumns + " WHERE id = $id", ReadGrant, ("$id", grantId));
        }, cancellationToken);
    }

    private const string ScopeProviderColumns = "SELECT p.id, p.organization_id, p.owner_kind, p.owner_id, p.name, p.type, p.endpoint, p.models, p.version, p.sealed, " +
        "p.updated_by_person_id, p.updated_at FROM scope_providers p";

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<(ScopeProviderRecord Provider, IReadOnlyList<string> Machines)>> ListScopeProvidersAsync(string organizationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        return ReadAsync<IReadOnlyList<(ScopeProviderRecord, IReadOnlyList<string>)>>(connection =>
        {
            var providers = QueryList(connection, null, ScopeProviderColumns + " WHERE p.organization_id = $org ORDER BY p.name, p.id", ReadScopeProvider, ("$org", organizationId));
            var keys = QueryList(connection, null, "SELECT k.provider_id, k.device_id FROM scope_provider_keys k JOIN scope_providers p ON p.id = k.provider_id " +
                "WHERE p.organization_id = $org ORDER BY k.device_id", static reader => (reader.GetString(0), reader.GetString(1)), ("$org", organizationId))
                .ToLookup(static key => key.Item1, static key => key.Item2);
            return [.. providers.Select(provider => (provider, (IReadOnlyList<string>)[.. keys[provider.Id]]))];
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> PutScopeProviderAsync(ScopeProviderRecord provider, IReadOnlyList<(string DeviceId, string Wrapped)> wraps, AuditEntry audit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(wraps);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            var held = QuerySingle(connection, transaction, ScopeProviderColumns + " WHERE p.id = $id", ReadScopeProvider, ("$id", provider.Id));
            // Never another organization's, never moved to another owner, never replaced by a version that is not newer.
            if (held is not null && (held.OrganizationId != provider.OrganizationId || held.OwnerKind != provider.OwnerKind || held.OwnerId != provider.OwnerId
                    || held.Version >= provider.Version))
                return false;
            Execute(connection, transaction, "INSERT INTO scope_providers (id, organization_id, owner_kind, owner_id, name, type, endpoint, models, version, sealed, " +
                "updated_by_person_id, updated_at) VALUES ($id, $org, $kind, $owner, $name, $type, $endpoint, $models, $version, $sealed, $by, $at) " +
                "ON CONFLICT (id) DO UPDATE SET owner_kind = excluded.owner_kind, owner_id = excluded.owner_id, name = excluded.name, type = excluded.type, " +
                "endpoint = excluded.endpoint, models = excluded.models, version = excluded.version, sealed = excluded.sealed, " +
                "updated_by_person_id = excluded.updated_by_person_id, updated_at = excluded.updated_at",
                ("$id", provider.Id), ("$org", provider.OrganizationId), ("$kind", provider.OwnerKind), ("$owner", provider.OwnerId), ("$name", provider.Name),
                ("$type", provider.Type), ("$endpoint", provider.Endpoint), ("$models", provider.Models), ("$version", provider.Version), ("$sealed", provider.Sealed),
                ("$by", provider.UpdatedByPersonId), ("$at", ToTime(provider.UpdatedAt)));
            Execute(connection, transaction, "DELETE FROM scope_provider_keys WHERE provider_id = $id", ("$id", provider.Id));
            foreach (var (deviceId, wrapped) in wraps)
            {
                Execute(connection, transaction, "INSERT INTO scope_provider_keys (provider_id, device_id, wrapped) VALUES ($id, $device, $wrapped)",
                    ("$id", provider.Id), ("$device", deviceId), ("$wrapped", wrapped));
            }

            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteScopeProviderAsync(string organizationId, string providerId, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        ArgumentException.ThrowIfNullOrEmpty(providerId);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            Execute(connection, transaction, "DELETE FROM scope_provider_keys WHERE provider_id IN (SELECT id FROM scope_providers WHERE id = $id AND organization_id = $org)",
                ("$id", providerId), ("$org", organizationId));
            var deleted = Execute(connection, transaction, "DELETE FROM scope_providers WHERE id = $id AND organization_id = $org", ("$id", providerId), ("$org", organizationId));
            if (deleted > 0) AppendAudit(connection, transaction, audit);
            return deleted > 0;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<(ScopeProviderRecord Provider, string Wrapped)>> ListScopeProviderKeysAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        return ReadAsync(connection => QueryList(connection, null, ScopeProviderColumns.Replace(" FROM scope_providers p", ", k.wrapped FROM scope_providers p", StringComparison.Ordinal) +
            " JOIN scope_provider_keys k ON k.provider_id = p.id WHERE k.device_id = $device ORDER BY p.id",
            static reader => (ReadScopeProvider(reader), reader.GetString(12)), ("$device", deviceId)), cancellationToken);
    }

    private static ScopeProviderRecord ReadScopeProvider(SqliteDataReader reader)
        => new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), GetNullableString(reader, 6),
            reader.GetString(7), reader.GetInt64(8), reader.GetString(9), reader.GetString(10), FromTime(reader.GetInt64(11)));

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<(string GrantId, string DeviceId)>> ListGrantKeyDevicesAsync(string organizationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        return ReadAsync(connection => QueryList(connection, null,
            "SELECT k.grant_id, k.device_id FROM grant_keys k JOIN grants g ON g.id = k.grant_id WHERE g.organization_id = $org ORDER BY k.grant_id, k.device_id",
            static reader => (reader.GetString(0), reader.GetString(1)), ("$org", organizationId)), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<GrantRecord?> ActivateGrantKeysAsync(string grantId, string sealedText, IReadOnlyList<(string DeviceId, string Wrapped)> wraps, DateTimeOffset at,
        AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(grantId);
        ArgumentNullException.ThrowIfNull(sealedText);
        ArgumentNullException.ThrowIfNull(wraps);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            // Waiting for its keys, or keyed again for the devices of its grantee now: the copies given replace those held.
            var changed = Execute(connection, transaction, "UPDATE grants SET status = $active WHERE id = $id AND status IN ($pending, $active)",
                ("$active", FleetGrantStatuses.Active), ("$id", grantId), ("$pending", FleetGrantStatuses.PendingKeys));
            if (changed == 0) return null;
            Execute(connection, transaction, "DELETE FROM grant_keys WHERE grant_id = $grant", ("$grant", grantId));
            foreach (var (deviceId, wrapped) in wraps)
            {
                Execute(connection, transaction, "INSERT INTO grant_keys (grant_id, device_id, sealed, wrapped, created_at) VALUES ($grant, $device, $sealed, $wrapped, $at) " +
                    "ON CONFLICT (grant_id, device_id) DO UPDATE SET sealed = excluded.sealed, wrapped = excluded.wrapped, created_at = excluded.created_at",
                    ("$grant", grantId), ("$device", deviceId), ("$sealed", sealedText), ("$wrapped", wrapped), ("$at", ToTime(at)));
            }

            AppendAudit(connection, transaction, audit);
            return QuerySingle(connection, transaction, GrantColumns + " WHERE id = $id", ReadGrant, ("$id", grantId));
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<(string GrantId, string? ScopeId, string Sealed, string Wrapped)>> ListGrantKeysAsync(string deviceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        return ReadAsync(connection => QueryList(connection, null,
            "SELECT k.grant_id, g.scope_id, k.sealed, k.wrapped FROM grant_keys k JOIN grants g ON g.id = k.grant_id WHERE k.device_id = $device AND g.status = $active",
            static reader => (reader.GetString(0), GetNullableString(reader, 1), reader.GetString(2), reader.GetString(3)), ("$device", deviceId),
            ("$active", FleetGrantStatuses.Active)), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask PutResourceOwnerAsync(ResourceOwnerRecord owner, AuditEntry? audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return new ValueTask(WriteAsync((connection, transaction) =>
        {
            UpsertOwner(connection, transaction, owner);
            if (audit is not null) AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken).AsTask());
    }

    /// <inheritdoc />
    public ValueTask<bool> OfferTransferAsync(TransferRecord transfer, AuditEntry audit, CancellationToken cancellationToken = default)
        => OfferTransferAsync(transfer, null, [], audit, cancellationToken);

    /// <inheritdoc />
    public ValueTask<(string Sealed, string Wrapped)?> GetTransferHandoverAsync(string transferId, string deviceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(transferId);
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        return ReadAsync(connection => QuerySingle<(string, string)?>(connection, null, "SELECT sealed, wrapped FROM transfer_handovers WHERE transfer_id = $id AND device_id = $device",
            static reader => (reader.GetString(0), reader.GetString(1)), ("$id", transferId), ("$device", deviceId)), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> OfferTransferAsync(TransferRecord transfer, string? sealedText, IReadOnlyList<(string DeviceId, string Wrapped)> wraps, AuditEntry audit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        ArgumentNullException.ThrowIfNull(wraps);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            var open = QuerySingle(connection, transaction, "SELECT id FROM transfers WHERE organization_id = $org AND resource_kind = $kind AND resource_id = $id AND state = $offered",
                static reader => reader.GetString(0), ("$org", transfer.OrganizationId), ("$kind", transfer.ResourceKind), ("$id", transfer.ResourceId),
                ("$offered", FleetTransferStates.Offered));
            if (open is not null) return false;
            InsertTransfer(connection, transaction, transfer);
            if (sealedText is not null)
            {
                foreach (var (deviceId, wrapped) in wraps)
                {
                    Execute(connection, transaction, "INSERT INTO transfer_handovers (transfer_id, device_id, sealed, wrapped) VALUES ($id, $device, $sealed, $wrapped)",
                        ("$id", transfer.Id), ("$device", deviceId), ("$sealed", sealedText), ("$wrapped", wrapped));
                }
            }

            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<TransferRecord?> DecideTransferAsync(string transferId, string state, string personId, DateTimeOffset at, ResourceOwnerRecord? owner, AuditEntry audit,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(transferId);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            var changed = Execute(connection, transaction,
                "UPDATE transfers SET state = $state, decided_by_person_id = $by, decided_at = $at WHERE id = $id AND state = $offered",
                ("$state", state), ("$by", personId), ("$at", ToTime(at)), ("$id", transferId), ("$offered", FleetTransferStates.Offered));
            if (changed == 0) return null;
            // A hand-over goes with an offer taken; one declined or cancelled takes it away.
            if (state != FleetTransferStates.Accepted) Execute(connection, transaction, "DELETE FROM transfer_handovers WHERE transfer_id = $id", ("$id", transferId));
            if (owner is not null) UpsertOwner(connection, transaction, owner);
            AppendAudit(connection, transaction, audit);
            return QuerySingle(connection, transaction, TransferColumns + " WHERE id = $id", ReadTransfer, ("$id", transferId));
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<TransferRecord?> GetTransferAsync(string transferId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(transferId);
        return ReadAsync(connection => QuerySingle(connection, null, TransferColumns + " WHERE id = $id", ReadTransfer, ("$id", transferId)), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<TransferRecord>> ListTransfersAsync(string organizationId, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        return ReadAsync(connection => QueryList(connection, null, TransferColumns + " WHERE organization_id = $org ORDER BY offered_at DESC, id LIMIT $limit", ReadTransfer,
            ("$org", organizationId), ("$limit", (long)Math.Max(1, limit))), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AccessDocumentRecord>> ListAccessDocumentsAsync(string organizationId, long afterNumber, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        return ReadAsync(connection => QueryList(connection, null, AccessDocumentColumns + " WHERE organization_id = $org AND number > $after ORDER BY number",
            ReadAccessDocument, ("$org", organizationId), ("$after", Math.Max(0, afterNumber))), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> AppendAccessDocumentAsync(AccessDocumentRecord document, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            var last = QuerySingle(connection, transaction, "SELECT MAX(number) FROM access_documents WHERE organization_id = $org",
                static reader => reader.IsDBNull(0) ? 0L : reader.GetInt64(0), ("$org", document.OrganizationId));
            if (last != document.Number - 1) return false;
            Execute(connection, transaction,
                "INSERT INTO access_documents (organization_id, number, payload, signature, signer_device_id, hash, recorded_at) " +
                "VALUES ($org, $number, $payload, $signature, $signer, $hash, $at)",
                ("$org", document.OrganizationId), ("$number", document.Number), ("$payload", document.Payload), ("$signature", document.Signature),
                ("$signer", document.SignerDeviceId), ("$hash", document.Hash), ("$at", ToTime(document.RecordedAt)));
            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask AddProposalAsync(AccessProposalRecord proposal, AuditEntry audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(audit);
        return new ValueTask(WriteAsync((connection, transaction) =>
        {
            Execute(connection, transaction,
                "INSERT INTO access_proposals (id, organization_id, person_id, session_id, kind, summary, payload, state, created_at, decided_by_person_id, decided_at) " +
                "VALUES ($id, $org, $person, $session, $kind, $summary, $payload, $state, $created, NULL, NULL)",
                ("$id", proposal.Id), ("$org", proposal.OrganizationId), ("$person", proposal.PersonId), ("$session", proposal.SessionId), ("$kind", proposal.Kind),
                ("$summary", proposal.Summary), ("$payload", proposal.Payload), ("$state", proposal.State), ("$created", ToTime(proposal.CreatedAt)));
            AppendAudit(connection, transaction, audit);
            return true;
        }, cancellationToken).AsTask());
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AccessProposalRecord>> ListProposalsAsync(string organizationId, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        return ReadAsync(connection => QueryList(connection, null, ProposalColumns + " WHERE organization_id = $org ORDER BY created_at DESC, id LIMIT $limit", ReadProposal,
            ("$org", organizationId), ("$limit", (long)Math.Max(1, limit))), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<AccessProposalRecord?> DecideProposalAsync(string proposalId, string state, string personId, DateTimeOffset at, AuditEntry audit,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(proposalId);
        ArgumentNullException.ThrowIfNull(audit);
        return WriteAsync((connection, transaction) =>
        {
            var changed = Execute(connection, transaction,
                "UPDATE access_proposals SET state = $state, decided_by_person_id = $by, decided_at = $at WHERE id = $id AND state = $open",
                ("$state", state), ("$by", personId), ("$at", ToTime(at)), ("$id", proposalId), ("$open", Fleet.Protocol.Api.FleetAccessProposalStates.Open));
            if (changed == 0) return null;
            AppendAudit(connection, transaction, audit);
            return QuerySingle(connection, transaction, ProposalColumns + " WHERE id = $id", ReadProposal, ("$id", proposalId));
        }, cancellationToken);
    }

    private static long ActiveOwners(SqliteConnection connection, SqliteTransaction transaction, string organizationId)
        => QuerySingle(connection, transaction, "SELECT COUNT(*) FROM people WHERE organization_id = $org AND role = $owner AND status = $active",
            static reader => reader.GetInt64(0), ("$org", organizationId), ("$owner", PersonRoles.Owner), ("$active", FleetPersonStatuses.Active));

    private static void InsertTransfer(SqliteConnection connection, SqliteTransaction transaction, TransferRecord transfer)
        => Execute(connection, transaction,
            "INSERT INTO transfers (id, organization_id, resource_kind, resource_id, from_kind, from_id, to_kind, to_id, state, reason, offered_by_person_id, offered_at, " +
            "decided_by_person_id, decided_at) VALUES ($id, $org, $rk, $rid, $fk, $fid, $tk, $tid, $state, $reason, $by, $at, $decidedBy, $decidedAt)",
            ("$id", transfer.Id), ("$org", transfer.OrganizationId), ("$rk", transfer.ResourceKind), ("$rid", transfer.ResourceId), ("$fk", transfer.FromKind),
            ("$fid", transfer.FromId), ("$tk", transfer.ToKind), ("$tid", transfer.ToId), ("$state", transfer.State), ("$reason", transfer.Reason),
            ("$by", transfer.OfferedByPersonId), ("$at", ToTime(transfer.OfferedAt)), ("$decidedBy", transfer.DecidedByPersonId), ("$decidedAt", ToNullableTime(transfer.DecidedAt)));

    private static void UpsertOwner(SqliteConnection connection, SqliteTransaction transaction, ResourceOwnerRecord owner)
        => Execute(connection, transaction,
            "INSERT INTO resource_owners (organization_id, resource_kind, resource_id, owner_kind, owner_id, author_person_id, author_session_id, paused, updated_at) " +
            "VALUES ($org, $kind, $id, $ok, $oid, $author, $session, $paused, $at) ON CONFLICT (organization_id, resource_kind, resource_id) DO UPDATE SET " +
            "owner_kind = excluded.owner_kind, owner_id = excluded.owner_id, author_person_id = COALESCE(resource_owners.author_person_id, excluded.author_person_id), " +
            "author_session_id = COALESCE(resource_owners.author_session_id, excluded.author_session_id), paused = excluded.paused, updated_at = excluded.updated_at",
            ("$org", owner.OrganizationId), ("$kind", owner.ResourceKind), ("$id", owner.ResourceId), ("$ok", owner.OwnerKind), ("$oid", owner.OwnerId),
            ("$author", owner.AuthorPersonId), ("$session", owner.AuthorSessionId), ("$paused", owner.Paused ? 1L : 0L), ("$at", ToTime(owner.UpdatedAt)));

    private static TeamRecord ReadTeam(SqliteDataReader reader)
        => new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3) != 0, FromTime(reader.GetInt64(4)), reader.GetString(5),
            GetNullableTime(reader, 6), reader.GetInt64(7));

    private static GrantRecord ReadGrant(SqliteDataReader reader)
        => new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), GetNullableString(reader, 6),
            reader.GetString(7), FromTime(reader.GetInt64(8)), reader.GetString(9), GetNullableTime(reader, 10), GetNullableTime(reader, 11));

    private static ResourceOwnerRecord ReadOwner(SqliteDataReader reader)
        => new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), GetNullableString(reader, 5),
            GetNullableString(reader, 6), reader.GetInt64(7) != 0, FromTime(reader.GetInt64(8)));

    private static TransferRecord ReadTransfer(SqliteDataReader reader)
        => new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
            reader.GetString(7), reader.GetString(8), reader.GetString(9), reader.GetString(10), FromTime(reader.GetInt64(11)), GetNullableString(reader, 12),
            GetNullableTime(reader, 13)) { HasHandover = reader.GetInt64(14) != 0 };

    private static AccessDocumentRecord ReadAccessDocument(SqliteDataReader reader)
        => new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), FromTime(reader.GetInt64(6)));

    private static AccessProposalRecord ReadProposal(SqliteDataReader reader)
        => new(reader.GetString(0), reader.GetString(1), reader.GetString(2), GetNullableString(reader, 3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
            reader.GetString(7), FromTime(reader.GetInt64(8)), GetNullableString(reader, 9), GetNullableTime(reader, 10));
}
