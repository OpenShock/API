using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenShock.Common.Migrations;

/// <inheritdoc />
public partial class _20261203012615_PublicSharePasswords : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "password_hash",
            table: "public_shares",
            type: "character varying(100)",
            maxLength: 100,
            nullable: true,
            collation: "C");

        migrationBuilder.AddColumn<Guid>(
            name: "password_stamp",
            table: "public_shares",
            type: "uuid",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "password_hash",
            table: "public_shares");

        migrationBuilder.DropColumn(
            name: "password_stamp",
            table: "public_shares");
    }
}
