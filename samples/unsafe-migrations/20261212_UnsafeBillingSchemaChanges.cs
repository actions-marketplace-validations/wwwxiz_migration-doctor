// Sample unsafe EF Core migration demonstrating hazards caught by MigrationDoctor.
using Microsoft.EntityFrameworkCore.Migrations;

namespace SampleApp.Migrations;

public partial class UnsafeBillingSchemaChanges : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // MD001 (ERROR): Dropping a column while old app pods still query it
        migrationBuilder.DropColumn(
            name: "LegacyTaxCode",
            table: "Invoices");

        // MD003 (ERROR): Non-nullable AddColumn with no defaultValue fails on non-empty tables
        migrationBuilder.AddColumn<string>(
            name: "BillingRegion",
            table: "Invoices",
            type: "nvarchar(64)",
            nullable: false);

        // MD004 (ERROR): In-place column rename breaks rolling deployments
        migrationBuilder.RenameColumn(
            name: "CustomerEmail",
            table: "Invoices",
            newName: "PrimaryEmail");

        // MD007 (WARN): Foreign key added without a supporting CreateIndex
        migrationBuilder.AddForeignKey(
            name: "FK_Invoices_Customers_CustomerId",
            table: "Invoices",
            column: "CustomerId",
            principalTable: "Customers",
            principalColumn: "Id");

        // MD006 (WARN): Unfiltered UPDATE without WHERE clause
        migrationBuilder.Sql("UPDATE Invoices SET IsArchived = 0");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // MD008 (INFO): Empty Down() makes rollback impossible
    }
}
