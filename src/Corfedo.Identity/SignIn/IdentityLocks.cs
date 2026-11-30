using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.SignIn;

/// <summary>Orders the creation of an external identity: every writer of one issuer, subject mapping and subject takes this transaction
/// lock.</summary>
public static class IdentityLocks
{
    public static Task LockSubjectAsync(CorfedoDbContext db, string issuer, SignInSubjectMapping mapping, string subject, CancellationToken cancellationToken)
    {
        var key = BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"Corfedo.Identity.v1|{issuer.Length}:{issuer}|{(int)mapping}|{subject}")));
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", cancellationToken);
    }
}
