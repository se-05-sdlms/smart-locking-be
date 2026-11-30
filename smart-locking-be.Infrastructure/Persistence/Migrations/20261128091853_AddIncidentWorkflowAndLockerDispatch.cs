using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace smart_locking_be.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddIncidentWorkflowAndLockerDispatch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsPublic",
                table: "IncidentAction",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AcknowledgedAt",
                table: "Incident",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Category",
                table: "Incident",
                type: "character varying",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HandlingMode",
                table: "Incident",
                type: "character varying",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<Guid>(
                name: "LockerDispatchId",
                table: "Incident",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReferenceCode",
                table: "Incident",
                type: "character varying",
                maxLength: 20,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "RequiresSiteVisit",
                table: "Incident",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "WorkflowStage",
                table: "Incident",
                type: "character varying",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "LockerDispatch",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    LockerId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperatorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying", nullable: false),
                    EstimatedMinutes = table.Column<int>(type: "integer", nullable: true),
                    EstimatedArrivalAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DepartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ArrivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Notes = table.Column<string>(type: "character varying", maxLength: 2000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LockerDispatch", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LockerDispatch_Locker_LockerId",
                        column: x => x.LockerId,
                        principalTable: "Locker",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LockerDispatch_User_OperatorUserId",
                        column: x => x.OperatorUserId,
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Incident_LockerDispatchId",
                table: "Incident",
                column: "LockerDispatchId");

            migrationBuilder.CreateIndex(
                name: "IX_Incident_ReferenceCode",
                table: "Incident",
                column: "ReferenceCode");

            migrationBuilder.CreateIndex(
                name: "IX_LockerDispatch_LockerId_Status",
                table: "LockerDispatch",
                columns: new[] { "LockerId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_LockerDispatch_OperatorUserId_Status",
                table: "LockerDispatch",
                columns: new[] { "OperatorUserId", "Status" });

            migrationBuilder.AddForeignKey(
                name: "FK_Incident_LockerDispatch_LockerDispatchId",
                table: "Incident",
                column: "LockerDispatchId",
                principalTable: "LockerDispatch",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.Sql("""
                UPDATE "Incident"
                SET "ReferenceCode" = 'INC-' || UPPER(SUBSTRING(REPLACE("Id"::text, '-', ''), 1, 8))
                WHERE "ReferenceCode" = '' OR "ReferenceCode" IS NULL;

                UPDATE "Incident"
                SET "WorkflowStage" = CASE "Status"
                    WHEN 'Resolved' THEN 'Resolved'
                    WHEN 'Escalated' THEN 'EscalatedToAdmin'
                    WHEN 'Investigating' THEN 'Acknowledged'
                    ELSE 'Submitted'
                END
                WHERE "WorkflowStage" = '' OR "WorkflowStage" IS NULL;

                UPDATE "Incident"
                SET "HandlingMode" = CASE LOWER("Type")
                    WHEN 'locker' THEN 'OnSiteRequired'
                    WHEN 'dooropentoolong' THEN 'OnSiteRequired'
                    WHEN 'compartment' THEN 'RemoteThenOnSite'
                    WHEN 'retrieval' THEN 'RemoteThenOnSite'
                    WHEN 'return' THEN 'RemoteThenOnSite'
                    ELSE 'Remote'
                END
                WHERE "HandlingMode" = '' OR "HandlingMode" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Incident_LockerDispatch_LockerDispatchId",
                table: "Incident");

            migrationBuilder.DropTable(
                name: "LockerDispatch");

            migrationBuilder.DropIndex(
                name: "IX_Incident_LockerDispatchId",
                table: "Incident");

            migrationBuilder.DropIndex(
                name: "IX_Incident_ReferenceCode",
                table: "Incident");

            migrationBuilder.DropColumn(
                name: "IsPublic",
                table: "IncidentAction");

            migrationBuilder.DropColumn(
                name: "AcknowledgedAt",
                table: "Incident");

            migrationBuilder.DropColumn(
                name: "Category",
                table: "Incident");

            migrationBuilder.DropColumn(
                name: "HandlingMode",
                table: "Incident");

            migrationBuilder.DropColumn(
                name: "LockerDispatchId",
                table: "Incident");

            migrationBuilder.DropColumn(
                name: "ReferenceCode",
                table: "Incident");

            migrationBuilder.DropColumn(
                name: "RequiresSiteVisit",
                table: "Incident");

            migrationBuilder.DropColumn(
                name: "WorkflowStage",
                table: "Incident");
        }
    }
}
