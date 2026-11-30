using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Roamint.Receipts.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddInboxFailureReason : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "failure_reason",
                schema: "receipts",
                table: "inbox_items",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "failure_reason",
                schema: "receipts",
                table: "inbox_items");
        }
    }
}
