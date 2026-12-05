using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mailgate.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class DeliveryTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Delivery",
                table: "Messages",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeliveryDetail",
                table: "Messages",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeliveryUpdatedAt",
                table: "Messages",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderMessageId",
                table: "Messages",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Messages_Provider_ProviderMessageId",
                table: "Messages",
                columns: new[] { "Provider", "ProviderMessageId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Messages_Provider_ProviderMessageId",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "Delivery",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "DeliveryDetail",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "DeliveryUpdatedAt",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "ProviderMessageId",
                table: "Messages");
        }
    }
}
