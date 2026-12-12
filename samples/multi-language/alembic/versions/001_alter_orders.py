from alembic import op
import sqlalchemy as sa

revision = "001_alter_orders"
down_revision = None


def upgrade() -> None:
    op.drop_column("orders", "legacy_discount")
    op.add_column("orders", sa.Column("currency", sa.String(3), nullable=False))
    op.create_index("ix_orders_status", "orders", ["status"])


def downgrade() -> None:
    pass
