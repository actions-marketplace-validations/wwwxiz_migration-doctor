from django.db import migrations, models


class Migration(migrations.Migration):
    dependencies = [("billing", "0001_initial")]

    operations = [
        migrations.RemoveField(model_name="customer", name="old_phone"),
        migrations.AddField(
            model_name="customer",
            name="tier",
            field=models.CharField(max_length=16, null=False),
        ),
        migrations.RenameField(
            model_name="customer",
            old_name="zip_code",
            new_name="postal_code",
        ),
    ]
