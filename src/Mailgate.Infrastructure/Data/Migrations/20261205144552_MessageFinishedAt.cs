using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mailgate.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class MessageFinishedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FinishedAt",
                table: "Messages",
                type: "datetimeoffset",
                nullable: true);

            // Messages that had already finished get the time they finished (sent time, or the created time for a failure or suppression,
            // which happen soon after), so the clean-up counts from the right moment. Messages still queued stay without one.
            migrationBuilder.Sql(
                "UPDATE Messages SET FinishedAt = COALESCE(SentAt, CreatedAt) WHERE Status IN ('Sent', 'Failed', 'Suppressed')");

            migrationBuilder.CreateIndex(
                name: "IX_Messages_FinishedAt",
                table: "Messages",
                column: "FinishedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Messages_FinishedAt",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "FinishedAt",
                table: "Messages");
        }
    }
}
