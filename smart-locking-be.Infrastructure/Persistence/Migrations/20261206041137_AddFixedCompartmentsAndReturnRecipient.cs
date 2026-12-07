using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace smart_locking_be.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFixedCompartmentsAndReturnRecipient : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RecipientNameSnapshot",
                table: "ReturnRequest",
                type: "character varying",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RecipientPhone",
                table: "ReturnRequest",
                type: "character varying",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RecipientUserId",
                table: "ReturnRequest",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TargetLockerId",
                table: "ResidentSubscription",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AssignedResidentProfileId",
                table: "LockerCompartment",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReturnRequest_RecipientUserId",
                table: "ReturnRequest",
                column: "RecipientUserId");

            migrationBuilder.CreateIndex(
                name: "IX_LockerCompartment_AssignedResidentProfileId",
                table: "LockerCompartment",
                column: "AssignedResidentProfileId");

            migrationBuilder.AddForeignKey(
                name: "FK_LockerCompartment_ResidentProfile_AssignedResidentProfileId",
                table: "LockerCompartment",
                column: "AssignedResidentProfileId",
                principalTable: "ResidentProfile",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_ReturnRequest_User_RecipientUserId",
                table: "ReturnRequest",
                column: "RecipientUserId",
                principalTable: "User",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.Sql(@"
DO $$
DECLARE
    rec RECORD;
BEGIN
    FOR rec IN
        SELECT rp.""Id"" AS resident_id,
               rp.""RegisteredLockerId"" AS locker_id,
               COALESCE(MAX(rs.""MaxActiveParcelsSnapshot""), 1) AS max_slots
        FROM ""ResidentProfile"" rp
        INNER JOIN ""ResidentSubscription"" rs
            ON rs.""ResidentProfileId"" = rp.""Id""
           AND rs.""Status"" = 'Active'
           AND rs.""EndDate"" > NOW()
        WHERE rp.""RegisteredLockerId"" IS NOT NULL
          AND NOT EXISTS (
              SELECT 1 FROM ""LockerCompartment"" lc
              WHERE lc.""AssignedResidentProfileId"" = rp.""Id""
          )
        GROUP BY rp.""Id"", rp.""RegisteredLockerId""
    LOOP
        UPDATE ""LockerCompartment""
        SET ""AssignedResidentProfileId"" = rec.resident_id
        WHERE ""Id"" IN (
            SELECT ""Id""
            FROM ""LockerCompartment""
            WHERE ""LockerId"" = rec.locker_id
              AND ""OperationalStatus"" = 'Operational'
              AND ""AssignedResidentProfileId"" IS NULL
            ORDER BY ""Code""
            LIMIT rec.max_slots
        );
    END LOOP;
END $$;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_LockerCompartment_ResidentProfile_AssignedResidentProfileId",
                table: "LockerCompartment");

            migrationBuilder.DropForeignKey(
                name: "FK_ReturnRequest_User_RecipientUserId",
                table: "ReturnRequest");

            migrationBuilder.DropIndex(
                name: "IX_ReturnRequest_RecipientUserId",
                table: "ReturnRequest");

            migrationBuilder.DropIndex(
                name: "IX_LockerCompartment_AssignedResidentProfileId",
                table: "LockerCompartment");

            migrationBuilder.DropColumn(
                name: "RecipientNameSnapshot",
                table: "ReturnRequest");

            migrationBuilder.DropColumn(
                name: "RecipientPhone",
                table: "ReturnRequest");

            migrationBuilder.DropColumn(
                name: "RecipientUserId",
                table: "ReturnRequest");

            migrationBuilder.DropColumn(
                name: "TargetLockerId",
                table: "ResidentSubscription");

            migrationBuilder.DropColumn(
                name: "AssignedResidentProfileId",
                table: "LockerCompartment");
        }
    }
}
