-- TrackerDb migration 0003-unique-project-codes, for sqlite: written by `piper db migrate` from TrackerDb.migrations/0003-unique-project-codes.json.
-- Review it before it's applied; once it has been, leave it as it is (a change is a new migration).

DROP INDEX "IX_Projects_code";
GO

CREATE UNIQUE INDEX "IX_Projects_code" ON "Projects" ("code");
GO

