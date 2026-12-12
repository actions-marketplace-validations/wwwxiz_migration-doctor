import { MigrationInterface, QueryRunner, TableColumn } from "typeorm";

export class AlterUsers1734000000000 implements MigrationInterface {
    public async up(queryRunner: QueryRunner): Promise<void> {
        await queryRunner.dropColumn("users", "legacy_avatar");
        await queryRunner.addColumn("users", new TableColumn({
            name: "tenant_code",
            type: "varchar",
            isNullable: false
        }));
    }

    public async down(queryRunner: QueryRunner): Promise<void> {
    }
}
