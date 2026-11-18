using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.TeachingAssistant.Infrastructure.Migrations;

/// <summary>Rebuilds stored-image foreign keys to target the existing single-column primary keys.</summary>
public partial class FixStoredImageForeignKeys : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Normalize the legacy composite parent indexes before rebuilding the child table.
        migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_Lessons_TeacherId_Id\";");
        migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_TeachingPackages_LessonId_Id\";");

        migrationBuilder.CreateTable(
            name: "StoredImages_Fixed",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false).Annotation("Sqlite:Autoincrement", true),
                FileName = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                TeacherId = table.Column<int>(type: "INTEGER", nullable: false),
                LessonId = table.Column<int>(type: "INTEGER", nullable: false),
                TeachingPackageId = table.Column<int>(type: "INTEGER", nullable: false),
                Status = table.Column<int>(type: "INTEGER", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StoredImages_Fixed", x => x.Id);
                table.ForeignKey("FK_StoredImages_Teachers_TeacherId", x => x.TeacherId, "Teachers", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_StoredImages_Lessons_LessonId", x => x.LessonId, "Lessons", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_StoredImages_TeachingPackages_TeachingPackageId", x => x.TeachingPackageId, "TeachingPackages", "Id", onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.Sql("INSERT INTO \"StoredImages_Fixed\" (\"Id\", \"FileName\", \"TeacherId\", \"LessonId\", \"TeachingPackageId\", \"Status\", \"CreatedAt\", \"UpdatedAt\") SELECT \"Id\", \"FileName\", \"TeacherId\", \"LessonId\", \"TeachingPackageId\", \"Status\", \"CreatedAt\", \"UpdatedAt\" FROM \"StoredImages\";");
        migrationBuilder.DropTable("StoredImages");
        migrationBuilder.RenameTable(name: "StoredImages_Fixed", newName: "StoredImages");
        migrationBuilder.CreateIndex("IX_StoredImages_FileName", "StoredImages", "FileName", unique: true);
        migrationBuilder.CreateIndex("IX_StoredImages_LessonId", "StoredImages", "LessonId");
        migrationBuilder.CreateIndex("IX_StoredImages_TeacherId_Status", "StoredImages", new[] { "TeacherId", "Status" });
        migrationBuilder.CreateIndex("IX_StoredImages_TeachingPackageId", "StoredImages", "TeachingPackageId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Down migration intentionally omitted: reconstructing the previous composite constraints
        // is unsafe on the currently reported SQLite schema.
        throw new NotSupportedException("This SQLite ownership-key repair cannot be safely rolled back automatically.");
    }
}
