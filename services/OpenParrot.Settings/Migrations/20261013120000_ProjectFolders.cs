using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Settings.Migrations;

public partial class ProjectFolders : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "FolderPath", table: "Projects", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>(name: "FolderPathKey", table: "Projects", type: "text", nullable: true,
            computedColumnSql: "lower(\"FolderPath\")", stored: true);
        migrationBuilder.AddColumn<bool>(name: "FolderProvisioned", table: "Projects", type: "boolean", nullable: false, defaultValue: false);
        migrationBuilder.CreateIndex(name: "IX_Projects_UserId_FolderPathKey", table: "Projects", columns: ["UserId", "FolderPathKey"], unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_Projects_UserId_FolderPathKey", table: "Projects");
        migrationBuilder.DropColumn(name: "FolderPathKey", table: "Projects");
        migrationBuilder.DropColumn(name: "FolderPath", table: "Projects");
        migrationBuilder.DropColumn(name: "FolderProvisioned", table: "Projects");
    }
}
