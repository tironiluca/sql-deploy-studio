using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FlagUnauthenticatedSchemaPollingTasks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ReplaceCredentialRefWithToken left pre-existing tasks with
            // EncryptedToken = "" (a rename would have carried an unusable
            // plaintext SSH credential ref into the encrypted column). Left
            // alone, those tasks fail silently forever instead of visibly:
            // every scheduled run either loops as "Pending" or now fails via
            // SecretDecryptionException with nothing pointing the owner at
            // the real cause. This records one explanatory "Failed" run per
            // affected task, then disables the task so the scheduler stops
            // queuing runs that can only fail the same way again -- the same
            // auto-pause SchemaPollingService.ClaimRunAsync already performs
            // when a task's pending-run limit is reached.
            migrationBuilder.Sql(@"
INSERT INTO SchemaPollingRuns (Id, TaskId, ScheduledAtUtc, StartedAtUtc, FinishedAtUtc, Status, ObjectCount, AddedCount, ChangedCount, RemovedCount, AttemptCount, BaseManifestHash, RetryAtUtc, CommitHash, CommitMessage, Error, CaptureJson)
SELECT
    lower(hex(randomblob(4))) || '-' || lower(hex(randomblob(2))) || '-' || lower(hex(randomblob(2))) || '-' || lower(hex(randomblob(2))) || '-' || lower(hex(randomblob(6))),
    Id, datetime('now'), datetime('now'), datetime('now'), 'Failed', 0, 0, 0, 0, 0, NULL, NULL, NULL, NULL,
    'Disabled automatically: no personal access token is saved for this task (cleared by a credential-storage migration). Edit the task, re-enter its Personal Access Token, then re-enable it.',
    NULL
FROM SchemaPollingTasks
WHERE EncryptedToken = '' AND Enabled = 1;
");
            migrationBuilder.Sql(@"
UPDATE SchemaPollingTasks
SET Enabled = 0, UpdatedAtUtc = datetime('now')
WHERE EncryptedToken = '' AND Enabled = 1;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Data-only fix: re-enabling these tasks automatically would just
            // resume the same infinite failure loop this migration exists to
            // stop, and the inserted "Failed" runs are informational history
            // rather than state that needs undoing.
        }
    }
}
