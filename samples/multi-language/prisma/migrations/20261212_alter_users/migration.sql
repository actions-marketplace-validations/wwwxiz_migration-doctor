-- Prisma generated migration with zero-downtime hazards
ALTER TABLE "User" DROP COLUMN "legacyToken";
ALTER TABLE "User" ADD COLUMN "countryCode" VARCHAR(8) NOT NULL;
CREATE INDEX "User_email_idx" ON "User"("email");
