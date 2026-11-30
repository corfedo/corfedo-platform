using Corfedo.Data.Configuration.Intelligence;
using Corfedo.Data.Entities.Intelligence;
using Npgsql;
using NpgsqlTypes;
using static Corfedo.Intelligence.Advisories.AdvisoryApply;

namespace Corfedo.Intelligence.Advisories;

/// <summary>
/// Alias groups: the connected components of the alias claims of stored records, over record IDs and alias-only tokens.
/// Claims are symmetric and withdrawn records keep theirs. The partition depends only on the set of claims, so arrival
/// order does not change it. Group IDs are immutable: a component keeps the oldest group assigned to it, other assigned
/// groups are merged into it, and a component without one gets a new group that names the group it split from.
/// </summary>
internal static class AdvisoryGrouping
{
    private sealed record Member
    {
        public required string OsvId { get; init; }
        public required AdvisoryClassification Classification { get; init; }
        public required bool Active { get; init; }
        public required AdvisorySeverity Severity { get; init; }
        public required AdvisorySeverityBasis Basis { get; init; }
        public decimal? Score { get; init; }
        public CvssRating? Rating { get; init; }
        public DatabaseSeverity? Label { get; init; }
    }

    private sealed class Component
    {
        public required List<string> Tokens { get; init; }
        public List<long> Assigned { get; } = [];
        public long GroupId { get; set; }
        public long? SplitFrom { get; set; }
        public bool Created { get; set; }
    }

    /// <summary>
    /// Regroups the components containing <paramref name="seeds"/>: the records whose claims or listing state changed and
    /// every token they claimed before or claim now. Runs inside the apply transaction after the records are written and
    /// bumps the revision of every group it touches, merged ones included. Returns the number of touched groups.
    /// </summary>
    internal static async Task<int> RegroupAsync(NpgsqlConnection connection, IReadOnlyCollection<string> seeds, DateTime now, CancellationToken cancellationToken)
    {
        if (seeds.Count == 0) return 0;
        var (tokens, edges) = await ClosureAsync(connection, seeds, cancellationToken);
        var members = await MembersAsync(connection, [.. tokens], cancellationToken);
        var previous = await PreviousAsync(connection, [.. tokens], cancellationToken);

        // Nodes: stored records and the tokens they claim. Other tokens of the closure are no longer claimed and are removed.
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in members.Keys.Concat(edges.Select(x => x.Target))) parent.TryAdd(token, token);
        string Find(string x)
        {
            while (parent[x] != x) x = parent[x] = parent[parent[x]];
            return x;
        }
        foreach (var (source, target) in edges)
        {
            var (a, b) = (Find(source), Find(target));
            if (a != b) parent[string.CompareOrdinal(a, b) < 0 ? b : a] = string.CompareOrdinal(a, b) < 0 ? a : b;
        }
        var components = parent.Keys.GroupBy(Find, StringComparer.Ordinal)
            .Select(x => new Component { Tokens = [.. x.Order(StringComparer.Ordinal)] }).ToList();
        var componentOf = components.SelectMany(c => c.Tokens.Select(t => (t, c))).ToDictionary(x => x.t, x => x.c, StringComparer.Ordinal);

        // A previous group follows its display token, or its smallest remaining token when the display token is gone.
        var groups = previous.Groups;
        foreach (var group in groups.Values)
        {
            var target = componentOf.GetValueOrDefault(group.DisplayId)
                ?? previous.Members.Where(x => x.Value == group.GroupId && componentOf.ContainsKey(x.Key)).Select(x => x.Key)
                    .Order(StringComparer.Ordinal).Select(x => componentOf[x]).FirstOrDefault()
                ?? throw new InvalidOperationException($"Advisory group {group.GroupId} has no remaining member.");
            target.Assigned.Add(group.GroupId);
        }
        var merged = new List<(long GroupId, long Into)>();
        var created = components.Where(x => x.Assigned.Count == 0).ToArray();
        var newIds = await ListAsync<long>(connection, "SELECT nextval('intelligence.advisory_group_ids') FROM generate_series(1, @count)",
            cancellationToken, P("count", created.Length));
        for (var i = 0; i < created.Length; i++)
        {
            var c = created[i];
            c.GroupId = newIds[i];
            c.Created = true;
            c.SplitFrom = c.Tokens.Where(previous.Members.ContainsKey).Select(x => (long?)previous.Members[x]).Min();
        }
        foreach (var c in components.Where(x => x.Assigned.Count > 0))
        {
            c.GroupId = c.Assigned.Min();
            merged.AddRange(c.Assigned.Where(x => x != c.GroupId).Select(x => (x, c.GroupId)));
        }

        await ExecuteAsync(connection, """DELETE FROM intelligence.advisory_group_members WHERE "Token" = ANY(@tokens)""", cancellationToken,
            P("tokens", tokens.ToArray()));
        var states = components.Select(c => (Component: c, State: Derive(c.Tokens, members))).ToArray();
        var fresh = states.Where(x => x.Component.Created).ToArray();
        var written = await ExecuteAsync(connection, $"""
            INSERT INTO intelligence.advisory_groups ("GroupId", "DisplayId", "State", "SplitFromGroupId", "Classification", "Withdrawn", "Severity",
                "SeverityBasis", "CvssV3Score", "CvssRating", "DatabaseSeverity", "SeverityOsvId", "Revision", "CreatedAt", "ChangedAt")
            SELECT g.id, g.display, {(short)AdvisoryGroupState.Active}, g.split, g.classification, g.withdrawn, g.severity, g.basis, g.score, g.rating,
                g.label, g.member, nextval('intelligence.{AdvisoryGroupConfiguration.RevisionSequence}'), @now, @now
            FROM unnest(@ids, @displays, @splits, @classifications, @withdrawn, @severities, @bases, @scores, @ratings, @labels, @members)
                AS g(id, display, split, classification, withdrawn, severity, basis, score, rating, label, member)
            ORDER BY g.id
            """, cancellationToken,
            [P("now", now), .. GroupParameters(fresh), P("splits", fresh.Select(x => x.Component.SplitFrom).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Bigint)]);
        if (written != fresh.Length) throw new InvalidOperationException("Advisory groups were not created.");
        var kept = states.Where(x => !x.Component.Created).ToArray();
        written = await ExecuteAsync(connection, $"""
            UPDATE intelligence.advisory_groups t SET "DisplayId" = g.display, "Classification" = g.classification, "Withdrawn" = g.withdrawn,
                "Severity" = g.severity, "SeverityBasis" = g.basis, "CvssV3Score" = g.score, "CvssRating" = g.rating, "DatabaseSeverity" = g.label,
                "SeverityOsvId" = g.member, "Revision" = nextval('intelligence.{AdvisoryGroupConfiguration.RevisionSequence}'), "ChangedAt" = @now
            FROM unnest(@ids, @displays, @classifications, @withdrawn, @severities, @bases, @scores, @ratings, @labels, @members)
                AS g(id, display, classification, withdrawn, severity, basis, score, rating, label, member)
            WHERE t."GroupId" = g.id AND t."State" = {(short)AdvisoryGroupState.Active}
            """, cancellationToken, [P("now", now), .. GroupParameters(kept)]);
        if (written != kept.Length) throw new InvalidOperationException("Advisory groups changed under the advisory lock.");
        written = await ExecuteAsync(connection, $"""
            UPDATE intelligence.advisory_groups t SET "State" = {(short)AdvisoryGroupState.Merged}, "MergedIntoGroupId" = g.survivor,
                "Revision" = nextval('intelligence.{AdvisoryGroupConfiguration.RevisionSequence}'), "ChangedAt" = @now
            FROM unnest(@ids, @survivors) AS g(id, survivor)
            WHERE t."GroupId" = g.id AND t."State" = {(short)AdvisoryGroupState.Active}
            """, cancellationToken, P("now", now), P("ids", merged.Select(x => x.GroupId).ToArray()), P("survivors", merged.Select(x => x.Into).ToArray()));
        if (written != merged.Count) throw new InvalidOperationException("Advisory groups changed under the advisory lock.");
        var rows = components.SelectMany(c => c.Tokens.Select(t => (t, c.GroupId))).ToArray();
        written = await ExecuteAsync(connection, """
            INSERT INTO intelligence.advisory_group_members ("Token", "GroupId") SELECT * FROM unnest(@tokens, @groups)
            """, cancellationToken, P("tokens", rows.Select(x => x.t).ToArray()), P("groups", rows.Select(x => x.GroupId).ToArray()));
        if (written != rows.Length) throw new InvalidOperationException("Advisory group members were not written.");
        return components.Count + merged.Count;
    }

    private sealed record GroupState
    {
        public required string DisplayId { get; init; }
        public required AdvisoryClassification Classification { get; init; }
        public required bool Withdrawn { get; init; }
        public required Member? SeverityMember { get; init; }
    }

    // Classification, withdrawal and severity use the active members (neither withdrawn nor unlisted), or all members when
    // none is active. Severity: the highest v3 score, then the highest publisher label, then NotCalculated, then Unknown;
    // ties go to the ordinal first record ID.
    private static GroupState Derive(List<string> tokens, Dictionary<string, Member> members)
    {
        var records = tokens.Where(members.ContainsKey).Select(x => members[x]).ToArray();
        var active = records.Where(x => x.Active).ToArray();
        var eligible = active.Length > 0 ? active : records;
        var severity = eligible.Where(x => x.Score is not null).OrderByDescending(x => x.Score).ThenBy(x => x.OsvId, StringComparer.Ordinal).FirstOrDefault()
            ?? eligible.Where(x => x.Basis == AdvisorySeverityBasis.DatabaseLabel).OrderByDescending(x => x.Label).ThenBy(x => x.OsvId, StringComparer.Ordinal).FirstOrDefault()
            ?? eligible.Where(x => x.Basis == AdvisorySeverityBasis.NotCalculated).OrderBy(x => x.OsvId, StringComparer.Ordinal).FirstOrDefault();
        return new()
        {
            DisplayId = tokens.OrderBy(x => x.StartsWith("CVE-", StringComparison.Ordinal) ? 0 : x.StartsWith("GHSA-", StringComparison.Ordinal) ? 1 : 2)
                .ThenBy(x => x, StringComparer.Ordinal).First(),
            Classification = eligible.Any(x => x.Classification == AdvisoryClassification.Malware) ? AdvisoryClassification.Malware : AdvisoryClassification.Vulnerability,
            Withdrawn = active.Length == 0, SeverityMember = severity
        };
    }

    private static NpgsqlParameter[] GroupParameters((Component Component, GroupState State)[] groups) =>
    [
        P("ids", groups.Select(x => x.Component.GroupId).ToArray()), P("displays", groups.Select(x => x.State.DisplayId).ToArray()),
        P("classifications", groups.Select(x => (short)x.State.Classification).ToArray()), P("withdrawn", groups.Select(x => x.State.Withdrawn).ToArray()),
        P("severities", groups.Select(x => (short)(x.State.SeverityMember?.Severity ?? AdvisorySeverity.Unknown)).ToArray()),
        P("bases", groups.Select(x => (short)(x.State.SeverityMember?.Basis ?? AdvisorySeverityBasis.Absent)).ToArray()),
        P("scores", groups.Select(x => x.State.SeverityMember?.Score).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Numeric),
        P("ratings", groups.Select(x => (short?)x.State.SeverityMember?.Rating).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Smallint),
        P("labels", groups.Select(x => (short?)x.State.SeverityMember?.Label).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Smallint),
        P("members", groups.Select(x => x.State.SeverityMember?.OsvId).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Varchar)
    ];

    // Expands the seeds through alias claims, by claiming record and by claimed token, and through the previous groups of the
    // tokens found, until no token is added. Returns the tokens and every alias claim among them.
    private static async Task<(HashSet<string> Tokens, HashSet<(string Source, string Target)> Edges)> ClosureAsync(NpgsqlConnection connection,
        IReadOnlyCollection<string> seeds, CancellationToken cancellationToken)
    {
        var tokens = new HashSet<string>(seeds, StringComparer.Ordinal);
        var edges = new HashSet<(string, string)>();
        string[] frontier = [.. tokens];
        while (frontier.Length > 0)
        {
            var found = new List<string>();
            await using (var command = Command(connection, $"""
                SELECT "OsvId", "Target" FROM intelligence.advisory_record_links
                WHERE "Kind" = {(short)AdvisoryLinkKind.Alias} AND ("OsvId" = ANY(@tokens) OR "Target" = ANY(@tokens))
                """, P("tokens", frontier)))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken))
                {
                    var edge = (reader.GetString(0), reader.GetString(1));
                    edges.Add(edge);
                    found.Add(edge.Item1);
                    found.Add(edge.Item2);
                }
            found.AddRange(await ListAsync<string>(connection, """
                SELECT o."Token" FROM intelligence.advisory_group_members m
                JOIN intelligence.advisory_group_members o ON o."GroupId" = m."GroupId"
                WHERE m."Token" = ANY(@tokens)
                """, cancellationToken, P("tokens", frontier)));
            frontier = [.. found.Where(tokens.Add)];
        }
        return (tokens, edges);
    }

    private static async Task<Dictionary<string, Member>> MembersAsync(NpgsqlConnection connection, string[] tokens, CancellationToken cancellationToken)
    {
        var members = new Dictionary<string, Member>(StringComparer.Ordinal);
        await using var command = Command(connection, """
            SELECT "OsvId", "Classification", "Withdrawn" IS NULL AND "UnlistedAt" IS NULL, "Severity", "SeverityBasis", "CvssV3Score", "CvssRating",
                "DatabaseSeverity"
            FROM intelligence.advisory_records WHERE "OsvId" = ANY(@tokens)
            """, P("tokens", tokens));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            members[reader.GetString(0)] = new()
            {
                OsvId = reader.GetString(0), Classification = (AdvisoryClassification)reader.GetInt16(1), Active = reader.GetBoolean(2),
                Severity = (AdvisorySeverity)reader.GetInt16(3), Basis = (AdvisorySeverityBasis)reader.GetInt16(4),
                Score = reader.IsDBNull(5) ? null : reader.GetDecimal(5), Rating = reader.IsDBNull(6) ? null : (CvssRating)reader.GetInt16(6),
                Label = reader.IsDBNull(7) ? null : (DatabaseSeverity)reader.GetInt16(7)
            };
        return members;
    }

    private static async Task<(Dictionary<string, long> Members, Dictionary<long, (long GroupId, string DisplayId)> Groups)> PreviousAsync(NpgsqlConnection connection,
        string[] tokens, CancellationToken cancellationToken)
    {
        var members = new Dictionary<string, long>(StringComparer.Ordinal);
        var groups = new Dictionary<long, (long GroupId, string DisplayId)>();
        await using var command = Command(connection, """
            SELECT m."Token", g."GroupId", g."DisplayId" FROM intelligence.advisory_group_members m
            JOIN intelligence.advisory_groups g ON g."GroupId" = m."GroupId"
            WHERE m."Token" = ANY(@tokens)
            """, P("tokens", tokens));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            members[reader.GetString(0)] = reader.GetInt64(1);
            groups.TryAdd(reader.GetInt64(1), (reader.GetInt64(1), reader.GetString(2)));
        }
        return (members, groups);
    }
}
