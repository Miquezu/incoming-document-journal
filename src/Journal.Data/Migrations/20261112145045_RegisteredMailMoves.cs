using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Journal.Data.Migrations
{
    /// <inheritdoc />
    public partial class RegisteredMailMoves : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "move_attempt_at",
                table: "registered_mail_folders",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "move_directory_id",
                table: "registered_mail_folders",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "move_error",
                table: "registered_mail_folders",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "move_number",
                table: "registered_mail_folders",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "move_year",
                table: "registered_mail_folders",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "owner_number",
                table: "registered_mail_folders",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "owner_year",
                table: "registered_mail_folders",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Откат потеряет планы восстановления и исходную идентичность маркеров перенесённых папок. Откат миграции запрещён.");
        }
    }
}
