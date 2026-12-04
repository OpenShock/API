using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenShock.Common.Migrations;

/// <inheritdoc />
public partial class _20261201014156_ShareLinkSlugsAndUserProfiles : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "slug",
            table: "public_shares",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true,
            collation: "C");

        migrationBuilder.CreateTable(
            name: "user_profiles",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                is_public = table.Column<bool>(type: "boolean", nullable: false),
                pronouns = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                bio = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                socials = table.Column<string>(type: "jsonb", nullable: false),
                default_public_share_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
            },
            constraints: table =>
            {
                table.PrimaryKey("user_profiles_pkey", x => x.user_id);
                table.ForeignKey(
                    name: "fk_user_profiles_default_public_share_id",
                    column: x => x.default_public_share_id,
                    principalTable: "public_shares",
                    principalColumn: "id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "fk_user_profiles_user_id",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_public_shares_owner_id_slug",
            table: "public_shares",
            columns: new[] { "owner_id", "slug" },
            unique: true,
            filter: "slug IS NOT NULL");

        migrationBuilder.AddCheckConstraint(
            name: "ck_public_shares_slug",
            table: "public_shares",
            sql: "slug ~ '^[a-z0-9]+(-[a-z0-9]+)*$'");

        migrationBuilder.CreateIndex(
            name: "IX_user_profiles_default_public_share_id",
            table: "user_profiles",
            column: "default_public_share_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "user_profiles");

        migrationBuilder.DropIndex(
            name: "IX_public_shares_owner_id_slug",
            table: "public_shares");

        migrationBuilder.DropCheckConstraint(
            name: "ck_public_shares_slug",
            table: "public_shares");

        migrationBuilder.DropColumn(
            name: "slug",
            table: "public_shares");
    }
}
