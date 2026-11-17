using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Journal.Data.Migrations
{
    /// <inheritdoc />
    public partial class TripOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_documents_is_order_is_memo_is_outgoing_registration_year_registration_number",
                table: "documents");

            migrationBuilder.AddColumn<bool>(
                name: "is_trip_order",
                table: "registered_mail_folders",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "is_trip_order",
                table: "documents",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "is_trip_order",
                table: "audit",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "document_trips",
                columns: table => new
                {
                    document_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    position = table.Column<int>(type: "INTEGER", nullable: false),
                    employee_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    full_name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, defaultValue: ""),
                    trip_from = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    trip_to = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    city = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false, defaultValue: ""),
                    organization = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false, defaultValue: "")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_document_trips", x => new { x.document_id, x.position });
                    table.CheckConstraint("trip_dates", "trip_from IS NULL OR trip_to IS NULL OR trip_to >= trip_from");
                    table.CheckConstraint("trip_person", "(employee_id IS NULL OR full_name='') AND length(full_name)<=200 AND length(city)<=500 AND length(organization)<=500");
                    table.CheckConstraint("trip_position", "position BETWEEN 0 AND 499");
                    table.ForeignKey(
                        name: "FK_document_trips_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_document_trips_employees_employee_id",
                        column: x => x.employee_id,
                        principalTable: "employees",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "trip_order_annual_counters",
                columns: table => new
                {
                    year = table.Column<int>(type: "INTEGER", nullable: false),
                    last_number = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_trip_order_annual_counters", x => x.year);
                    table.CheckConstraint("trip_order_counter_identity", "year BETWEEN 1900 AND 9999 AND last_number > 0");
                });

            migrationBuilder.CreateTable(
                name: "trip_order_registration_reservations",
                columns: table => new
                {
                    year = table.Column<int>(type: "INTEGER", nullable: false),
                    number = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_trip_order_registration_reservations", x => new { x.year, x.number });
                    table.CheckConstraint("trip_order_reservation_identity", "number > 0 AND year BETWEEN 1900 AND 9999");
                });

            migrationBuilder.CreateIndex(
                name: "IX_documents_is_trip_order_is_order_is_memo_is_outgoing_registration_year_registration_number",
                table: "documents",
                columns: new[] { "is_trip_order", "is_order", "is_memo", "is_outgoing", "registration_year", "registration_number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_document_trips_document_id_employee_id",
                table: "document_trips",
                columns: new[] { "document_id", "employee_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_document_trips_employee_id",
                table: "document_trips",
                column: "employee_id");
            migrationBuilder.Sql("""
                DROP TRIGGER validate_document_kind_insert;
                DROP TRIGGER validate_document_kind_update;
                CREATE TRIGGER validate_document_kind_insert BEFORE INSERT ON documents
                WHEN NEW.is_trip_order NOT IN (0,1) OR NEW.is_order NOT IN (0,1) OR NEW.is_memo NOT IN (0,1) OR NEW.is_outgoing NOT IN (0,1)
                    OR NEW.is_trip_order+NEW.is_order+NEW.is_memo+NEW.is_outgoing>1
                    OR NOT ((NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                        (NEW.is_outgoing=1 AND NEW.nomenclature_code IN ('01','02','03','04','05','06','07')))
                BEGIN SELECT RAISE(ABORT, 'Invalid document section or nomenclature code'); END;
                CREATE TRIGGER validate_document_kind_update BEFORE UPDATE OF is_trip_order,is_order,is_memo,is_outgoing,nomenclature_code ON documents
                WHEN NEW.is_trip_order<>OLD.is_trip_order OR NEW.is_order<>OLD.is_order OR NEW.is_memo<>OLD.is_memo OR NEW.is_outgoing<>OLD.is_outgoing
                    OR NOT ((NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                        (NEW.is_outgoing=1 AND NEW.nomenclature_code IN ('01','02','03','04','05','06','07')))
                BEGIN SELECT RAISE(ABORT, 'Document section is immutable; invalid nomenclature code'); END;

                DROP TRIGGER reserve_registration_insert;
                DROP TRIGGER reserve_registration_update;
                CREATE TRIGGER reserve_registration_insert BEFORE INSERT ON documents
                WHEN NEW.is_outgoing=0 AND NEW.is_memo=0 AND NEW.is_order=0 AND NEW.is_trip_order=0
                BEGIN
                    SELECT RAISE(ABORT, 'Registration number was already used')
                    WHERE NEW.registration_number <= coalesce((SELECT reserved_through FROM annual_counters WHERE year=NEW.registration_year),0)
                        OR EXISTS(SELECT 1 FROM registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                CREATE TRIGGER reserve_registration_update BEFORE UPDATE OF registration_year,registration_number ON documents
                WHEN NEW.is_outgoing=0 AND NEW.is_memo=0 AND NEW.is_order=0 AND NEW.is_trip_order=0
                    AND (NEW.registration_year<>OLD.registration_year OR NEW.registration_number<>OLD.registration_number)
                BEGIN
                    SELECT RAISE(ABORT, 'Registration number was already used')
                    WHERE NEW.registration_number <= coalesce((SELECT reserved_through FROM annual_counters WHERE year=NEW.registration_year),0)
                        OR EXISTS(SELECT 1 FROM registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;

                CREATE TRIGGER protect_trip_order_counter_update BEFORE UPDATE ON trip_order_annual_counters
                WHEN NEW.year<>OLD.year OR NEW.last_number<OLD.last_number
                BEGIN SELECT RAISE(ABORT, 'Trip order annual counters cannot be reset'); END;
                CREATE TRIGGER protect_trip_order_counter_delete BEFORE DELETE ON trip_order_annual_counters
                BEGIN SELECT RAISE(ABORT, 'Trip order annual counters cannot be deleted'); END;
                CREATE TRIGGER protect_trip_order_reservation_update BEFORE UPDATE ON trip_order_registration_reservations
                BEGIN SELECT RAISE(ABORT, 'Trip order registration reservations are permanent'); END;
                CREATE TRIGGER protect_trip_order_reservation_delete BEFORE DELETE ON trip_order_registration_reservations
                BEGIN SELECT RAISE(ABORT, 'Trip order registration reservations are permanent'); END;
                CREATE TRIGGER reserve_trip_order_insert BEFORE INSERT ON documents WHEN NEW.is_trip_order=1
                BEGIN
                    SELECT RAISE(ABORT, 'Trip order registration number was already used')
                    WHERE EXISTS(SELECT 1 FROM trip_order_registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO trip_order_registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO trip_order_annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                CREATE TRIGGER reserve_trip_order_update BEFORE UPDATE OF registration_year,registration_number ON documents
                WHEN NEW.is_trip_order=1 AND (NEW.registration_year<>OLD.registration_year OR NEW.registration_number<>OLD.registration_number)
                BEGIN
                    SELECT RAISE(ABORT, 'Trip order registration number was already used')
                    WHERE EXISTS(SELECT 1 FROM trip_order_registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO trip_order_registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO trip_order_annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                """);
            foreach (var action in new[] { "INSERT", "UPDATE" })
            {
                migrationBuilder.Sql($"""
                    CREATE TRIGGER validate_trip_order_{action.ToLowerInvariant()} BEFORE {action} ON documents
                    WHEN NEW.is_trip_order=1 AND NOT (typeof(NEW.registration_number)='integer' AND length(NEW.title)<=500
                        AND NEW.incoming_date IS NULL AND NEW.incoming_number='' AND NEW.sender='' AND NEW.recipient='' AND NEW.executor='' AND NEW.content='')
                    BEGIN SELECT RAISE(ABORT, 'Invalid trip order fields'); END;
                    CREATE TRIGGER validate_trip_{action.ToLowerInvariant()} BEFORE {action} ON document_trips
                    WHEN NOT EXISTS(SELECT 1 FROM documents WHERE id=NEW.document_id AND is_trip_order=1)
                        OR EXISTS(SELECT 1 FROM document_trips t
                            LEFT JOIN employees e ON e.id=t.employee_id
                            WHERE t.document_id=NEW.document_id AND t.position<>NEW.position
                                AND lower(trim(coalesce(e.full_name,t.full_name)))<>''
                                AND lower(trim(coalesce(e.full_name,t.full_name)))=
                                    lower(trim(coalesce((SELECT full_name FROM employees WHERE id=NEW.employee_id),NEW.full_name))))
                    BEGIN SELECT RAISE(ABORT, 'Invalid trip section or duplicate person'); END;
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Downgrade would discard trip orders and permanent reservations. No data was removed.");
        }
    }
}
