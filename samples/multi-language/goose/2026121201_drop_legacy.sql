-- +goose Up
ALTER TABLE payments DROP COLUMN legacy_gateway;
ALTER TABLE payments ADD COLUMN processor VARCHAR(32) NOT NULL;

-- +goose Down
