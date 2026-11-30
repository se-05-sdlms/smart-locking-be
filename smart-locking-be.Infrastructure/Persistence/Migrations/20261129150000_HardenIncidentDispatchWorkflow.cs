using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace smart_locking_be.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HardenIncidentDispatchWorkflow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GuestLookupTokenHash",
                table: "Incident",
                type: "character varying",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AlterColumn<bool>(
                name: "IsPublic",
                table: "IncidentAction",
                type: "boolean",
                nullable: false,
                defaultValue: false,
                oldClrType: typeof(bool),
                oldType: "boolean",
                oldDefaultValue: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AssignedAt",
                table: "LockerDispatch",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AssignedByUserId",
                table: "LockerDispatch",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Version",
                table: "LockerDispatch",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateIndex(
                name: "IX_Incident_GuestLookupTokenHash",
                table: "Incident",
                column: "GuestLookupTokenHash");

            migrationBuilder.CreateIndex(
                name: "IX_LockerDispatch_AssignedByUserId",
                table: "LockerDispatch",
                column: "AssignedByUserId");

            migrationBuilder.AddForeignKey(
                name: "FK_LockerDispatch_User_AssignedByUserId",
                table: "LockerDispatch",
                column: "AssignedByUserId",
                principalTable: "User",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            // Legacy history defaults to internal; only keep proven public milestones visible.
            migrationBuilder.Sql("""
                UPDATE "IncidentAction"
                SET "IsPublic" = CASE
                    WHEN "ActionType" IN (
                        'Created',
                        'SiteVisitRequested',
                        'DispatchAssigned',
                        'OperatorEnRoute',
                        'OperatorOnSite',
                        'DispatchSynced',
                        'MaintenanceCreated',
                        'EmergencyUnlockAttempted',
                        'SiteVisitAutoQueued',
                        'AutoResolved'
                    ) THEN TRUE
                    WHEN "ActionType" = 'StatusChanged' AND COALESCE("ToStatus", '') <> 'Escalated' THEN TRUE
                    ELSE FALSE
                END;
                """);

            // Detect duplicate active dispatches per locker BEFORE creating the unique partial index.
            // Read-only preflight query for operators:
            //   SELECT "LockerId", "Id" AS "DispatchId", "Status", "OperatorUserId", "CreatedAt", "DepartedAt", "ArrivedAt"
            //   FROM "LockerDispatch"
            //   WHERE "Status" IN ('Queued', 'EnRoute', 'OnSite')
            //     AND "LockerId" IN (
            //       SELECT "LockerId" FROM "LockerDispatch"
            //       WHERE "Status" IN ('Queued', 'EnRoute', 'OnSite')
            //       GROUP BY "LockerId" HAVING COUNT(*) > 1
            //     )
            //   ORDER BY "LockerId", "CreatedAt";
            // Aborts with conflicting IDs in the exception message so history is never silently discarded.
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    v_conflicts text;
                BEGIN
                    SELECT string_agg(
                        format('locker=%s dispatch=%s status=%s op=%s created=%s',
                               d."LockerId", d."Id", d."Status", COALESCE(d."OperatorUserId"::text, 'null'), d."CreatedAt"),
                        '; '
                    )
                    INTO v_conflicts
                    FROM "LockerDispatch" d
                    WHERE d."Status" IN ('Queued', 'EnRoute', 'OnSite')
                      AND d."LockerId" IN (
                          SELECT "LockerId"
                          FROM "LockerDispatch"
                          WHERE "Status" IN ('Queued', 'EnRoute', 'OnSite')
                          GROUP BY "LockerId"
                          HAVING COUNT(*) > 1
                      );

                    IF v_conflicts IS NOT NULL THEN
                        RAISE EXCEPTION 'Detected duplicate active LockerDispatch rows (%). Resolve conflicts manually before creating UX_LockerDispatch_LockerId_Active.', v_conflicts;
                    END IF;
                END $$;
                """);

            migrationBuilder.CreateIndex(
                name: "UX_LockerDispatch_LockerId_Active",
                table: "LockerDispatch",
                column: "LockerId",
                unique: true,
                filter: "\"Status\" IN ('Queued', 'EnRoute', 'OnSite')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_LockerDispatch_LockerId_Active",
                table: "LockerDispatch");

            migrationBuilder.DropForeignKey(
                name: "FK_LockerDispatch_User_AssignedByUserId",
                table: "LockerDispatch");

            migrationBuilder.DropIndex(
                name: "IX_LockerDispatch_AssignedByUserId",
                table: "LockerDispatch");

            migrationBuilder.DropIndex(
                name: "IX_Incident_GuestLookupTokenHash",
                table: "Incident");

            migrationBuilder.DropColumn(
                name: "AssignedAt",
                table: "LockerDispatch");

            migrationBuilder.DropColumn(
                name: "AssignedByUserId",
                table: "LockerDispatch");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "LockerDispatch");

            migrationBuilder.DropColumn(
                name: "GuestLookupTokenHash",
                table: "Incident");

            migrationBuilder.AlterColumn<bool>(
                name: "IsPublic",
                table: "IncidentAction",
                type: "boolean",
                nullable: false,
                defaultValue: true,
                oldClrType: typeof(bool),
                oldType: "boolean",
                oldDefaultValue: false);
        }
    }
}
