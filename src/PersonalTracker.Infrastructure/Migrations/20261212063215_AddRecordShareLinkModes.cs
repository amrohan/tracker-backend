using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PersonalTracker.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddRecordShareLinkModes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "RecordId",
                table: "ShareLinks",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresSignIn",
                table: "ShareLinks",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_ShareLinks_RecordId_OwnerId",
                table: "ShareLinks",
                columns: new[] { "RecordId", "OwnerId" });

            migrationBuilder.AddForeignKey(
                name: "FK_ShareLinks_Records_RecordId",
                table: "ShareLinks",
                column: "RecordId",
                principalTable: "Records",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ShareLinks_Records_RecordId",
                table: "ShareLinks");

            migrationBuilder.DropIndex(
                name: "IX_ShareLinks_RecordId_OwnerId",
                table: "ShareLinks");

            migrationBuilder.DropColumn(
                name: "RecordId",
                table: "ShareLinks");

            migrationBuilder.DropColumn(
                name: "RequiresSignIn",
                table: "ShareLinks");
        }
    }
}
