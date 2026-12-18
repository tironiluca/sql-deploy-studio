# Notifications

SQL Deploy retains authorized event notifications and delivery attempts. In
**Settings → Notifications**, subscribe in each personal/project workspace to an
inbox, email address or allowed HTTPS webhook. No external messages are sent
without a configured subscription or Legacy server channel.

## Scoped subscriptions and inbox

Query permission is required. Subscriptions belong to the current account and
workspace; they are never a project-wide grant to read other resources. Select
all supported events or a single kind. New subscriptions apply to future events.
Each account can keep 100 subscriptions per workspace. Disable a subscription
without deleting its retained history. Changes require its current revision.

Inbox needs no mail configuration. Email uses the host SMTP settings with the
single subscriber-selected destination. Personal webhooks use generic JSON and
require HTTPS plus an exact host in `Notifications:AllowedWebhookHosts`
(for example `Notifications__AllowedWebhookHosts__0=hooks.example.test`).
Redirects and default Windows credentials are disabled for these webhook requests.
Destinations are encrypted and never returned by APIs. Server SMTP secrets remain
host configuration. Disabling an existing subscription works even if its old
credential or allowed host has become unavailable.

Messages contain event kind, resource ID and state. SQL, result rows, connection
strings, native errors, user-entered review text and webhook destinations are
excluded. Delivery rechecks current account, project/group membership, Query and
current/original environment access. Revoked access suppresses sending; inbox
reads repeat the checks, including after a notification was already delivered.
An inbox item and its attempts are private to its subscriber.

## What is sent

| Event (`Notifications:Events` value) | When |
|---|---|
| `ApprovalRequested` | An Apply or Rollback is requested, or a pipeline stage becomes ready for approval. |
| `DeploymentScheduled` | An approved deployment is held for its scheduled start time. |
| `DeploymentFinished` | A real Apply or Rollback finished: succeeded, failed, or failed and was rolled back. Dry runs never notify. |
| `DeploymentRejected` | An approver rejected a request. |
| `DeploymentCancelled` | A pending, scheduled or queued request was cancelled, or a scheduled one missed its window. Cancelling a running deployment does not notify; its final status shows in History. |
| `SchemaPollingFailed` | Git Sync cannot read a database, or publishing keeps failing (one alert on the third attempt, and on a permanent failure). |
| `OutOfBandChange` | Git Sync published schema changes that no SQL Deploy Apply or Rollback explains. See [schema-polling.md](schema-polling.md#out-of-band-changes). |

Durable messages use safe event metadata only. Open the authorized run or Git Sync
history to inspect details. Notifications are advisory and never authorize SQL or
replace release approvals.

## Configuration

Set these in `api/appsettings.json` or, preferably for secrets, as environment variables
(`__` replaces `:`). Nothing here is editable from the UI and the API never returns it.

| Setting | Meaning |
|---|---|
| `Notifications:WebhookUrl` | The incoming-webhook address. **A secret** (anyone holding it can post to your channel): set it as the env var `Notifications__WebhookUrl`, not in a committed file. |
| `Notifications:WebhookFormat` | `Teams` (default, a Workflows webhook receiving an Adaptive Card), `Slack` (`{"text": ...}`), or `Json` (a generic payload, below). |
| `Notifications:BaseUrl` | Public address of SQL Deploy, e.g. `https://deploy.example.com`. Used to add an "Open SQL Deploy" link that opens the right tab (`/#approvals`, `/#history`, `/#schemaPolling`). Optional. |
| `Notifications:Events` | Optional list of event names to send. Empty or missing means all of them. Env form: `Notifications__Events__0=ApprovalRequested`. |
| `Notifications:Smtp:Host`, `:Port` (25), `:EnableSsl` (false), `:From`, `:To`, `:UserName`, `:Password` | Optional email. `To` is one or more addresses separated by `;` or `,`. Email is on when `Host`, `From` and `To` are all set. Put `Password` in an env var. |

Webhook and email can both be on. The generic `Json` payload is:

```json
{ "kind": "ApprovalRequested", "title": "…", "message": "…", "severity": "warning",
  "link": "https://deploy.example.com/#approvals",
  "facts": null,
  "timestampUtc": "2026-10-15T09:30:00Z" }
```

`severity` is `info`, `success`, `warning` or `error`.

### Microsoft Teams

Create a **Workflows** webhook for the channel ("Post to a channel when a webhook request is
received") and use its URL. Classic Office 365 connectors are being retired; the `Teams`
format targets Workflows.

### Docker Compose / IIS

```yaml
# docker-compose.yml, under the api service
environment:
  - Notifications__WebhookUrl=${SQLDEPLOY_WEBHOOK_URL}
  - Notifications__BaseUrl=https://deploy.example.com
```

On IIS set them as machine environment variables, like `SQLDEPLOY_ENCRYPTION_KEY` (see
[iis-hosting.md](iis-hosting.md)).

## Testing and status

- `GET /api/notifications/status` reports which channels are set up and which events are sent,
  never the webhook address or mail credentials.
- `POST /api/notifications/test` (platform administrators only) sends a clearly labelled test message to every
  configured channel and returns `{ sent, channels, errors }`.
- **Settings → Notifications** shows Legacy server status with a *Send a test notification*
  button.
- `GET /api/notifications/deliveries` is restricted to platform administrators and
  returns up to 200 Legacy delivery states/attempts without payloads or secrets.

## Delivery behaviour

- Deployment and Git Sync transitions save an outbox event in the same metadata
  transaction. Missed schedule cancellation does this too. Existing pre-upgrade
  terminal states do not generate retrospective notifications.
- Routing and delivery survive restarts. Atomic claims use a one-minute lease,
  20-second send deadlines and five attempts, with exponential delays beginning
  at 30 seconds. A reclaimed unfinished attempt is recorded as interrupted.
- Delivery deduplicates each subscription/resource/kind/state, including replayed
  source events. Failed scoped deliveries can be retried from the inbox, adding
  five attempts without resetting their history (25 maximum). Delivered items
  cannot be resent through this action.
- Webhooks receive a stable `Idempotency-Key`; email carries `X-SqlDeploy-Delivery`.
  External delivery is at least once: a process can stop after the receiver
  accepts a message and before the local receipt commits. Receivers should
  deduplicate the delivery ID. No exactly-once SMTP guarantee is claimed.
- Legacy server channels route only Legacy outbox events and suppress pending
  deliveries after Legacy retirement. Personal/project events are never sent to
  those global destinations. Legacy attempts and encrypted payloads are durable.
- Workers process bounded batches. Attempt evidence records outcome classes,
  timestamps and numbers, never native exception messages or payloads.
- Email uses `System.Net.Mail.SmtpClient` (plain or STARTTLS via `EnableSsl`).

## Authorized log replay

History → **Replay retained deployment logs** reads persisted output after a
durable monotonically increasing cursor. It checks on reconnect and every three
seconds while open. Pages contain at most 500 entries; the viewer retains 5,000
entries and labels that limit. Output is rendered as text. Legacy logs receive
cursors during migration. SQL output caps and retention may omit original output;
replay never claims a complete audit transcript.

`GET /api/deployments/{id}/log-replay?after=0&limit=500` returns entries,
nextCursor, hasMore and coverage. Both replay and live-log delivery recheck Query,
workspace membership and original/current target environments. Unassigned run
messages require access to the entire reviewed scope.

Scoped APIs: GET/POST `/api/inbox/subscriptions`, PUT
`/api/inbox/subscriptions/{id}`, GET `/api/inbox`, POST `/api/inbox/{id}/read`
and POST `/api/inbox/{id}/retry`. Reads are bounded and identify truncation.
Local tests cover transactional rollback, migration backfill, restart/retry,
deduplication, revoked access, fan-out pagination and the browser inbox/replay
flows. Intended-host Windows/group behavior and live SMTP/webhook qualification
remain deployment-environment checks.
