using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mailgate.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class DomainHealth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DomainHealthReports",
                columns: table => new
                {
                    Domain = table.Column<string>(type: "nvarchar(253)", maxLength: 253, nullable: false),
                    CheckedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Findings = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DomainHealthReports", x => x.Domain);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DomainHealthReports");
        }
    }
}
