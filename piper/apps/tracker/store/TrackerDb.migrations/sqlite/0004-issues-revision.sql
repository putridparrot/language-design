-- TrackerDb migration 0004-issues-revision, for sqlite: written by `piper db migrate` from TrackerDb.migrations/0004-issues-revision.json.
-- Review it before it's applied; once it has been, leave it as it is (a change is a new migration).

ALTER TABLE "Issues" ADD "revision" INTEGER NOT NULL DEFAULT 0;
GO

