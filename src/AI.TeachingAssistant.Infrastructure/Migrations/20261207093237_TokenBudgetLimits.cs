using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.TeachingAssistant.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TokenBudgetLimits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsRegeneration",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "RequestedMaxInputTokens",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "ReservedBudgetMicros",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReservedCompletionTokens",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ReservedPromptTokens",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ReservedTotalTokens",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsRegeneration",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "RequestedMaxInputTokens",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "ReservedBudgetMicros",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "ReservedCompletionTokens",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "ReservedPromptTokens",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "ReservedTotalTokens",
                table: "UsageEvents");
        }
    }
}
