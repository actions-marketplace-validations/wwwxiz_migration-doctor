using FluentMigrator;

namespace SampleApp.FluentMigrations;

[Migration(2026121201)]
public class FluentBillingChanges : Migration
{
    public override void Up()
    {
        Delete.Column("LegacyCode").FromTable("Accounts");
        Alter.Table("Accounts").AddColumn("TaxZone").AsString(32).NotNullable();
        Rename.Column("Email").OnTable("Accounts").To("PrimaryEmail");
    }

    public override void Down()
    {
    }
}
