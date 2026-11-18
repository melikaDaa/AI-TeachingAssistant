using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AI.TeachingAssistant.Infrastructure.Migrations;

public partial class StoredImageOwnership : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // SQLite composite foreign keys need a declared matching unique parent key. The image
        // owner is checked against its LessonId in the application; reference the stable PK here.
        migrationBuilder.CreateIndex("IX_TeachingPackages_LessonId_Id", "TeachingPackages", new[] { "LessonId", "Id" }, unique: true);

        migrationBuilder.CreateTable(
            name: "StoredImages",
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
                table.PrimaryKey("PK_StoredImages", x => x.Id);
                table.ForeignKey("FK_StoredImages_Lessons_LessonId", x => x.LessonId, "Lessons", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_StoredImages_Teachers_TeacherId", x => x.TeacherId, "Teachers", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_StoredImages_TeachingPackages_TeachingPackageId", x => x.TeachingPackageId, "TeachingPackages", "Id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex("IX_StoredImages_FileName", "StoredImages", "FileName", unique: true);
        migrationBuilder.CreateIndex("IX_StoredImages_LessonId", "StoredImages", "LessonId");
        migrationBuilder.CreateIndex("IX_StoredImages_TeacherId_Status", "StoredImages", new[] { "TeacherId", "Status" });
        migrationBuilder.CreateIndex("IX_StoredImages_TeachingPackageId", "StoredImages", "TeachingPackageId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("StoredImages");
    }
}
