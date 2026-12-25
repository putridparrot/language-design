-- TrackerDb migration 0002-foreign-keys, for sqlite: written by `piper db migrate` from TrackerDb.migrations/0002-foreign-keys.json.
-- Review it before it's applied; once it has been, leave it as it is (a change is a new migration).

CREATE TABLE "ef_temp_Comments" (
    "id" INTEGER NOT NULL CONSTRAINT "PK_Comments" PRIMARY KEY,
    "author" TEXT NOT NULL,
    "created" TEXT NOT NULL,
    "issueId" INTEGER NOT NULL,
    "text" TEXT NOT NULL,
    CONSTRAINT "FK_Comments_Issues_issueId" FOREIGN KEY ("issueId") REFERENCES "Issues" ("id") ON DELETE CASCADE
);
GO

INSERT INTO "ef_temp_Comments" ("id", "author", "created", "issueId", "text")
SELECT "id", "author", "created", "issueId", "text"
FROM "Comments";
GO

CREATE TABLE "ef_temp_Issues" (
    "id" INTEGER NOT NULL CONSTRAINT "PK_Issues" PRIMARY KEY,
    "assignee" TEXT NULL,
    "created" TEXT NOT NULL,
    "description" TEXT NOT NULL,
    "priority" TEXT NOT NULL,
    "projectId" INTEGER NOT NULL,
    "resolution" TEXT NULL,
    "status" TEXT NOT NULL,
    "title" TEXT NOT NULL,
    "updated" TEXT NOT NULL,
    CONSTRAINT "FK_Issues_Projects_projectId" FOREIGN KEY ("projectId") REFERENCES "Projects" ("id") ON DELETE RESTRICT
);
GO

INSERT INTO "ef_temp_Issues" ("id", "assignee", "created", "description", "priority", "projectId", "resolution", "status", "title", "updated")
SELECT "id", "assignee", "created", "description", "priority", "projectId", "resolution", "status", "title", "updated"
FROM "Issues";
GO

-- piper: outside the transaction
PRAGMA foreign_keys = 0;
GO

DROP TABLE "Comments";
GO

ALTER TABLE "ef_temp_Comments" RENAME TO "Comments";
GO

DROP TABLE "Issues";
GO

ALTER TABLE "ef_temp_Issues" RENAME TO "Issues";
GO

-- piper: outside the transaction
PRAGMA foreign_keys = 1;
GO

CREATE INDEX "IX_Comments_issueId" ON "Comments" ("issueId");
GO

CREATE INDEX "IX_Issues_projectId" ON "Issues" ("projectId");
GO

CREATE INDEX "IX_Issues_projectId_status" ON "Issues" ("projectId", "status");
GO

