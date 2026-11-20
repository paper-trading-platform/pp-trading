using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ledger.Api.Infrastructure.Persistence;

// The ledger schema (E6.1). Money columns are `long` here, which is `bigint` in the database, in the scales of
// ADR-010 (price and quantity at 8 decimals, cash in micro-USD). The E6.3 types are not mapped yet: converters
// come with the handlers that need them (E6.5). The checks below are the guards the money path relies on; the
// database refuses a bad row whatever the code does.
public sealed class LedgerDbContext(DbContextOptions<LedgerDbContext> options) : DbContext(options)
{
    public DbSet<AccountRow> Accounts => Set<AccountRow>();
    public DbSet<OrderRow> Orders => Set<OrderRow>();
    public DbSet<FillRow> Fills => Set<FillRow>();
    public DbSet<LedgerEntryRow> LedgerEntries => Set<LedgerEntryRow>();
    public DbSet<PositionRow> Positions => Set<PositionRow>();
    public DbSet<OutboxRow> Outbox => Set<OutboxRow>();
    public DbSet<IdempotencyKeyRow> IdempotencyKeys => Set<IdempotencyKeyRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AccountRow>(e =>
        {
            e.ToTable("accounts", t =>
            {
                t.HasCheckConstraint("ck_accounts_cash_not_negative", "cash_micro >= 0");
                t.HasCheckConstraint("ck_accounts_reserved_not_negative", "reserved_micro >= 0");
                t.HasCheckConstraint("ck_accounts_reserved_within_cash", "reserved_micro <= cash_micro");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.CashMicro).HasColumnName("cash_micro");
            e.Property(x => x.ReservedMicro).HasColumnName("reserved_micro").HasDefaultValue(0L);
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(0L);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
        });

        b.Entity<OrderRow>(e =>
        {
            e.ToTable("orders", t =>
            {
                t.HasCheckConstraint("ck_orders_side", "side IN ('buy','sell')");
                t.HasCheckConstraint("ck_orders_type", "type IN ('market','limit')");
                t.HasCheckConstraint("ck_orders_status", "status IN ('open','filled','cancelled','rejected')");
                t.HasCheckConstraint("ck_orders_quantity_positive", "quantity > 0");
                t.HasCheckConstraint("ck_orders_reserved_not_negative", "reserved_micro >= 0");
                // a limit order has a positive limit price, a market order has none
                t.HasCheckConstraint("ck_orders_limit_price_shape",
                    "(type = 'limit' AND limit_price IS NOT NULL AND limit_price > 0) OR (type = 'market' AND limit_price IS NULL)");
                // a market order is filled or rejected in its own transaction, so it is never open
                t.HasCheckConstraint("ck_orders_market_never_open", "NOT (type = 'market' AND status = 'open')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.AccountId).HasColumnName("account_id");
            e.Property(x => x.Symbol).HasColumnName("symbol");
            e.Property(x => x.Side).HasColumnName("side");
            e.Property(x => x.Type).HasColumnName("type");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.Quantity).HasColumnName("quantity");
            e.Property(x => x.LimitPrice).HasColumnName("limit_price");
            e.Property(x => x.ReservedMicro).HasColumnName("reserved_micro").HasDefaultValue(0L);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(0L);
            e.HasOne<AccountRow>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.AccountId, x.CreatedAt, x.Id }).IsDescending(false, true, true).HasDatabaseName("ix_orders_account_cursor");
            e.HasIndex(x => x.Symbol).HasFilter("status = 'open' AND type = 'limit'").HasDatabaseName("ix_orders_open_limit_by_symbol");
        });

        b.Entity<FillRow>(e =>
        {
            e.ToTable("fills", t =>
            {
                t.HasCheckConstraint("ck_fills_side", "side IN ('buy','sell')");
                t.HasCheckConstraint("ck_fills_quantity_positive", "quantity > 0");
                t.HasCheckConstraint("ck_fills_price_positive", "price > 0");
                t.HasCheckConstraint("ck_fills_notional_not_negative", "notional_micro >= 0");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.OrderId).HasColumnName("order_id");
            e.Property(x => x.AccountId).HasColumnName("account_id");
            e.Property(x => x.Symbol).HasColumnName("symbol");
            e.Property(x => x.Side).HasColumnName("side");
            e.Property(x => x.Quantity).HasColumnName("quantity");
            e.Property(x => x.Price).HasColumnName("price");
            e.Property(x => x.NotionalMicro).HasColumnName("notional_micro");
            e.Property(x => x.FilledAt).HasColumnName("filled_at").HasDefaultValueSql("now()");
            e.HasOne<OrderRow>().WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AccountRow>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
            // one fill per order: whole fills only, and a second fill is refused by the database
            e.HasIndex(x => x.OrderId).IsUnique().HasDatabaseName("ux_fills_order");
        });

        b.Entity<LedgerEntryRow>(e =>
        {
            e.ToTable("ledger_entries", t =>
            {
                t.HasCheckConstraint("ck_ledger_entries_kind", "kind IN ('initial_deposit','buy_fill','sell_fill')");
                t.HasCheckConstraint("ck_ledger_entries_amount_not_zero", "amount_micro <> 0");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            e.Property(x => x.AccountId).HasColumnName("account_id");
            e.Property(x => x.Kind).HasColumnName("kind");
            e.Property(x => x.AmountMicro).HasColumnName("amount_micro");
            e.Property(x => x.OrderId).HasColumnName("order_id");
            e.Property(x => x.FillId).HasColumnName("fill_id");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.HasOne<AccountRow>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<OrderRow>().WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<FillRow>().WithMany().HasForeignKey(x => x.FillId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.FillId).IsUnique().HasDatabaseName("ux_ledger_entries_fill"); // one entry per fill
            e.HasIndex(x => new { x.AccountId, x.Id }).HasDatabaseName("ix_ledger_entries_account");
        });

        b.Entity<PositionRow>(e =>
        {
            e.ToTable("positions", t =>
            {
                t.HasCheckConstraint("ck_positions_quantity_not_negative", "quantity >= 0");
                t.HasCheckConstraint("ck_positions_committed_not_negative", "committed_quantity >= 0");
                // a sell cannot promise more shares than are owned
                t.HasCheckConstraint("ck_positions_committed_within_quantity", "committed_quantity <= quantity");
                t.HasCheckConstraint("ck_positions_cost_basis_not_negative", "cost_basis_micro >= 0");
            });
            e.HasKey(x => new { x.AccountId, x.Symbol });
            e.Property(x => x.AccountId).HasColumnName("account_id");
            e.Property(x => x.Symbol).HasColumnName("symbol");
            e.Property(x => x.Quantity).HasColumnName("quantity");
            e.Property(x => x.CommittedQuantity).HasColumnName("committed_quantity");
            e.Property(x => x.CostBasisMicro).HasColumnName("cost_basis_micro");
            e.Property(x => x.RealizedPnlMicro).HasColumnName("realized_pnl_micro");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.HasOne<AccountRow>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<OutboxRow>(e =>
        {
            e.ToTable("outbox");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn(); // the id is the publish order
            e.Property(x => x.Topic).HasColumnName("topic");
            e.Property(x => x.Key).HasColumnName("key");
            e.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.PublishedAt).HasColumnName("published_at");
            e.HasIndex(x => x.Id).HasFilter("published_at IS NULL").HasDatabaseName("ix_outbox_unpublished");
        });

        b.Entity<IdempotencyKeyRow>(e =>
        {
            e.ToTable("idempotency_keys", t =>
            {
                t.HasCheckConstraint("ck_idempotency_keys_status", "status IN ('in_progress','completed')");
                // a completed key carries the response to replay; an in-progress one has none yet
                t.HasCheckConstraint("ck_idempotency_keys_response",
                    "(status = 'in_progress' AND response_status IS NULL AND response_body IS NULL AND completed_at IS NULL) OR " +
                    "(status = 'completed' AND response_status IS NOT NULL AND response_body IS NOT NULL AND completed_at IS NOT NULL)");
            });
            e.HasKey(x => new { x.AccountId, x.Key });
            e.Property(x => x.AccountId).HasColumnName("account_id");
            e.Property(x => x.Key).HasColumnName("key");
            e.Property(x => x.RequestHash).HasColumnName("request_hash");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.OrderId).HasColumnName("order_id");
            e.Property(x => x.ResponseStatus).HasColumnName("response_status");
            e.Property(x => x.ResponseBody).HasColumnName("response_body").HasColumnType("jsonb");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.CompletedAt).HasColumnName("completed_at");
            e.HasOne<AccountRow>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<OrderRow>().WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

public sealed class AccountRow
{
    public Guid Id { get; set; }
    public long CashMicro { get; set; }
    public long ReservedMicro { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class OrderRow
{
    public Guid Id { get; set; }
    public Guid AccountId { get; set; }
    public string Symbol { get; set; } = "";
    public string Side { get; set; } = "";
    public string Type { get; set; } = "";
    public string Status { get; set; } = "";
    public long Quantity { get; set; }
    public long? LimitPrice { get; set; }
    public long ReservedMicro { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; }
}

public sealed class FillRow
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public Guid AccountId { get; set; }
    public string Symbol { get; set; } = "";
    public string Side { get; set; } = "";
    public long Quantity { get; set; }
    public long Price { get; set; }
    public long NotionalMicro { get; set; }
    public DateTimeOffset FilledAt { get; set; }
}

public sealed class LedgerEntryRow
{
    public long Id { get; set; }
    public Guid AccountId { get; set; }
    public string Kind { get; set; } = "";
    public long AmountMicro { get; set; }
    public Guid? OrderId { get; set; }
    public Guid? FillId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PositionRow
{
    public Guid AccountId { get; set; }
    public string Symbol { get; set; } = "";
    public long Quantity { get; set; }
    public long CommittedQuantity { get; set; }
    public long CostBasisMicro { get; set; }
    public long RealizedPnlMicro { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class OutboxRow
{
    public long Id { get; set; }
    public string Topic { get; set; } = "";
    public string Key { get; set; } = "";
    public string Payload { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
}

public sealed class IdempotencyKeyRow
{
    public Guid AccountId { get; set; }
    public string Key { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid? OrderId { get; set; }
    public int? ResponseStatus { get; set; }
    public string? ResponseBody { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
