using System.Text;
using System.Text.Json;
using CodeAlta.Catalog;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Artifacts;

/// <summary>Where a copy of an artifact is kept, as the catalog tells them apart.</summary>
public static class ArtifactCatalogScopes
{
    /// <summary>A folder of a repository that its project map declares.</summary>
    public const string Repository = "repo";

    /// <summary>An artifact installed in a project from outside, under <c>.alta/artifacts/</c>.</summary>
    public const string Installed = "installed";

    /// <summary>An artifact installed for the user, outside any project.</summary>
    public const string Global = "global";

    /// <summary>The work of a session that was not kept yet.</summary>
    public const string Scratch = "scratch";
}

/// <summary>What the catalog knows of one copy of an artifact: what its card shows, and where it is.</summary>
public sealed record ArtifactCatalogItem
{
    /// <summary>Gets what names this copy among all: the full path of its folder.</summary>
    public required string LocationKey { get; init; }

    /// <summary>Gets the id of its manifest; null when the manifest could not be read.</summary>
    public string? ArtifactId { get; init; }

    /// <summary>Gets the id of the project that holds it; null for none.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Gets the name of that project, which a search also finds it by.</summary>
    public string? ProjectName { get; init; }

    /// <summary>Gets the id it has as a sub-project of that project; null when the catalog of projects does not list it.</summary>
    public string? SubProjectId { get; init; }

    /// <summary>Gets its key in the map of its project; null for none.</summary>
    public string? Key { get; init; }

    /// <summary>Gets where it is kept: one of <see cref="ArtifactCatalogScopes"/>.</summary>
    public string Scope { get; init; } = ArtifactCatalogScopes.Repository;

    /// <summary>Gets the id of the store that holds it.</summary>
    public string StoreId { get; init; } = "folder";

    /// <summary>Gets the folder it is in on this computer; null for a copy that is only in a store.</summary>
    public string? LocalPath { get; init; }

    /// <summary>Gets the id of its type.</summary>
    public string? Type { get; init; }

    /// <summary>Gets the version of its type.</summary>
    public int TypeVersion { get; init; }

    /// <summary>Gets the version of its manifest.</summary>
    public int SchemaVersion { get; init; }

    /// <summary>Gets its title.</summary>
    public string? Title { get; init; }

    /// <summary>Gets its description.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the icon of its card.</summary>
    public string? Icon { get; init; }

    /// <summary>Gets the color of its card.</summary>
    public string? Color { get; init; }

    /// <summary>Gets the banner of its card, a path inside it.</summary>
    public string? Banner { get; init; }

    /// <summary>Gets its labels.</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];

    /// <summary>Gets a value indicating whether it carries code, or asks for what needs the trust of a person.</summary>
    public bool NeedsTrust { get; init; }

    /// <summary>Gets what reading its manifest gave.</summary>
    public ArtifactManifestState State { get; init; }

    /// <summary>Gets the code of the first problem of its manifest; null for none.</summary>
    public string? ProblemCode { get; init; }

    /// <summary>Gets the first problem of its manifest; null for none.</summary>
    public string? ProblemMessage { get; init; }

    /// <summary>Gets when it was last changed, as its manifest says.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>Gets what tells that the row is up to date: it changes when the manifest, or the project that holds it, does.</summary>
    public required string Stamp { get; init; }
}

/// <summary>What is asked of the catalog of artifacts.</summary>
public sealed record ArtifactCatalogQuery
{
    /// <summary>Gets the id of the project whose artifacts are asked; null for every project.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Gets where the copies are kept; null for everywhere.</summary>
    public string? Scope { get; init; }

    /// <summary>Gets the id of the type; null for every type.</summary>
    public string? Type { get; init; }

    /// <summary>Gets a label the artifacts have; null for any.</summary>
    public string? Label { get; init; }

    /// <summary>Gets the words searched in the title, the description, the type, the labels and the name of the project; the last one may be the start of a word.</summary>
    public string? Text { get; init; }

    /// <summary>Gets a folder the copies are in or under, as a full path; null for anywhere.</summary>
    public string? Folder { get; init; }

    /// <summary>Gets the largest number of artifacts to give.</summary>
    public int Limit { get; init; } = 200;
}

/// <summary>What a search of the catalog of artifacts found.</summary>
/// <param name="Items">The copies that match, by title; the best matches first when words are searched.</param>
/// <param name="Truncated">Whether more copies match than <see cref="ArtifactCatalogQuery.Limit"/> lets through.</param>
public sealed record ArtifactCatalogResult(IReadOnlyList<ArtifactCatalogItem> Items, bool Truncated);

/// <summary>
/// The index of the artifacts in the application database of the instance: one row per copy, and a text index over
/// what a search reads. It is derived: every row is read from the files, and tables that are damaged or older are
/// made again from them (<see cref="ArtifactCatalogIndex"/>).
/// </summary>
public sealed class ArtifactCatalogStore
{
    /// <summary>The owner of the tables in the database.</summary>
    public const string Owner = "artifact_catalog";

    /// <summary>The prefix of the names of its tables.</summary>
    public const string TablePrefix = "artifact_catalog_";

    /// <summary>The version of its tables.</summary>
    public const int SchemaVersion = 1;

    private const string Items = "artifact_catalog_items";
    private const string Fts = "artifact_catalog_fts";
    private const string Columns = "location_key, artifact_id, project_id, project_name, sub_project_id, map_key, scope, store_id, local_path, type, type_version, schema_version, "
        + "title, description, icon, color, banner_path, labels_json, needs_trust, state, problem_code, problem_message, updated_utc_ticks, manifest_stamp";

    private readonly IApplicationDatabase _database;

    /// <summary>Creates the store.</summary>
    /// <param name="database">The application database of the instance.</param>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> is null.</exception>
    public ArtifactCatalogStore(IApplicationDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <summary>Gets the number of times the file of the database was replaced: its rows are then to read again from the files.</summary>
    public int Generation => _database.Generation;

    /// <summary>
    /// Makes the tables when the database does not have them. Tables of an older version are dropped and made again,
    /// empty: nothing lives only in them.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the migration.</param>
    /// <returns>A task that ends when the tables are there.</returns>
    /// <exception cref="ApplicationDatabaseNewerVersionException">The tables were written by a newer build: they are left alone.</exception>
    public ValueTask MigrateAsync(CancellationToken cancellationToken = default)
        => _database.MigrateAsync(Owner, TablePrefix, SchemaVersion, static async (connection, fromVersion, _, token) =>
        {
            if (fromVersion != 0)
            {
                await ExecuteAsync(connection, $"DROP TABLE IF EXISTS {Fts}; DROP TABLE IF EXISTS {Items};", token).ConfigureAwait(false);
            }

            await ExecuteAsync(connection, $"""
                CREATE TABLE IF NOT EXISTS {Items} (
                    id INTEGER PRIMARY KEY,
                    location_key TEXT NOT NULL UNIQUE,
                    artifact_id TEXT NULL,
                    project_id TEXT NULL,
                    project_name TEXT NULL,
                    sub_project_id TEXT NULL,
                    map_key TEXT NULL,
                    scope TEXT NOT NULL,
                    store_id TEXT NOT NULL,
                    local_path TEXT NULL,
                    type TEXT NULL,
                    type_version INTEGER NOT NULL,
                    schema_version INTEGER NOT NULL,
                    title TEXT NULL,
                    description TEXT NULL,
                    icon TEXT NULL,
                    color TEXT NULL,
                    banner_path TEXT NULL,
                    labels_json TEXT NOT NULL,
                    needs_trust INTEGER NOT NULL,
                    state TEXT NOT NULL,
                    problem_code TEXT NULL,
                    problem_message TEXT NULL,
                    updated_utc_ticks INTEGER NULL,
                    manifest_stamp TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS {Items}_artifact ON {Items} (artifact_id);
                CREATE INDEX IF NOT EXISTS {Items}_project ON {Items} (project_id);
                CREATE VIRTUAL TABLE IF NOT EXISTS {Fts} USING fts5(title, description, type, labels, project_name,
                    tokenize='unicode61 remove_diacritics 2', prefix='2 3');
                """, token).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Drops the tables and makes them again, empty: for tables that do not read as this version writes them, whatever
    /// version they say they have. The rows come back from the files.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the work.</param>
    /// <returns>A task that ends when the empty tables are there.</returns>
    public async ValueTask ResetAsync(CancellationToken cancellationToken = default)
    {
        await _database.DropTablesAsync(Owner, TablePrefix, cancellationToken).ConfigureAwait(false);
        await MigrateAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Says whether the text index has a row for every copy, and no other: what a search needs to find them all.</summary>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>Whether the two tables agree.</returns>
    /// <exception cref="SqliteException">A table is missing, or is not the one this version makes.</exception>
    public ValueTask<bool> IsConsistentAsync(CancellationToken cancellationToken = default)
        => _database.ReadAsync(Owner, static async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT (SELECT COUNT(*) FROM {Items}) = (SELECT COUNT(*) FROM {Fts}) AND NOT EXISTS (SELECT 1 FROM {Items} i WHERE NOT EXISTS (SELECT 1 FROM {Fts} WHERE rowid = i.id));";
            return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) != 0;
        }, cancellationToken);

    /// <summary>Reads what tells whether each row of the copies kept in one place is up to date.</summary>
    /// <param name="scope">Where the copies are kept: one of <see cref="ArtifactCatalogScopes"/>.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The stamp of each copy, by its location key.</returns>
    public ValueTask<Dictionary<string, string>> ReadStampsAsync(string scope, CancellationToken cancellationToken = default)
        => _database.ReadAsync(Owner, async (connection, token) =>
        {
            var stamps = new Dictionary<string, string>(StringComparer.Ordinal);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT location_key, manifest_stamp FROM {Items} WHERE scope = $scope;";
            command.Parameters.AddWithValue("$scope", scope);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false)) stamps[reader.GetString(0)] = reader.GetString(1);
            return stamps;
        }, cancellationToken);

    /// <summary>Writes some copies and removes others, in one change of the database.</summary>
    /// <param name="upserts">The copies to write, each in the place of the row of its location.</param>
    /// <param name="removals">The location keys of the copies that are gone.</param>
    /// <param name="replaceAll">Whether every other row goes: the index is made again from <paramref name="upserts"/> alone.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that ends when the rows are written.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="upserts"/> or <paramref name="removals"/> is null.</exception>
    public ValueTask ApplyAsync(IReadOnlyList<ArtifactCatalogItem> upserts, IReadOnlyList<string> removals, bool replaceAll = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upserts);
        ArgumentNullException.ThrowIfNull(removals);
        if (upserts.Count == 0 && removals.Count == 0 && !replaceAll) return ValueTask.CompletedTask;
        return _database.WriteAsync(Owner, async (connection, token) =>
        {
            if (replaceAll) await ExecuteAsync(connection, $"DELETE FROM {Fts}; DELETE FROM {Items};", token).ConfigureAwait(false);
            // The row of the text index has the id of the row of the copy: it is found by it, not by reading the whole index.
            await using var find = connection.CreateCommand();
            find.CommandText = $"SELECT id FROM {Items} WHERE location_key = $key;";
            var found = find.Parameters.Add("$key", SqliteType.Text);
            await using var remove = connection.CreateCommand();
            remove.CommandText = $"DELETE FROM {Fts} WHERE rowid = $id; DELETE FROM {Items} WHERE id = $id;";
            var removed = remove.Parameters.Add("$id", SqliteType.Integer);
            foreach (var key in removals.Concat(upserts.Select(static item => item.LocationKey)))
            {
                found.Value = key;
                if (await find.ExecuteScalarAsync(token).ConfigureAwait(false) is not long id) continue;
                removed.Value = id;
                await remove.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            foreach (var item in upserts)
            {
                var labels = string.Join(' ', item.Labels);
                await using var insert = connection.CreateCommand();
                insert.CommandText = $"""
                    INSERT INTO {Items} ({Columns})
                    VALUES ($key, $artifact, $project, $project_name, $sub_project, $map_key, $scope, $store, $path, $type, $type_version, $schema_version,
                        $title, $description, $icon, $color, $banner, $labels_json, $needs_trust, $state, $problem_code, $problem_message, $updated, $stamp);
                    INSERT INTO {Fts} (rowid, title, description, type, labels, project_name) VALUES (last_insert_rowid(), $title, $description, $type, $labels, $project_name);
                    """;
                Add(insert, "$key", item.LocationKey);
                Add(insert, "$artifact", item.ArtifactId);
                Add(insert, "$project", item.ProjectId);
                Add(insert, "$project_name", item.ProjectName);
                Add(insert, "$sub_project", item.SubProjectId);
                Add(insert, "$map_key", item.Key);
                Add(insert, "$scope", item.Scope);
                Add(insert, "$store", item.StoreId);
                Add(insert, "$path", item.LocalPath);
                Add(insert, "$type", item.Type);
                Add(insert, "$type_version", item.TypeVersion);
                Add(insert, "$schema_version", item.SchemaVersion);
                Add(insert, "$title", item.Title);
                Add(insert, "$description", item.Description);
                Add(insert, "$icon", item.Icon);
                Add(insert, "$color", item.Color);
                Add(insert, "$banner", item.Banner);
                Add(insert, "$labels_json", JsonSerializer.Serialize(item.Labels, ArtifactCatalogJsonContext.Default.IReadOnlyListString));
                Add(insert, "$labels", labels);
                Add(insert, "$needs_trust", item.NeedsTrust ? 1 : 0);
                Add(insert, "$state", StateName(item.State));
                Add(insert, "$problem_code", item.ProblemCode);
                Add(insert, "$problem_message", item.ProblemMessage);
                Add(insert, "$updated", item.UpdatedAt?.UtcTicks);
                Add(insert, "$stamp", item.Stamp);
                await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, cancellationToken);
    }

    /// <summary>Finds artifacts.</summary>
    /// <param name="query">What is asked.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The copies that match, and whether there are more.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is null.</exception>
    public ValueTask<ArtifactCatalogResult> QueryAsync(ArtifactCatalogQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var match = BuildMatch(query.Text);
        // Words of which none can be searched (punctuation alone) find nothing, rather than everything.
        if (match is null && !string.IsNullOrWhiteSpace(query.Text)) return ValueTask.FromResult(new ArtifactCatalogResult([], false));
        var limit = Math.Clamp(query.Limit, 1, 10_000);
        return _database.ReadAsync(Owner, async (connection, token) =>
        {
            var items = new List<ArtifactCatalogItem>();
            await using var command = connection.CreateCommand();
            var sql = new StringBuilder($"SELECT {string.Join(", ", Columns.Split(", ").Select(static column => "i." + column))} FROM {Items} i");
            if (match is not null) sql.Append($" JOIN {Fts} ON {Fts}.rowid = i.id");
            sql.Append(" WHERE 1 = 1");
            if (match is not null)
            {
                sql.Append($" AND {Fts} MATCH $match");
                command.Parameters.AddWithValue("$match", match);
            }

            if (query.ProjectId is not null)
            {
                sql.Append(" AND i.project_id = $project");
                command.Parameters.AddWithValue("$project", query.ProjectId);
            }

            if (query.Scope is not null)
            {
                sql.Append(" AND i.scope = $scope");
                command.Parameters.AddWithValue("$scope", query.Scope);
            }

            if (query.Type is not null)
            {
                sql.Append(" AND i.type = $type");
                command.Parameters.AddWithValue("$type", query.Type);
            }

            if (query.Folder is not null)
            {
                // The folder itself, or what is under it: compared as the paths are written, with the separator of the system.
                var folder = Path.TrimEndingDirectorySeparator(query.Folder);
                var under = folder + Path.DirectorySeparatorChar;
                sql.Append(" AND (i.local_path = $folder OR substr(i.local_path, 1, $under_length) = $under)");
                command.Parameters.AddWithValue("$folder", folder);
                command.Parameters.AddWithValue("$under", under);
                command.Parameters.AddWithValue("$under_length", under.Length);
            }

            if (query.Label is not null)
            {
                sql.Append(" AND EXISTS (SELECT 1 FROM json_each(i.labels_json) WHERE value = $label)");
                command.Parameters.AddWithValue("$label", query.Label);
            }

            sql.Append(match is not null ? $" ORDER BY bm25({Fts}), i.title COLLATE NOCASE" : " ORDER BY i.title COLLATE NOCASE, i.location_key");
            sql.Append(" LIMIT $limit;");
            // One more than asked, to know whether there are more.
            command.Parameters.AddWithValue("$limit", limit + 1);
            command.CommandText = sql.ToString();
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false)) items.Add(Read(reader));
            var truncated = items.Count > limit;
            if (truncated) items.RemoveAt(items.Count - 1);
            return new ArtifactCatalogResult(items, truncated);
        }, cancellationToken);
    }

    // The query of the text index for words as typed: every word quoted, so that nothing of it is read as an operator,
    // and the last one as the start of a word, which is how a search box is typed in. Null when there is no word.
    internal static string? BuildMatch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // A word is a run of letters and digits, as the index reads them: nothing else of the text reaches the query.
        var terms = new List<string>();
        for (var index = 0; index < text.Length && terms.Count < 16;)
        {
            if (!char.IsLetterOrDigit(text[index]))
            {
                index++;
                continue;
            }

            var start = index;
            while (index < text.Length && char.IsLetterOrDigit(text[index])) index++;
            terms.Add($"\"{text[start..index]}\"");
        }

        return terms.Count == 0 ? null : string.Join(' ', terms) + "*";
    }

    private static ArtifactCatalogItem Read(SqliteDataReader reader)
    {
        IReadOnlyList<string> labels;
        try
        {
            labels = JsonSerializer.Deserialize(reader.GetString(17), ArtifactCatalogJsonContext.Default.IReadOnlyListString) ?? [];
        }
        catch (JsonException)
        {
            labels = [];
        }

        return new()
        {
            LocationKey = reader.GetString(0),
            ArtifactId = Text(reader, 1),
            ProjectId = Text(reader, 2),
            ProjectName = Text(reader, 3),
            SubProjectId = Text(reader, 4),
            Key = Text(reader, 5),
            Scope = reader.GetString(6),
            StoreId = reader.GetString(7),
            LocalPath = Text(reader, 8),
            Type = Text(reader, 9),
            TypeVersion = reader.GetInt32(10),
            SchemaVersion = reader.GetInt32(11),
            Title = Text(reader, 12),
            Description = Text(reader, 13),
            Icon = Text(reader, 14),
            Color = Text(reader, 15),
            Banner = Text(reader, 16),
            Labels = labels,
            NeedsTrust = reader.GetInt64(18) != 0,
            State = StateOf(reader.GetString(19)),
            ProblemCode = Text(reader, 20),
            ProblemMessage = Text(reader, 21),
            UpdatedAt = reader.IsDBNull(22) ? null : new DateTimeOffset(reader.GetInt64(22), TimeSpan.Zero),
            Stamp = reader.GetString(23),
        };
    }

    private static string StateName(ArtifactManifestState state) => state switch
    {
        ArtifactManifestState.Current => "current",
        ArtifactManifestState.NeedsUpgrade => "needsUpgrade",
        ArtifactManifestState.Newer => "newer",
        _ => "invalid",
    };

    private static ArtifactManifestState StateOf(string name) => name switch
    {
        "current" => ArtifactManifestState.Current,
        "needsUpgrade" => ArtifactManifestState.NeedsUpgrade,
        "newer" => ArtifactManifestState.Newer,
        _ => ArtifactManifestState.Invalid,
    };

    private static void Add(SqliteCommand command, string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static string? Text(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

    private static async ValueTask ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(IReadOnlyList<string>))]
internal sealed partial class ArtifactCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
