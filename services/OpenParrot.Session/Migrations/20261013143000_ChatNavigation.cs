using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenParrot.Session.Migrations;

public partial class ChatNavigation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(name: "SortPosition", table: "ChatSessions", type: "bigint", nullable: true);
        migrationBuilder.CreateTable(name: "ChatNavigationGroups", columns: table => new
        {
            Id = table.Column<long>(type: "bigint", nullable: false).Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
            UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
            AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
            GroupKey = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
            Collapsed = table.Column<bool>(type: "boolean", nullable: true),
            ManualOrder = table.Column<bool>(type: "boolean", nullable: false),
            Revision = table.Column<long>(type: "bigint", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_ChatNavigationGroups", x => x.Id));
        migrationBuilder.CreateIndex(name: "IX_ChatNavigationGroups_UserId_AgentId_GroupKey", table: "ChatNavigationGroups",
            columns: new[] { "UserId", "AgentId", "GroupKey" }, unique: true);
        migrationBuilder.CreateIndex(name: "IX_ChatSessions_UserId_AgentId_Channel_ProjectId_SortPosition_Id", table: "ChatSessions",
            columns: new[] { "UserId", "AgentId", "Channel", "ProjectId", "SortPosition", "Id" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("ChatNavigationGroups");
        migrationBuilder.DropIndex(name: "IX_ChatSessions_UserId_AgentId_Channel_ProjectId_SortPosition_Id", table: "ChatSessions");
        migrationBuilder.DropColumn(name: "SortPosition", table: "ChatSessions");
    }
}
