using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.TeachingAssistant.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TokenManagementAccounting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Attempts",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "DurationMs",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "FinishReason",
                table: "UsageEvents",
                type: "TEXT",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "GenerationJobId",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LessonId",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RequestedMaxTokens",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TotalTokens",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_UsageEvents_LessonId",
                table: "UsageEvents",
                column: "LessonId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UsageEvents_LessonId",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "Attempts",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "DurationMs",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "FinishReason",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "GenerationJobId",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "LessonId",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "RequestedMaxTokens",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "TotalTokens",
                table: "UsageEvents");
        }
    }
}
