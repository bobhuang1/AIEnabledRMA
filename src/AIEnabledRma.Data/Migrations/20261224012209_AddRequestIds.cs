using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIEnabledRma.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRequestIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "request_id",
                table: "triage_refusals",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "request_id",
                table: "mcp_tool_calls",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_mcp_tool_calls_request_id",
                table: "mcp_tool_calls",
                column: "request_id");

            migrationBuilder.CreateIndex(
                name: "ix_triage_refusals_request_id",
                table: "triage_refusals",
                column: "request_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_mcp_tool_calls_request_id",
                table: "mcp_tool_calls");

            migrationBuilder.DropIndex(
                name: "ix_triage_refusals_request_id",
                table: "triage_refusals");

            migrationBuilder.DropColumn(
                name: "request_id",
                table: "triage_refusals");

            migrationBuilder.DropColumn(
                name: "request_id",
                table: "mcp_tool_calls");
        }
    }
}
