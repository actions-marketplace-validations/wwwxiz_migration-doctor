// Sample zero-downtime safe EF Core migration (Expand phase).
using Microsoft.EntityFrameworkCore.Migrations;

namespace SampleApp.Migrations;

public partial class SafeExpandAddCustomerPhone : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Safe Expand: nullable column requires no table rewrite and won't break existing rows
        migrationBuilder.AddColumn<string>(
            name: "PhoneNumber",
            table: "Customers",
            type: "nvarchar(32)",
            nullable: true);

        // Safe Foreign Key: paired with a covering index on TenantId, built online so writes
        // to Customers aren't blocked (on PostgreSQL: .Annotation("Npgsql:CreatedConcurrently", true))
        migrationBuilder.CreateIndex(
            name: "IX_Customers_TenantId",
            table: "Customers",
            column: "TenantId")
            .Annotation("SqlServer:Online", true);

        migrationBuilder.AddForeignKey(
            name: "FK_Customers_Tenants_TenantId",
            table: "Customers",
            column: "TenantId",
            principalTable: "Tenants",
            principalColumn: "Id");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_Customers_Tenants_TenantId",
            table: "Customers");

        migrationBuilder.DropIndex(
            name: "IX_Customers_TenantId",
            table: "Customers");

        migrationBuilder.DropColumn(
            name: "PhoneNumber",
            table: "Customers");
    }
}
