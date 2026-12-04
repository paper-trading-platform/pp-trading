using Ledger.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Api.Infrastructure.Accounts;

/// <summary>The lazy account (E6.2), shared by `GET /account` and the order flow (E6.5), so both create it the same way.</summary>
public static class AccountProvisioning
{
    /// <summary>The starting cash: 100,000.000000 USD in micro-USD.</summary>
    public const long StartingCashMicro = 100_000_000_000;

    /// <summary>
    /// Creates the user's account with its one `initial_deposit` ledger entry, in one statement: the primary key decides who creates it, and the
    /// deposit is inserted only from the row this very insert made. So an account never exists without its entry, a second call adds nothing, and
    /// parallel first calls leave exactly one of each. When called inside a transaction (the order flow), a rollback takes the account with it.
    /// </summary>
    public static Task<int> EnsureAsync(LedgerDbContext db, Guid user, CancellationToken ct) => db.Database.ExecuteSqlAsync($"""
        WITH created AS (
            INSERT INTO accounts (id, cash_micro, reserved_micro, version)
            VALUES ({user}, {StartingCashMicro}, 0, 0)
            ON CONFLICT (id) DO NOTHING
            RETURNING id, cash_micro)
        INSERT INTO ledger_entries (account_id, kind, amount_micro)
        SELECT id, 'initial_deposit', cash_micro FROM created
        """, ct);
}
