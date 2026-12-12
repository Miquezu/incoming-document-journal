using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Journal.Data.Migrations;

public partial class LocalJournalAttachments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "document_users");
        migrationBuilder.DropTable(name: "sessions");
        migrationBuilder.DropTable(name: "users");
        // A provider table rebuild would drop the hand-written registration triggers.
        migrationBuilder.Sql("ALTER TABLE documents DROP COLUMN all_users;");
        migrationBuilder.AddColumn<string>(name: "local_hash", table: "attachments", type: "TEXT", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Удалённые учётные записи и права доступа нельзя восстановить откатом схемы.");
}
