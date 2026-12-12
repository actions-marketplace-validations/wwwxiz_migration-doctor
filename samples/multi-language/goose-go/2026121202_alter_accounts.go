package migrations

import (
	"context"
	"database/sql"
	"github.com/pressly/goose/v3"
)

func init() {
	goose.AddMigrationContext(upAlterAccounts, downAlterAccounts)
}

func upAlterAccounts(ctx context.Context, tx *sql.Tx) error {
	_, err := tx.ExecContext(ctx, `ALTER TABLE accounts RENAME COLUMN username TO handle;`)
	return err
}

func downAlterAccounts(ctx context.Context, tx *sql.Tx) error {
	return nil
}
