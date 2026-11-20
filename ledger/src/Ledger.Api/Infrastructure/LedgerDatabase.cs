using Ledger.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Ledger.Api.Infrastructure;

public static class LedgerDatabase
{
    /// <summary>Applies the pending migrations. Running it again on an up-to-date database changes nothing.</summary>
    public static async Task MigrateAsync(string connectionString, CancellationToken ct = default)
    {
        var options = new DbContextOptionsBuilder<LedgerDbContext>().UseNpgsql(connectionString).Options;
        await using var db = new LedgerDbContext(options);
        await db.Database.MigrateAsync(ct);
    }
}

/// <summary>For `dotnet ef migrations add`. The connection string is a placeholder; nothing connects at design time.</summary>
public sealed class LedgerDbContextFactory : IDesignTimeDbContextFactory<LedgerDbContext>
{
    public LedgerDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<LedgerDbContext>().UseNpgsql("Host=design-time-only").Options);
}
