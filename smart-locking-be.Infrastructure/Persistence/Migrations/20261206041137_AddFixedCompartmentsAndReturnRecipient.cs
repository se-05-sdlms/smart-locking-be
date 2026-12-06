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
