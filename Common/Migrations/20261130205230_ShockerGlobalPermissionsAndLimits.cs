using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenShock.Common.Migrations;

/// <inheritdoc />
public partial class _20261130205230_ShockerGlobalPermissionsAndLimits : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "allow_livecontrol",
            table: "shockers",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddColumn<bool>(
            name: "allow_shock",
            table: "shockers",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddColumn<bool>(
            name: "allow_sound",
            table: "shockers",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddColumn<bool>(
            name: "allow_vibrate",
            table: "shockers",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddColumn<int>(
            name: "max_duration",
            table: "shockers",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<byte>(
            name: "max_intensity",
            table: "shockers",
            type: "smallint",
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "ck_shockers_max_duration",
            table: "shockers",
            sql: "max_duration BETWEEN 300 AND 65535");

        migrationBuilder.AddCheckConstraint(
            name: "ck_shockers_max_intensity",
            table: "shockers",
            sql: "max_intensity BETWEEN 0 AND 100");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_shockers_max_duration",
            table: "shockers");

        migrationBuilder.DropCheckConstraint(
            name: "ck_shockers_max_intensity",
            table: "shockers");

        migrationBuilder.DropColumn(
            name: "allow_livecontrol",
            table: "shockers");

        migrationBuilder.DropColumn(
            name: "allow_shock",
            table: "shockers");

        migrationBuilder.DropColumn(
            name: "allow_sound",
            table: "shockers");

        migrationBuilder.DropColumn(
            name: "allow_vibrate",
            table: "shockers");

        migrationBuilder.DropColumn(
            name: "max_duration",
            table: "shockers");

        migrationBuilder.DropColumn(
            name: "max_intensity",
            table: "shockers");
    }
}
