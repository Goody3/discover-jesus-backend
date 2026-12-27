using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DiscoverJesus.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRegisteredAccountProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RegisteredAccountProfiles",
                columns: table => new
                {
                    AccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    Mobile = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    NormalizedMobile = table.Column<byte[]>(type: "varbinary(128)", nullable: false),
                    EmailVerifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    MobileVerifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RegisteredAccountProfiles", x => x.AccountId);
                    table.ForeignKey(
                        name: "FK_RegisteredAccountProfiles_AuthorAccounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "AuthorAccounts",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_RegisteredAccountProfiles_NormalizedMobile",
                table: "RegisteredAccountProfiles",
                column: "NormalizedMobile");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RegisteredAccountProfiles");
        }
    }
}
