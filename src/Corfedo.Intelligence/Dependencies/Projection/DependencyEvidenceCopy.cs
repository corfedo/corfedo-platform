using Corfedo.Data.Context;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Dependencies.Lockfiles;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Corfedo.Intelligence.Dependencies.Projection;

/// <summary>
/// Writes one build's evidence rows with binary COPY on the context's connection, inside its open transaction. Tables are
/// written in reference order so the foreign keys hold: files, contexts, packages, requirements, hashes, published packages. The
/// version row must already be saved; its foreign key on (tenant, repository, build) ties every row to the version's
/// tenant, and the owner columns come from the caller, never from the payload. Check constraints and foreign keys apply as
/// for any insert. Each parsed manifest's lockfile coverage and ownership, and which root requirements a covering lockfile records,
/// are decided from the build's own evidence (<see cref="LockfileCoverage"/>) and stored with it, and so is each package's
/// directness (<see cref="LockfileRoots.Directness"/>).
/// </summary>
internal static class DependencyEvidenceCopy
{
    internal static async Task WriteAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, Guid buildId, DependencyProjectionOutput output,
        CancellationToken cancellationToken)
    {
        var owner = (tenantId, repositoryId, buildId);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var coverage = LockfileCoverage.Of(output.Files, output.Packages, output.Directories, output.Requirements);
        var directness = LockfileRoots.Directness(output.Files, output.Contexts, output.Packages, output.Requirements);
        await CopyAsync(connection, owner, "dependency_files", """
            "FileOrdinal", "Path", "Ecosystem", "Kind", "Format", "Bytes", "Outcome", "Code", "Ownership", "CoveringLockfileOrdinal"
            """, output.Files, async (w, x, ct) =>
        {
            await w.WriteAsync(x.FileOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Path, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((int)x.Ecosystem, NpgsqlDbType.Integer, ct);
            await w.WriteAsync((int)x.Kind, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Format, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Bytes, NpgsqlDbType.Bigint, ct);
            await w.WriteAsync((int)x.Outcome, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Code, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(coverage.Ownership.TryGetValue(x.FileOrdinal, out var owned) ? (short?)owned : null, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(coverage.Covering.TryGetValue(x.FileOrdinal, out var lockfile) ? lockfile : (int?)null, NpgsqlDbType.Integer, ct);
        }, cancellationToken);
        await CopyAsync(connection, owner, "dependency_contexts", """
            "ContextOrdinal", "FileOrdinal", "Name", "RefinesContextOrdinal"
            """, output.Contexts, async (w, x, ct) =>
        {
            await w.WriteAsync(x.ContextOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.FileOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Name, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.RefinesContextOrdinal, NpgsqlDbType.Integer, ct);
        }, cancellationToken);
        await CopyAsync(connection, owner, "dependency_packages", """
            "PackageOrdinal", "FileOrdinal", "Ecosystem", "Namespace", "Name", "CanonicalName", "Version", "Location", "Kind", "IsDirect", "Directness",
            "SourceKind", "Source", "ReferenceKind", "Reference", "ContextOrdinals"
            """, output.Packages, async (w, x, ct) =>
        {
            await w.WriteAsync(x.PackageOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.FileOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync((int)x.Ecosystem, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Namespace, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Name, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.CanonicalName, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Version, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Location, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((int?)x.Kind, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.IsDirect, NpgsqlDbType.Boolean, ct);
            await w.WriteAsync((short)directness.GetValueOrDefault(x.PackageOrdinal, DependencyDirectness.Unknown), NpgsqlDbType.Smallint, ct);
            await w.WriteAsync((short?)x.SourceKind, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.Source, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((short?)x.ReferenceKind, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.Reference, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.ContextOrdinals, NpgsqlDbType.Array | NpgsqlDbType.Integer, ct);
        }, cancellationToken);
        await CopyAsync(connection, owner, "dependency_requirements", """
            "RequirementOrdinal", "FileOrdinal", "FromPackageOrdinal", "Ecosystem", "Namespace", "Name", "CanonicalName", "Constraint", "Kind",
            "ResolvedPackageOrdinal", "Resolution", "SourceKind", "Source", "ReferenceKind", "Reference", "ContextOrdinal", "Strength", "Version",
            "SuppliedValue", "SuppliedPath", "SuppliedProperty", "Condition", "GapKind", "GapDetail", "RecordedByLockfile"
            """, output.Requirements, async (w, x, ct) =>
        {
            await w.WriteAsync(x.RequirementOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.FileOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.FromPackageOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync((int)x.Ecosystem, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Namespace, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Name, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.CanonicalName, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Constraint, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((int?)x.Kind, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.ResolvedPackageOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync((int?)x.Resolution, NpgsqlDbType.Integer, ct);
            await w.WriteAsync((short?)x.SourceKind, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.Source, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((short?)x.ReferenceKind, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.Reference, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.ContextOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync((short?)x.Strength, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.Version, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.SuppliedValue, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.SuppliedPath, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.SuppliedProperty, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Condition, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((short?)x.GapKind, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.GapDetail, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(coverage.Recorded.Contains(x.RequirementOrdinal), NpgsqlDbType.Boolean, ct);
        }, cancellationToken);
        await CopyAsync(connection, owner, "dependency_hashes", """
            "HashOrdinal", "FileOrdinal", "PackageOrdinal", "RequirementOrdinal", "Name", "Version", "Kind", "Algorithm", "Value"
            """, output.Hashes, async (w, x, ct) =>
        {
            await w.WriteAsync(x.HashOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.FileOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.PackageOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.RequirementOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Name, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Version, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((short)x.Kind, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync((short?)x.Algorithm, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.Value, NpgsqlDbType.Varchar, ct);
        }, cancellationToken);
        await CopyAsync(connection, owner, "dependency_published_packages", """
            "PackageOrdinal", "FileOrdinal", "Ecosystem", "Namespace", "Name", "Source"
            """, output.Published, async (w, x, ct) =>
        {
            await w.WriteAsync(x.PackageOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.FileOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync((int)x.Ecosystem, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Namespace, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Name, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((int)x.Source, NpgsqlDbType.Integer, ct);
        }, cancellationToken);
    }

    // Each row starts with the owner columns; the enum columns are integer or smallint as mapped.
    private static async Task CopyAsync<T>(NpgsqlConnection connection, (Guid Tenant, long Repository, Guid Build) owner, string table, string columns,
        IReadOnlyList<T> rows, Func<NpgsqlBinaryImporter, T, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return;
        await using var importer = await connection.BeginBinaryImportAsync(
            $"""COPY intelligence.{table} ("TenantId", "RepositoryId", "BuildId", {columns}) FROM STDIN (FORMAT BINARY)""", cancellationToken);
        foreach (var row in rows)
        {
            await importer.StartRowAsync(cancellationToken);
            await importer.WriteAsync(owner.Tenant, NpgsqlDbType.Uuid, cancellationToken);
            await importer.WriteAsync(owner.Repository, NpgsqlDbType.Bigint, cancellationToken);
            await importer.WriteAsync(owner.Build, NpgsqlDbType.Uuid, cancellationToken);
            await write(importer, row, cancellationToken);
        }
        await importer.CompleteAsync(cancellationToken);
    }
}
