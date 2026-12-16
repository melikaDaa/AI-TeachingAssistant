using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.TeachingAssistant.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ImageOutcomeCountsFix : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ImageGeneratedCount",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ImageRequestedCount",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ImageStorageFailedCount",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ImageStoredCount",
                table: "UsageEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ImageGeneratedCount",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "ImageRequestedCount",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "ImageStorageFailedCount",
                table: "UsageEvents");

            migrationBuilder.DropColumn(
                name: "ImageStoredCount",
                table: "UsageEvents");
        }
    }
}
