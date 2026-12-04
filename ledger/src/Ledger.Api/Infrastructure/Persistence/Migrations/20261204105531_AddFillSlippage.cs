using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ledger.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFillSlippage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<short>(
                name: "slippage_bps",
                table: "fills",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddCheckConstraint(
                name: "ck_fills_slippage_range",
                table: "fills",
                sql: "slippage_bps BETWEEN 0 AND 9999");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_fills_slippage_range",
                table: "fills");

            migrationBuilder.DropColumn(
                name: "slippage_bps",
                table: "fills");
        }
    }
}
