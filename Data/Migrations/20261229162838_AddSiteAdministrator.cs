using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DiscoverJesus.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSiteAdministrator : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_AuthorAccountAudits_ActionRole",
                table: "AuthorAccountAudits");

            migrationBuilder.CreateTable(
                name: "SiteAdministrators",
                columns: table => new
                {
                    AccountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SiteAdministrators", x => x.AccountId);
                    table.ForeignKey(
                        name: "FK_SiteAdministrators_AuthorAccounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "AuthorAccounts",
                        principalColumn: "Id");
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_AuthorAccountAudits_ActionRole",
                table: "AuthorAccountAudits",
                sql: "([Action] IN (1, 4, 5, 6, 7, 8, 9) AND [Role] IS NULL) OR ([Action] IN (2, 3) AND [Role] IS NOT NULL AND [Role] IN (1, 2))");

            migrationBuilder.Sql("""
                EXEC(N'CREATE PROCEDURE [dbo].[SetAuthoringGrant]
                    @ActorAccountId uniqueidentifier,
                    @TargetAccountId uniqueidentifier,
                    @Role int,
                    @Granted bit
                AS
                BEGIN
                    SET NOCOUNT ON;
                    SET XACT_ABORT ON;

                    IF @ActorAccountId IS NULL OR @TargetAccountId IS NULL
                       OR @Role IS NULL OR @Role NOT IN (1, 2) OR @Granted IS NULL
                    BEGIN
                        RETURN 4;
                    END;

                    DECLARE @OuterTransactionCount int = @@TRANCOUNT;
                    BEGIN TRY
                        IF @OuterTransactionCount = 0 BEGIN TRANSACTION;
                        ELSE SAVE TRANSACTION SiteAdminGrant;

                        IF NOT EXISTS (
                            SELECT 1
                            FROM dbo.SiteAdministrators AS sa WITH (UPDLOCK, HOLDLOCK)
                            INNER JOIN dbo.AuthorAccounts AS a WITH (UPDLOCK, HOLDLOCK)
                                ON a.Id = sa.AccountId
                            WHERE sa.AccountId = @ActorAccountId AND a.DisabledAt IS NULL
                        )
                        BEGIN
                            IF @OuterTransactionCount = 0 ROLLBACK TRANSACTION;
                            ELSE ROLLBACK TRANSACTION SiteAdminGrant;
                            RETURN 2;
                        END;

                        DECLARE @DisabledAt datetimeoffset;
                        SELECT @DisabledAt = DisabledAt
                        FROM dbo.AuthorAccounts WITH (UPDLOCK, HOLDLOCK)
                        WHERE Id = @TargetAccountId;
                        IF @@ROWCOUNT = 0
                        BEGIN
                            IF @OuterTransactionCount = 0 ROLLBACK TRANSACTION;
                            ELSE ROLLBACK TRANSACTION SiteAdminGrant;
                            RETURN 3;
                        END;
                        IF @Granted = 1 AND @DisabledAt IS NOT NULL
                        BEGIN
                            IF @OuterTransactionCount = 0 ROLLBACK TRANSACTION;
                            ELSE ROLLBACK TRANSACTION SiteAdminGrant;
                            RETURN 5;
                        END;

                        DECLARE @Exists bit = 0;
                        IF EXISTS (
                            SELECT 1 FROM dbo.AuthorGrants WITH (UPDLOCK, HOLDLOCK)
                            WHERE AccountId = @TargetAccountId AND Role = @Role
                        )
                            SET @Exists = 1;
                        IF @Exists = @Granted
                        BEGIN
                            IF @OuterTransactionCount = 0 COMMIT TRANSACTION;
                            RETURN 1;
                        END;

                        DECLARE @Now datetimeoffset = SYSDATETIMEOFFSET();
                        IF @Granted = 1
                            INSERT dbo.AuthorGrants (AccountId, Role) VALUES (@TargetAccountId, @Role);
                        ELSE
                        BEGIN
                            DELETE dbo.AuthorGrants WHERE AccountId = @TargetAccountId AND Role = @Role;
                            IF NOT EXISTS (SELECT 1 FROM dbo.AuthorGrants WHERE AccountId = @TargetAccountId)
                               AND NOT EXISTS (SELECT 1 FROM dbo.SiteAdministrators WHERE AccountId = @TargetAccountId)
                                UPDATE dbo.AuthorWebSessions SET RevokedAt = @Now
                                WHERE AccountId = @TargetAccountId AND RevokedAt IS NULL;
                        END;

                        UPDATE dbo.AuthorAccounts SET Version = NEWID() WHERE Id = @TargetAccountId;
                        INSERT dbo.AuthorAccountAudits (AccountId, Actor, Action, Role, OccurredAt)
                        VALUES (@TargetAccountId, CONVERT(nvarchar(36), @ActorAccountId),
                            CASE WHEN @Granted = 1 THEN 2 ELSE 3 END, @Role, @Now);
                        IF @OuterTransactionCount = 0 COMMIT TRANSACTION;
                        RETURN 0;
                    END TRY
                    BEGIN CATCH
                        IF XACT_STATE() <> 0 AND @OuterTransactionCount = 0 ROLLBACK TRANSACTION;
                        ELSE IF XACT_STATE() = 1 AND @OuterTransactionCount > 0
                            ROLLBACK TRANSACTION SiteAdminGrant;
                        THROW;
                    END CATCH;
                END')
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException(
                "The Site Admin migration is not automatically reversible because it records audit history.");
        }
    }
}
