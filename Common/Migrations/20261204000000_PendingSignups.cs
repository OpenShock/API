using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenShock.Common.Migrations;

/// <inheritdoc />
public partial class _20261204000000_PendingSignups : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "user_activation_requests");

        migrationBuilder.CreateTable(
            name: "pending_signups",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false, collation: "ndcoll"),
                username = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, collation: "ndcoll"),
                password_hash = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true, collation: "C"),
                oauth_provider_key = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true, collation: "C"),
                oauth_external_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                oauth_display_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                code_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                code_sent_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                failed_attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                created_by_automation_token_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
            },
            constraints: table =>
            {
                table.PrimaryKey("pending_signups_pkey", x => x.id);
                table.ForeignKey(
                    name: "fk_pending_signups_created_by_automation_token_id",
                    column: x => x.created_by_automation_token_id,
                    principalTable: "automation_tokens",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_pending_signups_created_at",
            table: "pending_signups",
            column: "created_at");

        migrationBuilder.CreateIndex(
            name: "IX_pending_signups_created_by_automation_token_id",
            table: "pending_signups",
            column: "created_by_automation_token_id");

        migrationBuilder.CreateIndex(
            name: "IX_pending_signups_email",
            table: "pending_signups",
            column: "email")
            .Annotation("Relational:Collation", new[] { "ndcoll" });

        migrationBuilder.CreateIndex(
            name: "IX_pending_signups_oauth_provider_key_oauth_external_id",
            table: "pending_signups",
            columns: new[] { "oauth_provider_key", "oauth_external_id" },
            unique: true,
            filter: "oauth_provider_key IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_pending_signups_username",
            table: "pending_signups",
            column: "username")
            .Annotation("Relational:Collation", new[] { "ndcoll" });

        // An account that was never activated is what a pending signup is now: move each one over, so its
        // creator can still complete it (by signing in with what they signed up with, which mails a code),
        // and remove the account. created_at starts over, giving every one of them the full lifetime of a
        // pending signup from the moment this runs; no code is accepted until one has been mailed.
        //
        // Left alone, for a person to look at: deactivated and privileged accounts, any that own a hub or an
        // API token, and any with more than one OAuth identity. An unactivated account cannot sign in and
        // should own nothing, and a second identity can only be linked while signed in, so the latter
        // should not exist, and are not something to delete unseen if they do: a pending signup carries one
        // identity, the others would be lost. The same goes for an account with neither a password nor an
        // identity: there is nothing to resume it with, so it is not moved, and only what was moved is deleted.
        // And for one that was sent a share invite, which anyone can do for any account: the invite would go
        // with the account, and the account that comes back under the same id would not get it back.
        migrationBuilder.Sql("""
            WITH unactivated AS (
                SELECT u.id, u.email, u.name, u.password_hash, u.created_by_automation_token_id
                FROM users AS u
                WHERE u.activated_at IS NULL
                  AND NOT (u.roles && ARRAY['staff', 'admin', 'system']::role_type[])
                  AND NOT EXISTS (SELECT 1 FROM user_deactivations AS d WHERE d.deactivated_user_id = u.id)
                  AND NOT EXISTS (SELECT 1 FROM devices AS h WHERE h.owner_id = u.id)
                  AND NOT EXISTS (SELECT 1 FROM api_tokens AS t WHERE t.user_id = u.id)
                  AND (SELECT count(*) FROM user_oauth_connections AS o WHERE o.user_id = u.id) <= 1
                  AND NOT EXISTS (SELECT 1 FROM user_share_invites AS i WHERE i.user_id = u.id)
            ), moved AS (
                INSERT INTO pending_signups (id, email, username, password_hash, oauth_provider_key, oauth_external_id, oauth_display_name, code_hash, created_by_automation_token_id)
                SELECT u.id, lower(u.email), u.name, NULLIF(u.password_hash, ''), c.provider_key, c.external_id, c.display_name,
                       encode(sha256(gen_random_uuid()::text::bytea), 'hex'), u.created_by_automation_token_id
                FROM unactivated AS u
                LEFT JOIN LATERAL (
                    SELECT o.provider_key, o.external_id, o.display_name
                    FROM user_oauth_connections AS o
                    WHERE o.user_id = u.id
                    ORDER BY o.created_at
                    LIMIT 1
                ) AS c ON TRUE
                WHERE NULLIF(u.password_hash, '') IS NOT NULL OR c.provider_key IS NOT NULL
                RETURNING id
            )
            DELETE FROM users AS u USING moved AS m WHERE u.id = m.id;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The accounts Up turned into pending signups are not brought back: whoever started one signs up again.
        migrationBuilder.DropTable(
            name: "pending_signups");

        migrationBuilder.CreateTable(
            name: "user_activation_requests",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                email_send_attempts = table.Column<int>(type: "integer", nullable: false),
                token_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false, collation: "C")
            },
            constraints: table =>
            {
                table.PrimaryKey("user_activation_requests_pkey", x => x.user_id);
                table.ForeignKey(
                    name: "fk_user_activation_requests_user_id",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_user_activation_requests_token_hash",
            table: "user_activation_requests",
            column: "token_hash",
            unique: true);
    }
}
