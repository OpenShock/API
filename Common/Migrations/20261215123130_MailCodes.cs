using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenShock.Common.Migrations;

/// <inheritdoc />
public partial class _20261215123130_MailCodes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // A pending request was mailed a link token, not a code: it can no longer be completed and has to be asked for again.
        migrationBuilder.DropColumn(
            name: "token_hash",
            table: "user_password_resets");

        migrationBuilder.DropColumn(
            name: "token_hash",
            table: "user_email_changes");

        migrationBuilder.AddColumn<string>(
            name: "code_hash",
            table: "user_password_resets",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            defaultValue: "",
            collation: "C");

        migrationBuilder.AddColumn<int>(
            name: "failed_attempts",
            table: "user_password_resets",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "code_hash",
            table: "user_email_changes",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            defaultValue: "",
            collation: "C");

        migrationBuilder.AddColumn<int>(
            name: "failed_attempts",
            table: "user_email_changes",
            type: "integer",
            nullable: false,
            defaultValue: 0);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "code_hash",
            table: "user_password_resets");

        migrationBuilder.DropColumn(
            name: "failed_attempts",
            table: "user_password_resets");

        migrationBuilder.DropColumn(
            name: "code_hash",
            table: "user_email_changes");

        migrationBuilder.DropColumn(
            name: "failed_attempts",
            table: "user_email_changes");

        migrationBuilder.AddColumn<string>(
            name: "token_hash",
            table: "user_password_resets",
            type: "character varying(100)",
            maxLength: 100,
            nullable: false,
            defaultValue: "",
            collation: "C");

        migrationBuilder.AddColumn<string>(
            name: "token_hash",
            table: "user_email_changes",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            defaultValue: "",
            collation: "C");
    }
}
