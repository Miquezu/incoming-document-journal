using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Journal.Data.Migrations
{
    /// <inheritdoc />
    public partial class CustomerOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "customer_orders",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    title = table.Column<string>(type: "TEXT", nullable: false),
                    customer = table.Column<string>(type: "TEXT", nullable: false),
                    number = table.Column<string>(type: "TEXT", nullable: false),
                    description = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_customer_orders", x => x.id);
                    table.CheckConstraint("customer_order_fields", "length(title) BETWEEN 1 AND 500\nAND title = trim(title, char(9,10,11,12,13,32,133,160,5760,8192,8193,8194,8195,8196,8197,8198,8199,8200,8201,8202,8232,8233,8239,8287,12288))\nAND length(customer) <= 500\nAND length(number) <= 100\nAND length(description) <= 4000\nAND instr(title, char(0)) = 0 AND instr(customer, char(0)) = 0\nAND instr(number, char(0)) = 0 AND instr(description, char(0)) = 0\nAND version > 0");
                });

            migrationBuilder.CreateTable(
                name: "customer_order_documents",
                columns: table => new
                {
                    order_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    document_id = table.Column<Guid>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_customer_order_documents", x => new { x.order_id, x.document_id });
                    table.ForeignKey(
                        name: "FK_customer_order_documents_customer_orders_order_id",
                        column: x => x.order_id,
                        principalTable: "customer_orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_customer_order_documents_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_customer_order_documents_document_id",
                table: "customer_order_documents",
                column: "document_id");

            migrationBuilder.Sql("""
                CREATE TRIGGER validate_customer_order_document_insert BEFORE INSERT ON customer_order_documents
                WHEN NOT EXISTS (SELECT 1 FROM documents WHERE id=NEW.document_id AND is_memo=0 AND is_order=0 AND is_trip_order=0)
                BEGIN SELECT RAISE(ABORT, 'Only registered incoming and outgoing documents can be linked to customer orders'); END;
                CREATE TRIGGER validate_customer_order_document_update BEFORE UPDATE OF document_id ON customer_order_documents
                WHEN NOT EXISTS (SELECT 1 FROM documents WHERE id=NEW.document_id AND is_memo=0 AND is_order=0 AND is_trip_order=0)
                BEGIN SELECT RAISE(ABORT, 'Only registered incoming and outgoing documents can be linked to customer orders'); END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Откат потеряет заказы и связи с документами. Откат миграции запрещён.");
        }
    }
}
