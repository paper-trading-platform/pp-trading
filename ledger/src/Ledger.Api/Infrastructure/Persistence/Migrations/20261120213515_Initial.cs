using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Ledger.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "accounts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    cash_micro = table.Column<long>(type: "bigint", nullable: false),
                    reserved_micro = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_accounts", x => x.id);
                    table.CheckConstraint("ck_accounts_cash_not_negative", "cash_micro >= 0");
                    table.CheckConstraint("ck_accounts_reserved_not_negative", "reserved_micro >= 0");
                    table.CheckConstraint("ck_accounts_reserved_within_cash", "reserved_micro <= cash_micro");
                });

            migrationBuilder.CreateTable(
                name: "outbox",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    topic = table.Column<string>(type: "text", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outbox", x => x.id);
                    table.CheckConstraint("ck_outbox_key_length", "char_length(key) BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_outbox_topic_length", "char_length(topic) BETWEEN 1 AND 200");
                });

            migrationBuilder.CreateTable(
                name: "orders",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    symbol = table.Column<string>(type: "text", nullable: false),
                    side = table.Column<string>(type: "text", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    quantity = table.Column<long>(type: "bigint", nullable: false),
                    limit_price = table.Column<long>(type: "bigint", nullable: true),
                    reserved_micro = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_orders", x => x.id);
                    table.UniqueConstraint("ux_orders_fill_target", x => new { x.id, x.account_id, x.symbol, x.side, x.quantity });
                    table.CheckConstraint("ck_orders_limit_price_shape", "(type = 'limit' AND limit_price IS NOT NULL AND limit_price > 0) OR (type = 'market' AND limit_price IS NULL)");
                    table.CheckConstraint("ck_orders_market_never_open", "NOT (type = 'market' AND status = 'open')");
                    table.CheckConstraint("ck_orders_quantity_positive", "quantity > 0");
                    table.CheckConstraint("ck_orders_reservation_only_open_limit_buy", "reserved_micro = 0 OR (side = 'buy' AND type = 'limit' AND status = 'open')");
                    table.CheckConstraint("ck_orders_reserved_not_negative", "reserved_micro >= 0");
                    table.CheckConstraint("ck_orders_side", "side IN ('buy','sell')");
                    table.CheckConstraint("ck_orders_status", "status IN ('open','filled','cancelled','rejected')");
                    table.CheckConstraint("ck_orders_symbol_length", "char_length(symbol) BETWEEN 1 AND 32");
                    table.CheckConstraint("ck_orders_type", "type IN ('market','limit')");
                    table.ForeignKey(
                        name: "FK_orders_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "positions",
                columns: table => new
                {
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    symbol = table.Column<string>(type: "text", nullable: false),
                    quantity = table.Column<long>(type: "bigint", nullable: false),
                    committed_quantity = table.Column<long>(type: "bigint", nullable: false),
                    cost_basis_micro = table.Column<long>(type: "bigint", nullable: false),
                    realized_pnl_micro = table.Column<long>(type: "bigint", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_positions", x => new { x.account_id, x.symbol });
                    table.CheckConstraint("ck_positions_committed_not_negative", "committed_quantity >= 0");
                    table.CheckConstraint("ck_positions_committed_within_quantity", "committed_quantity <= quantity");
                    table.CheckConstraint("ck_positions_cost_basis_not_negative", "cost_basis_micro >= 0");
                    table.CheckConstraint("ck_positions_no_cost_without_shares", "quantity > 0 OR cost_basis_micro = 0");
                    table.CheckConstraint("ck_positions_quantity_not_negative", "quantity >= 0");
                    table.CheckConstraint("ck_positions_symbol_length", "char_length(symbol) BETWEEN 1 AND 32");
                    table.ForeignKey(
                        name: "FK_positions_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "fills",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    symbol = table.Column<string>(type: "text", nullable: false),
                    side = table.Column<string>(type: "text", nullable: false),
                    quantity = table.Column<long>(type: "bigint", nullable: false),
                    price = table.Column<long>(type: "bigint", nullable: false),
                    notional_micro = table.Column<long>(type: "bigint", nullable: false),
                    filled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_fills", x => x.id);
                    table.UniqueConstraint("ux_fills_entry_target", x => new { x.id, x.account_id, x.order_id });
                    table.CheckConstraint("ck_fills_notional_not_negative", "notional_micro >= 0");
                    table.CheckConstraint("ck_fills_price_positive", "price > 0");
                    table.CheckConstraint("ck_fills_quantity_positive", "quantity > 0");
                    table.CheckConstraint("ck_fills_side", "side IN ('buy','sell')");
                    table.CheckConstraint("ck_fills_symbol_length", "char_length(symbol) BETWEEN 1 AND 32");
                    table.ForeignKey(
                        name: "FK_fills_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_fills_order_match",
                        columns: x => new { x.order_id, x.account_id, x.symbol, x.side, x.quantity },
                        principalTable: "orders",
                        principalColumns: new[] { "id", "account_id", "symbol", "side", "quantity" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "idempotency_keys",
                columns: table => new
                {
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false),
                    request_hash = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: true),
                    response_status = table.Column<int>(type: "integer", nullable: true),
                    response_body = table.Column<string>(type: "jsonb", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_idempotency_keys", x => new { x.account_id, x.key });
                    table.CheckConstraint("ck_idempotency_keys_hash_length", "char_length(request_hash) BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_idempotency_keys_key_length", "char_length(key) BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_idempotency_keys_response", "(status = 'in_progress' AND response_status IS NULL AND response_body IS NULL AND completed_at IS NULL) OR (status = 'completed' AND response_status IS NOT NULL AND response_body IS NOT NULL AND completed_at IS NOT NULL)");
                    table.CheckConstraint("ck_idempotency_keys_status", "status IN ('in_progress','completed')");
                    table.ForeignKey(
                        name: "FK_idempotency_keys_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_idempotency_keys_orders_order_id",
                        column: x => x.order_id,
                        principalTable: "orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ledger_entries",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    amount_micro = table.Column<long>(type: "bigint", nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: true),
                    fill_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ledger_entries", x => x.id);
                    table.CheckConstraint("ck_ledger_entries_amount_not_zero", "amount_micro <> 0");
                    table.CheckConstraint("ck_ledger_entries_kind", "kind IN ('initial_deposit','buy_fill','sell_fill')");
                    table.CheckConstraint("ck_ledger_entries_kind_sign_link", "(kind = 'initial_deposit' AND amount_micro > 0 AND fill_id IS NULL AND order_id IS NULL) OR (kind = 'buy_fill' AND amount_micro < 0 AND fill_id IS NOT NULL AND order_id IS NOT NULL) OR (kind = 'sell_fill' AND amount_micro > 0 AND fill_id IS NOT NULL AND order_id IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_ledger_entries_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_ledger_entries_fill_match",
                        columns: x => new { x.fill_id, x.account_id, x.order_id },
                        principalTable: "fills",
                        principalColumns: new[] { "id", "account_id", "order_id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_fills_account_id",
                table: "fills",
                column: "account_id");

            migrationBuilder.CreateIndex(
                name: "IX_fills_order_id_account_id_symbol_side_quantity",
                table: "fills",
                columns: new[] { "order_id", "account_id", "symbol", "side", "quantity" });

            migrationBuilder.CreateIndex(
                name: "ux_fills_order",
                table: "fills",
                column: "order_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_idempotency_keys_order_id",
                table: "idempotency_keys",
                column: "order_id");

            migrationBuilder.CreateIndex(
                name: "ix_ledger_entries_account",
                table: "ledger_entries",
                columns: new[] { "account_id", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_ledger_entries_fill_id_account_id_order_id",
                table: "ledger_entries",
                columns: new[] { "fill_id", "account_id", "order_id" });

            migrationBuilder.CreateIndex(
                name: "ux_ledger_entries_fill",
                table: "ledger_entries",
                column: "fill_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_orders_account_cursor",
                table: "orders",
                columns: new[] { "account_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_orders_open_limit_by_symbol",
                table: "orders",
                column: "symbol",
                filter: "status = 'open' AND type = 'limit'");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_unpublished",
                table: "outbox",
                column: "id",
                filter: "published_at IS NULL");

            // Hand-written: EF cannot express triggers. History is never rewritten: ledger entries and fills are
            // append-only, orders and accounts are never deleted, and an order's state only moves forward from
            // `open` (a corrected mistake is a new row). Statement triggers also stop TRUNCATE, which row triggers
            // do not see (and TRUNCATE ... CASCADE fires them for every table it reaches).
            migrationBuilder.Sql("""
                CREATE FUNCTION forbid_change() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '% is append-only: % is not allowed', TG_TABLE_NAME, TG_OP USING ERRCODE = 'restrict_violation';
                END;
                $$;
                """);
            migrationBuilder.Sql("""
                CREATE FUNCTION forbid_delete() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '% rows are never deleted (% is not allowed)', TG_TABLE_NAME, TG_OP USING ERRCODE = 'restrict_violation';
                END;
                $$;
                """);
            migrationBuilder.Sql("""
                CREATE FUNCTION orders_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.account_id <> OLD.account_id OR NEW.symbol <> OLD.symbol OR NEW.side <> OLD.side
                       OR NEW.type <> OLD.type OR NEW.quantity <> OLD.quantity
                       OR NEW.limit_price IS DISTINCT FROM OLD.limit_price THEN
                        RAISE EXCEPTION 'an order does not change after it is placed' USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF OLD.status <> 'open' AND NEW.status <> OLD.status THEN
                        RAISE EXCEPTION 'order % is already % and stays so', OLD.id, OLD.status USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                """);
            migrationBuilder.Sql("CREATE TRIGGER ledger_entries_no_change BEFORE UPDATE OR DELETE ON ledger_entries FOR EACH ROW EXECUTE FUNCTION forbid_change();");
            migrationBuilder.Sql("CREATE TRIGGER ledger_entries_no_truncate BEFORE TRUNCATE ON ledger_entries FOR EACH STATEMENT EXECUTE FUNCTION forbid_change();");
            migrationBuilder.Sql("CREATE TRIGGER fills_no_change BEFORE UPDATE OR DELETE ON fills FOR EACH ROW EXECUTE FUNCTION forbid_change();");
            migrationBuilder.Sql("CREATE TRIGGER fills_no_truncate BEFORE TRUNCATE ON fills FOR EACH STATEMENT EXECUTE FUNCTION forbid_change();");
            migrationBuilder.Sql("CREATE TRIGGER orders_no_delete BEFORE DELETE ON orders FOR EACH ROW EXECUTE FUNCTION forbid_delete();");
            migrationBuilder.Sql("CREATE TRIGGER orders_no_truncate BEFORE TRUNCATE ON orders FOR EACH STATEMENT EXECUTE FUNCTION forbid_delete();");
            migrationBuilder.Sql("CREATE TRIGGER orders_guard BEFORE UPDATE ON orders FOR EACH ROW EXECUTE FUNCTION orders_guard();");
            migrationBuilder.Sql("CREATE TRIGGER accounts_no_delete BEFORE DELETE ON accounts FOR EACH ROW EXECUTE FUNCTION forbid_delete();");
            migrationBuilder.Sql("CREATE TRIGGER accounts_no_truncate BEFORE TRUNCATE ON accounts FOR EACH STATEMENT EXECUTE FUNCTION forbid_delete();");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "idempotency_keys");

            migrationBuilder.DropTable(
                name: "ledger_entries");

            migrationBuilder.DropTable(
                name: "outbox");

            migrationBuilder.DropTable(
                name: "positions");

            migrationBuilder.DropTable(
                name: "fills");

            migrationBuilder.DropTable(
                name: "orders");

            migrationBuilder.DropTable(
                name: "accounts");

            migrationBuilder.Sql("DROP FUNCTION IF EXISTS orders_guard();");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS forbid_delete();");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS forbid_change();"); // the triggers went with their tables
        }
    }
}
