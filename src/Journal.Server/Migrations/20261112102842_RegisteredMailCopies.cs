using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Journal.Data.Migrations
{
    /// <inheritdoc />
    public partial class RegisteredMailCopies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "copied_at",
                table: "attachments",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "copy_error",
                table: "attachments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "copy_hash",
                table: "attachments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "copy_name",
                table: "attachments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "registered_mail_folders",
                columns: table => new
                {
                    document_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    root = table.Column<string>(type: "TEXT", nullable: false),
                    registration_year = table.Column<int>(type: "INTEGER", nullable: false),
                    registration_number = table.Column<long>(type: "INTEGER", nullable: false),
                    token = table.Column<string>(type: "TEXT", nullable: false),
                    resolved_root = table.Column<string>(type: "TEXT", nullable: true),
                    folder_ready = table.Column<bool>(type: "INTEGER", nullable: false),
                    last_error = table.Column<string>(type: "TEXT", nullable: true),
                    last_attempt_at = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_registered_mail_folders", x => x.document_id);
                    table.ForeignKey(
                        name: "FK_registered_mail_folders_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "registered_mail_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "INTEGER", nullable: false),
                    root = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_registered_mail_settings", x => x.id);
                    table.CheckConstraint("single_mail_setting", "id = 1");
                });

            migrationBuilder.CreateIndex(
                name: "IX_registered_mail_folders_token",
                table: "registered_mail_folders",
                column: "token",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "registered_mail_folders");

            migrationBuilder.DropTable(
                name: "registered_mail_settings");

            migrationBuilder.DropColumn(
                name: "copied_at",
                table: "attachments");

            migrationBuilder.DropColumn(
                name: "copy_error",
                table: "attachments");

            migrationBuilder.DropColumn(
                name: "copy_hash",
                table: "attachments");

            migrationBuilder.DropColumn(
                name: "copy_name",
                table: "attachments");
        }
    }
}
