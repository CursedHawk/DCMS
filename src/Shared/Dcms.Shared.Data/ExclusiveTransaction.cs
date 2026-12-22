using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Dcms.Shared.Data;

/// <summary>
/// A transaction only one request at a time holds for <c>key</c>, across replicas: for "count, then
/// add" rules (a workspace's limits, a free name) that two requests at once would both pass.
/// </summary>
public static class ExclusiveTransaction
{
    public static async Task<IDbContextTransaction> BeginExclusiveAsync(this DatabaseFacade database, string key, CancellationToken ct)
    {
        var transaction = await database.BeginTransactionAsync(ct);
        await database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
        return transaction;
    }
}
