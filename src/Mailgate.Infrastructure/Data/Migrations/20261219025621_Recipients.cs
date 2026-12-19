using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mailgate.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class Recipients : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MessageAttachments",
                columns: table => new
                {
                    MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Position = table.Column<int>(type: "int", nullable: false),
                    FileName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    ContentType = table.Column<string>(type: "nvarchar(127)", maxLength: 127, nullable: false),
                    Content = table.Column<byte[]>(type: "varbinary(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessageAttachments", x => new { x.MessageId, x.Position });
                    table.ForeignKey(
                        name: "FK_MessageAttachments_Messages_MessageId",
                        column: x => x.MessageId,
                        principalTable: "Messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MessageRecipients",
                columns: table => new
                {
                    MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Position = table.Column<int>(type: "int", nullable: false),
                    Address = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    Suppressed = table.Column<bool>(type: "bit", nullable: false),
                    ProviderMessageId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Delivery = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    DeliveryDetail = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    DeliveryUpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessageRecipients", x => new { x.MessageId, x.Position });
                    table.ForeignKey(
                        name: "FK_MessageRecipients_Messages_MessageId",
                        column: x => x.MessageId,
                        principalTable: "Messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MessageRecipients_Address",
                table: "MessageRecipients",
                column: "Address");

            migrationBuilder.CreateIndex(
                name: "IX_MessageRecipients_ProviderMessageId",
                table: "MessageRecipients",
                column: "ProviderMessageId");

            // Every message so far had one recipient: copy it, with the message's provider id and delivery state (QUE-033, DLV-009).
            migrationBuilder.Sql("""
                INSERT INTO MessageRecipients (MessageId, Position, Address, Kind, Suppressed, ProviderMessageId, Delivery, DeliveryDetail, DeliveryUpdatedAt)
                SELECT Id, 0, [To], 'To', CASE WHEN Status = 'Suppressed' THEN 1 ELSE 0 END, ProviderMessageId, Delivery, DeliveryDetail, DeliveryUpdatedAt
                FROM Messages;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MessageAttachments");

            migrationBuilder.DropTable(
                name: "MessageRecipients");
        }
    }
}
