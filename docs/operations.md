# Operations runbook

This runbook covers five jobs on the production pack: deploy, roll back, restore the database,
renew the TLS certificate, and rotate a key. It follows `docker-compose.prod.yml` and the scripts
in `scripts/`. The MCP tool server has its own runbook in [`mcp.md`](mcp.md).

Run every command from the checkout that holds `prod.env`. Each block below assumes this setup:

```bash
cd /srv/aienabledrma
COMPOSE="docker compose -f docker-compose.prod.yml --env-file prod.env"
OPERATOR_KEY=$(sed -n 's/^RMA_OPERATIONS_KEY=//p' prod.env)   # the Web host's operator key
```

A value from `deploy/prod.env.example` stops a host at startup. The host names the setting and
exits. This is deliberate: the example values are published in this repository. A rotation that
pastes a placeholder therefore shows up as a host that will not start, not as a site with a known
key.

## What lives where

| What | Where | Notes |
|---|---|---|
| Checkout, `prod.env`, `deploy/releases.log` | `/srv/aienabledrma` | `prod.env` and `releases.log` are ignored by git |
| Backup credentials | `/etc/aienabledrma/rclone.conf`, `/etc/aienabledrma/backup.age.key` | the key must not travel with the objects it opens |
| Database data | the `pgdata` volume | reach it through the `postgres` container; it publishes no port |
| Certificates and ACME account | the `caddy-data` volume | deleting the volume means new issuance |
| Data-protection keys | the `dataprotection` volume | operator sessions and antiforgery tokens survive a restart and several web instances (`DataProtection:KeyPath`) |
| Backup, reconcile and alert units | `deploy/rma-backup.service`, `deploy/rma-backup.timer`, `deploy/rma-backup-freshness.service`, `deploy/rma-backup-freshness.timer`, `deploy/rma-disk-space.service`, `deploy/rma-disk-space.timer`, `deploy/rma-retention-check.service`, `deploy/rma-retention-check.timer`, `deploy/rma-reconcile.service`, `deploy/rma-reconcile.timer`, `rma-alert@.service` | backup 01:20 nightly, reconcile 02:40, freshness check 05:20, disk space 05:37, retention check 05:47; `OnFailure` sends one alert |

The scheduled units run as `User=rma` in the `docker` group. Create that account once, and give it the
backup directories and credentials it reads and writes:

```bash
sudo useradd --system --no-create-home --shell /usr/sbin/nologin rma
sudo usermod -aG docker rma
sudo install -d -o root -g rma -m 750 /etc/aienabledrma
sudo install -d -o rma -g rma -m 700 /var/backups/aienabledrma
sudo chown root:rma /etc/aienabledrma/rclone.conf /etc/aienabledrma/backup.age.key /etc/aienabledrma/alert.env
sudo chmod 640 /etc/aienabledrma/rclone.conf /etc/aienabledrma/backup.age.key /etc/aienabledrma/alert.env
```

Two keys guard the operational endpoints, and they are different values:

- `RMA_OPERATIONS_KEY` is the Web host's key. It guards `/metrics` and the detail of `/health`.
- `RAG_ADMIN_KEY` is the RAG host's key. It guards `/diagnostics`, `/retrieve` and `/rag/reload`.

Both travel in the `X-Rag-Admin-Key` header. Do not copy one value into the other setting. `OPERATOR_KEY`
in the blocks below is the `RMA_OPERATIONS_KEY` value from `prod.env`.

## Signs that the pack is healthy

```bash
$COMPOSE ps
curl -fsS "https://$RMA_WEB_HOST/health/ready"      # 200: the database is reachable
printf 'X-Rag-Admin-Key: %s\n' "$OPERATOR_KEY" | curl -fsS -H @- "https://$RMA_WEB_HOST/metrics" | head -3
curl -sS -o /dev/null -w '%{http_code}\n' -X POST "https://$RMA_MCP_HOST/mcp" \
  -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"runbook","version":"1"}}}'
```

`/health/ready` and `/health` answer `200` without a key. `/metrics` needs the header, set to
`RMA_OPERATIONS_KEY`. The MCP request answers `401`, because it carries no token. `/health` alone
does not check the database. Read `/health/ready` for that.

### The counters have a scraper

`/metrics` is read by Prometheus, configured in `deploy/prometheus/`. `prometheus.yml.tmpl` scrapes
the web host every 15 seconds, with `RMA_OPERATIONS_KEY` read from a file on the monitoring host, and
`rules.yml` holds eleven alert rules: a triage failure, a retrieval fallback, a failed payment, a
model that answers slower than twenty seconds, a human-review queue above ten items for thirty
minutes, an overdue knowledge review, a failed customer notification, a rate-limit fallback
to the in-process counter, refused model calls (`RmaProviderCallsRefused`), a customer message
stuck in the outbox (`RmaNotificationOutboxStuck`) and a customer message that failed for good
(`RmaNotificationOutboxFailed`). Each one names the section of this runbook to read next. The fourth reads the histogram
beside the counters: `rma.chat.duration` is how long the model call took, and `rma.chat.tokens` is
what the provider said it used, so the cost and the wait of a real provider are numbers rather
than a guess.

`RmaProviderCallsRefused` fires when at least five calls are refused in fifteen minutes and the
condition holds for five minutes, grouped by reason: `daily-cap`
means the day's allowance in `Ai:ProviderGuard:MaxCallsPerDay` is spent (raise it with
`Ai__ProviderGuard__MaxCallsPerDay` if the cap is too low), and `circuit-open` means repeated
provider failures paused calls for `CooldownSeconds`. One refused call does not page. The counter is
in memory per process, so a restart resets it.

The scrape target is rendered from `RMA_WEB_HOST` rather than committed; run this on the monitoring
host, then reload Prometheus:

```bash
RMA_WEB_HOST=$RMA_WEB_HOST scripts/render-prometheus-config.sh /etc/prometheus/prometheus.yml
```

Without that scraper the counters are written and nobody sees them.

### A smoke of the front door

```bash
RMA_BASE_URL=https://$RMA_WEB_HOST RMA_OPERATIONS_KEY=$OPERATOR_KEY scripts/smoke-front-door.sh
```

It runs no JavaScript, so it is not a browser: the Stripe Elements form, the wizard's own validation
and every script the Content-Security-Policy allows are outside it. What it checks is the layer a
browser fails on first - the customer page answers 200, the four security headers are on the
response, `/metrics` is 404 without the key and 200 with it, and an unsigned payment webhook is
refused. Each check is guarded on the page answering 200, because a host that answers 404 to every
path would otherwise pass the refusal checks for the wrong reason.

Every Web, MCP and RAG HTTP response carries an `X-Request-ID` header. A caller may send a safe value
(letters, digits, `.`, `_`, `-`; 8 to 64 characters); otherwise the host generates a 32-character
hex id. The request's logs carry `RequestId` in their scope, triage passes it to model and
retrieval calls, and `triage_refusals.request_id` and `mcp_tool_calls.request_id` store it (null for
direct calls and stdio). To follow one failed return, take the value from the response header,
search the host log for it, then read those rows in time order:

```bash
dotnet run --project tools/DbAdmin -- request-timeline <request-id>
```

The command prints the triage refusals and MCP tool calls for that id, oldest first. It only
reads. Model calls are not stored as separate rows: a refusal is the model-side trail, and the
host log holds the call details. It exits 2 for an id it does not accept (8 to 64 letters, digits,
`.`, `_` or `-`). Add `--json` for the same rows as one compact object (`request_id` and
`entries` with `at`, `source` and `summary`), like `stats --json`.

The browser half is a test, not a script: `BrowserChatTests` starts the built Web host on a loopback
port, opens the customer pages in a Chromium-based browser the machine already has, fills the start
form, picks the account on the chooser, types a fault on the problem step, submits it, and asserts the
answer the assistant produced is in the rendered page. Run it like any other test:

```bash
RMA_TEST_CONNECTION=... dotnet test tests/AIEnabledRma.Tests --filter FullyQualifiedName~BrowserChatTests
```

A second test in the same class walks the paid path end to end: the details page shows the answer the
assistant carried from the problem step, the paid repair moves through shipping, the payment page takes
a token, and the confirmation page prints the repair fee before the final click. So the whole wizard,
not only the problem step, is proved in a browser.

It skips instead of failing when PostgreSQL is not reachable, when the Web host is not built, or when
no Chromium-based browser answers `--version` (Edge, Chrome or Chromium on the usual paths, or
`RMA_BROWSER_PATH`). That is why it is green in the SDK container, which has no browser, and why a
workstation with Edge runs it. A third browser test proves the Stripe Elements card form without a
Stripe account: the page loads the real `payment-elements.js`, a route serves a local `js.stripe.com`
stub, and `Payments:Stripe:BaseUrl` points at a local PaymentIntents stub. It asserts the card field
mounts, the PaymentMethod id fills the hidden field, the gateway receives the deposit request and the
review page prints `69.00 USD`. The live Stripe test-mode run still needs the account and keys (D5).

A skip is useful to a workstation and useless to a gate, so a scheduled job gives the test what it
skips without. `.github/workflows/browser-test-scheduled.yml` runs it every Monday at 06:17 UTC: it
starts a `pgvector/pgvector:pg16` service, installs the Chromium the pinned Playwright package drives,
exports `RMA_BROWSER_PATH`, runs the one test, and **fails when the test skips**. The version comes from
`Directory.Packages.props`, so a package bump moves the browser with it. Start it by hand from the
Actions tab with **Run workflow**.

### A load probe

```bash
scripts/load-probe.sh --url "https://$RMA_WEB_HOST/health/ready" --requests 200 --concurrency 20
```

It prints p50, p95 and the maximum latency, the statuses it saw, and how many requests the write
limiter answered with 429. A burst of GETs measures the read path; a burst of POSTs measures the
limiter as much as the server, and both are worth knowing before a launch. It exits non-zero only when
a request got a 5xx: a 429 is the limiter working.

### Retention, erasure and article review

Audit rows, sent or failed outbox messages and terminal returns past their window are deleted by
`prune`, dry run by default; a pending outbox message is work and is never pruned:

```bash
$COMPOSE run --rm reconcile-payments prune
$COMPOSE run --rm reconcile-payments prune --business-records --apply
```

A customer's personal details are anonymised in place and their address rows removed with
`erase-customer`; returns stay for accounting. Outbox messages addressed to the customer are
redacted in the same transaction, matched by the customer id stored with the message and by the
customer's current and secondary address, so a message sent before an address change is redacted
too. Rows written before the `customer_id` column existed have no id: erasure still finds them by
the current or secondary address, but a row sent to an address the customer has since removed is
not matched. Read it and delete that row with your database client before you close the erasure.
The dry run prints the masked match first:

```bash
$COMPOSE run --rm reconcile-payments erase-customer --email someone@example.com
$COMPOSE run --rm reconcile-payments erase-customer --email someone@example.com --apply
```

Successive wizard submits are counted in the database, so all web instances share one allowance.
Each knowledge article carries an `owner` and a `next_review` date. An article past its next review
date is overdue: it produces a startup warning, a row on the operator dashboard, a gauge and alert
(`rma_knowledge_review_overdue`), a count in the `/health` detail and a `kb-review-due` listing on
the host checkout. Set `Rag:KnowledgeBase:RefuseStartupWhenOverdue` to `true` and a host outside
Development also refuses to start when an article is past its next review date by more than
`Rag:KnowledgeBase:OverdueGraceDays` (default 30). Articles without `next_review` fall back to
`ReviewIntervalDays` after `reviewed_at`.

After a review, `DbAdmin kb-mark-reviewed --id <article-id> --by <name> [--date yyyy-MM-dd]
[--next-review yyyy-MM-dd] [--apply]` updates `reviewed_by`, `reviewed_at`, `next_review` and the
article's line in `REVIEWED.sha256` in one step. It is a dry run unless `--apply` is given, and the
default next review is `ReviewIntervalDays` after the review date. `scripts/corpus-sign.sh` runs it
for every article through the pack's `migrate` service, so an owner host needs Docker Compose and
no .NET SDK.

`DbAdmin weekly-digest [--days <n>] [--email <address>]` prints the open review items and the
customer messages that failed in the window (default 7 days). With `--email`, it also queues one
digest message per ISO week in the notification outbox for the web host to send.

The reminder job is off by default. Set `Rag:KnowledgeBase:Reminders:Enabled` to `true` and map
owners to addresses in `Rag:KnowledgeBase:Reminders:OwnerEmails`. It scans the loaded corpus every
`PollHours` (default 6), reminds the owner `LeadDays` (default 14) before `next_review`, and stores
one outbox message per article and review date. An article whose owner has no address is skipped
with a warning; the reminder never quotes the article body.

`DbAdmin kb-cases --publish` needs an explicit approval of the opaque case keys from the dry-run
report: `--approve <key1,key2>`. Prepared cases that are not approved stay out of the knowledge
store and wait for a later run; quarantined cases are never published. The watermark does not move
while prepared cases wait, so they are read again on the next run.

### Route an alert

A rule that fires with no Alertmanager behind it is a red row on a page nobody has open. `alerting:`
in the rendered `prometheus.yml` sends the alerts to an Alertmanager on `alertmanager:9093`, and that Alertmanager
loads a file this repository does not commit, because the receiver's address differs per deployment.
Render it from the template on the monitoring host:

```bash
RMA_ALERT_WEBHOOK_URL=https://alerts.internal.example/rma \
  scripts/render-alertmanager-config.sh /etc/alertmanager/alertmanager.yml
amtool check-config /etc/alertmanager/alertmanager.yml
```

The renderer refuses an empty URL and the published example hosts. Both would produce a file that
looks configured and drops every alert: an empty one sends nothing, and the example address belongs
to whoever registered the name, not to you. The file is not committed, because it carries your
deployment's own address.

The receiver is a webhook, which is what a chat service, a ticket system or a small endpoint of your
own all accept. Change `webhook_configs` to `slack_configs` or `email_configs` in the rendered file if
you have one of those; what must stay is that every alert reaches a person.

Scheduled GitHub workflows use the same goal without an Alertmanager:
`.github/workflows/nightly-alert.yml` and `scripts/nightly-alert.sh` open or comment on one issue
per failed, timed-out or cancelled scheduled workflow, close it on recovery, and run a daily 07:17 UTC watchdog for missing
or stale successful runs, including the weekly CodeQL scan. The watchdog also checks `nightly-alert.yml` itself. A failed
watchdog run opens or updates its own issue from a step in the same workflow, and a successful run closes both that issue and
its own missing-run issue; it does not use `workflow_run` for itself, so a failure cannot start a loop. They use only the repository token, plus an optional `RMA_ALERT_WEBHOOK_URL` repository secret: when it is set, opening an issue also posts one Alertmanager-shaped payload (alertname `RmaNightlyAlert`, `firing`) to that receiver and closing an open issue posts a `resolved` one. A URL that is not a real https URL, or a failed post, is a warning and does not stop the issue. Host-side backup alerts also skip
Alertmanager: the backup, freshness, disk-space, retention-check and reconcile services carry `OnFailure=rma-alert@%n.service`, which runs
`scripts/alert-webhook.sh` and posts an Alertmanager-shaped payload to the https receiver in
`/etc/aienabledrma/alert.env` (copy `deploy/alert.env.example`, root:rma mode 640). The freshness timer checks
daily at 05:20 and fails when the newest encrypted destination object is older than
`BACKUP_MAX_AGE_HOURS` (default 26). `deploy/rma-disk-space.timer` checks at 05:37 and fails when a
filesystem drops under `RMA_DISK_MIN_FREE_PERCENT` free, and `deploy/rma-retention-check.timer`
checks at 05:47 that no audit table holds rows past its window; the retention check runs
`prune --check`, which deletes nothing and records no sweep run. It exits 3 when rows are past
their window; any other non-zero exit means the check itself could not run, and the alert says so
instead of naming `prune --apply`.

Prove the path once on every host before launch, with a test alert rather than a real incident:

```bash
amtool --alertmanager.url=http://alertmanager:9093 alert add alertname=RmaRouteTest severity=warning
set -a; . /etc/aienabledrma/alert.env; set +a
scripts/alert-webhook.sh rma-route-test.service
```

The receiver answers, and the message names `RmaRouteTest` and `RmaUnitFailed` for the test unit.
Resolve it afterwards, and read the Alertmanager log if nothing arrives: its configuration is the
file above. Repeat the `alert-webhook.sh` command on each host before launch and confirm that the
receiver shows the host name.

## When the outbox is stuck or a message fails

The web host writes customer messages to the `notification_outbox` table and its background sender
drains them with a retry backoff. Two rules watch it: `RmaNotificationOutboxStuck` when the oldest
pending message is more than an hour old, and `RmaNotificationOutboxFailed` when a message reached
its attempt limit in the last hour.

`RmaNotificationOutboxStuck` usually means the sender is not running. Check the web service, its
log, the gauges and the failed-message report:

```bash
$COMPOSE ps web
docker compose logs web --tail 50 | grep -i outbox
printf 'X-Rag-Admin-Key: %s\n' "$OPERATOR_KEY" | curl -fsS -H @- "https://$RMA_WEB_HOST/metrics" | grep rma_notifications_outbox
$COMPOSE run --rm reconcile-payments weekly-digest
```

A pending row is never pruned. If the web host is healthy and the age still climbs, look for pending
rows that keep becoming due without being sent; fix the cause of the failed update, then restart
the web service so the sender claims them again.

`RmaNotificationOutboxFailed` means a message will not be retried. Read its `last_error` on the
operator dashboard or in `weekly-digest`, fix the cause (usually SMTP credentials or the mail
server), then queue the message again from the operation that sent it, or tell the customer by
another route. Failed rows stay until `prune --notification-outbox --apply` removes them after 90
days.

## 1. Deploy

### Before you deploy

```bash
git fetch && git status --short        # the tree must be clean for a reproducible build
git log -1 --format='%H %s'
scripts/trial-preflight.sh prod.env    # env values, hostnames, mailbox, alert receiver, DNS, pack
scripts/verify-compose.sh              # resolves the pack without starting it
```

`scripts/trial-preflight.sh` reports every missing value, placeholder, bad hostname or mailbox,
non-https identity or model endpoint, placeholder Stripe key and missing or example alert receiver,
then checks DNS for both hostnames and runs `verify-compose.sh`. It also fails when `prod.env` or
the alert env file is tracked by git or accessible to other users. Use `--skip-dns --skip-compose`
for an offline check. `scripts/verify-proxy.sh` proves the committed `deploy/Caddyfile` serves the
Web and MCP hosts over HTTPS with a trusted certificate: it runs the pinned Caddy image with its
internal CA against two local upstream stubs. CI runs it after `verify-alerts.sh`.

`scripts/verify-compose.sh` catches a renamed variable, a broken anchor, and a
`condition: service_healthy` that waits for a service with no health probe. It starts nothing.

### Deploy and record

```bash
scripts/prod-release.sh
```

This runs `scripts/prod-up.sh`, which names the commit in `GIT_REVISION`, builds the images, runs
the one-shot `migrate` service (`DbAdmin migrate`), and only then runs `up -d --no-build`. Then it
records the release in `deploy/releases.log`: one line with the UTC time, the commit, and the image
reference and image id of `web`, `mcp` and `rag`.

It refuses, and writes nothing, when a service is not running, when an image carries no commit, or
when the three images name two different commits. A record that names part of the pack cannot be
rolled back to.

To record a pack that is already running, for example after a reboot:

```bash
scripts/prod-release.sh record
```

### Keep the images a rollback needs

`scripts/prod-release.sh` tags each running `web`, `mcp` and `rag` image as
`rma-keep:<service>-<id>` before it builds, so the deploy cannot remove the release a rollback
needs, but `docker image prune -a` removes those tags, and the way back with them.

### After you deploy

1. `$COMPOSE ps` shows `proxy`, `postgres`, `web`, `mcp`, `rag` and `ollama`. The application
   services read `healthy`.
2. The checks in "Signs that the pack is healthy" pass.
3. `$COMPOSE logs web --tail 50` has no startup refusal. In Production the corpus needs a
   `owner`, `reviewed_by`, `reviewed_at` and `next_review` on every article; a new article without
   them stops the host
   with an error that names the file.
4. `$COMPOSE logs proxy --tail 20` has no certificate error.
5. When `SMTP_ENABLED` is true, one confirmed return sends a confirmation email to the customer.

The old containers keep running until the new images are built successfully. A failed build leaves
the previous release in service, and the release record is not touched. Fix the build, then repeat.

A deploy applies pending migrations before the new containers start. The migrate step exits
non-zero when any migration is still pending, and the deploy stops before `up`, so the old
containers stay in service. Migrations are forward-only: roll back code only as described in the
rollback section. A corpus change needs a new image, because the RAG host reads the corpus at
startup.

### When to roll back instead of debug

Roll back when the new release refuses to start, when a health probe does not pass, or when a
customer path fails and the cause is not obvious in the first minutes. Keep debugging on the
previous release, and ship a forward fix.

## 2. Roll back

A rollback puts back the images of the release before the running one. It builds nothing, so it
cannot fail on a feed, a lock file, or a commit that no longer compiles.

```bash
DRY_RUN=1 scripts/prod-rollback.sh    # read the record and check the images; change nothing
scripts/prod-rollback.sh
```

The script re-tags each recorded image id onto the reference it came from, then runs
`scripts/prod-up.sh up -d --no-build`. On success it appends a line to `deploy/releases.log` marked
`rollback-of=<the release it left>`.

The `up` names no service, so it recreates the three whose image changed and starts any service of
the pack that is stopped. It leaves the images of the release it left behind untagged. Run the
script again and it goes back to that release, because that is the line before the one now live.

It exits 3, and changes nothing, in three cases:

| Exit 3 because | What to do |
|---|---|
| No record, or fewer than two releases in it | There is nothing to go back to. Fix forward. |
| The previous line does not name `web`, `mcp` and `rag` | The line is not a release. Use the last line that names all three. |
| An image from that release is no longer on the host | The deploy that replaced it took it, because this host removes the image whose tag a build reuses; `docker image prune -a` takes a `rma-keep` tag the same way. A rebuild makes a new image id, which the record does not accept. Restore the image from a registry, or fix forward. |

**A rollback moves code, not the schema.** The deployed image never downgrades the database. If the
release you leave behind added a migration, the earlier image may not run against the current
schema. Check before you roll back:

```bash
git log --oneline <previous-commit>..<current-commit> -- 'src/AIEnabledRma.Data/Migrations/*'
```

If this prints a migration, a forward fix is the safe path. A restore is the other one, and it
loses the data written since the last dump.

After a rollback, run the health checks again, and record the outcome in the incident notes.

## 3. Restore the database

### What recovery you have

- One encrypted dump each night at 01:20, copied off the host, pruned to `BACKUP_KEEP_DAYS` (14 by
  default) on both sides.
- No write-ahead-log archiving. The newest dump is the only recovery point. The recovery point
  objective is therefore up to 24 hours, and the recovery time objective is the length of the
  restore.

**Decision: 24 hours is the accepted recovery point.** Write-ahead-log archiving would make it
minutes, and it is not enabled. The deployment has one database, one nightly timer and a restore
path that is rehearsed end to end; a log archive adds a second moving part that nothing here
checks, and an archive that stopped shipping looks the same as one that works. Revisit this when a
customer contract names a shorter window, or when a night of lost writes costs more than the
archive does.
- `deploy/rma-backup.timer` has `Persistent=true`, so a night missed during downtime runs at boot.
- A dump needs `backup.age.key`. Without that key there is no restore. Keep a copy of the key on a
  different host from the destination.

The mechanics are proved by `scripts/restore-drill.sh`, which dumps a seeded database, pushes the
copy off the host, deletes the local copies, fetches the newest object back, restores it into a
second database, migrates it and compares every row count. Run it on a schedule and after every
change to `scripts/backup.sh`:

```bash
scripts/with-age.sh scripts/restore-drill.sh
```

### Restore in an incident

1. Tell the users that the site is read-only, then stop the writers. Keep the database and the
   proxy up.

   ```bash
   $COMPOSE stop web mcp
   ```

2. Keep the broken state. You may need it to find the cause, and a restore overwrites it.

   ```bash
   set -a; . ./prod.env; set +a      # what the backup unit does
   scripts/backup.sh backup
   ```

3. Fetch the newest off-host dump. It prints the name of the decrypted file in
   `BACKUP_STAGING` (`/var/backups/aienabledrma` by default).

   ```bash
   dump=$(scripts/backup.sh fetch)
   ```

   `scripts/backup.sh list` shows what the destination holds, oldest first. If the newest object is
   older than expected, read `journalctl -u rma-backup.service` before you restore.

   `scripts/backup.sh` reads `BACKUP_REMOTE` from the environment, so run steps 2 to 5 in one shell
   or repeat `set -a; . ./prod.env; set +a` before this command. A new shell has no destination and
   the fetch stops with "BACKUP_REMOTE is not set".

4. Put the dump into the database container and restore it into the live database.

   ```bash
   docker cp "/var/backups/aienabledrma/$dump" "$($COMPOSE ps -q postgres):/tmp/restore.dump"
   $COMPOSE exec -T postgres sh -c \
     'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean --if-exists --no-owner --exit-on-error /tmp/restore.dump'
   ```

   `--exit-on-error` is required. Without it `pg_restore` reports errors and exits zero, and a
   restore that skipped half the tables looks like a success.

   `--clean --if-exists` drops and recreates only what the dump holds. A table or a column added
   after the dump is not in it, and it stays after the restore: check for what the application
   wrote since the dump, and drop it by hand if the database must be exactly the dump. This was
   measured on a throwaway project: a table created after the dump survived the restore, and the
   rows the dump held came back.

5. Migrate the restored database, and prove that nothing is pending.

   ```bash
   $COMPOSE run --rm reconcile-payments migrate
   $COMPOSE run --rm reconcile-payments migrations    # Pending: (none)
   ```

6. Start the writers and check the pack.

   ```bash
   scripts/prod-up.sh up -d --no-build web mcp
   ```

   Run the health checks, open one return by its RMA number, and run one payment sweep:

   ```bash
   $COMPOSE run --rm reconcile-payments --older-than 24
   ```

7. Write down the dump name, the time of the restore, and the data window that was lost. The window
   runs from the dump's timestamp to the start of the incident.

If the destination cannot be reached during the incident, look in `BACKUP_STAGING` first. The
staging directory keeps the copies of the last `BACKUP_KEEP_DAYS` days.

## 4. Renew the TLS certificate

Caddy obtains and renews both certificates by itself. There is no cron job and no certificate file
to renew by hand. Caddy renews when about one third of the certificate's lifetime is left, so a
90-day certificate is renewed about 30 days before it expires. The certificate and the ACME account
live in the `caddy-data` volume.

Renewal needs four things:

1. `RMA_WEB_HOST` and `RMA_MCP_HOST` resolve to this host, from the public internet.
2. Ports 80 and 443 reach the proxy. Let's Encrypt validates over HTTP-01 or TLS-ALPN-01.
3. `ACME_EMAIL` is a real address in a real domain. The address gets the expiry warnings.
4. The `caddy-data` volume is intact.

### Check the certificate

```bash
echo | openssl s_client -connect "$RMA_WEB_HOST:443" -servername "$RMA_WEB_HOST" 2>/dev/null \
  | openssl x509 -noout -subject -issuer -enddate
$COMPOSE logs proxy --since 720h | grep -iE 'certificate|renew' | tail -10
```

Run the same `openssl` command for `$RMA_MCP_HOST`. The RAG host has no certificate: it is
internal only, and the Caddyfile does not publish it.

The daily `nightly-alert` watchdog also checks the end dates of `RMA_WEB_HOST` and `RMA_MCP_HOST`
when the repository variables of the same names are set. It runs `scripts/cert-expiry-check.sh` and
opens one issue, `TLS certificate expiring or unreadable`, when a certificate has 14 days or fewer
left, is expired or cannot be read. The issue closes when both certificates are valid again. Set
the two repository variables to the real host names from owner check 1. To run the check by hand:
`scripts/cert-expiry-check.sh --warn-days 14 <web-host> <mcp-host>` (exit 0 more than 14 days left;
1 near expiry, expired or unreadable; 2 bad usage or missing openssl).

### Renew now

Caddy renews what is due when it starts. To make it check now:

```bash
$COMPOSE up -d --force-recreate proxy
```

This keeps the volume, so a certificate that is still valid is reused. To change the Caddyfile:

```bash
$COMPOSE exec proxy caddy validate --config /etc/caddy/Caddyfile
$COMPOSE exec proxy caddy reload --config /etc/caddy/Caddyfile
```

`caddy validate` prints `Valid configuration` and changes nothing. Under Git Bash on Windows, put
`MSYS_NO_PATHCONV=1` before a command that passes a container path: the shell rewrites
`/etc/caddy/Caddyfile` into a Windows path, and the command then fails on a file it cannot open.

### When renewal fails

This is what a failed issuance looks like on a demo stack that used an address in a reserved
domain. The lines come from `$COMPOSE logs proxy`:

```text
"logger":"tls.obtain","msg":"could not get certificate from issuer",
  "error":"HTTP 400 urn:ietf:params:acme:error:invalidContact -
  Error validating contact(s) :: contact email has invalid domain: Domain name does not end with a valid public suffix (TLD)"
"logger":"tls.obtain","msg":"will retry","attempt":39,"retrying_in":21600
```

Read the error text, not the retry count. It names the fault: a bad contact address, a hostname that
does not resolve, or a port that does not answer. Caddy retries with a growing delay for a month, so
the site does not recover by itself after the cause is fixed; correct the value and recreate the
proxy.

Do not delete the `caddy-data` volume to force a renewal. Let's Encrypt limits repeat issuance for
the same names, so repeated deletion can lock the host out of new certificates for a week. If the
volume is lost, accept one new issuance and check the log afterwards.

`ACME_EMAIL` and both hostnames are read from `prod.env` when the proxy container is created.
Changing them in `prod.env` does nothing until you recreate the proxy:

```bash
$COMPOSE up -d --force-recreate proxy
```

## 5. Rotate a key

Every secret has three places: where it is made, where the pack reads it, and what proves the new
value works. Do the steps in this order, and revoke the old value last.

| Secret (`prod.env` name) | Read by | Made or changed at | Restart | Proof |
|---|---|---|---|---|
| `POSTGRES_PASSWORD` | web, mcp, ops | the database (`ALTER ROLE`), then `prod.env` | `web`, `mcp` | `/health/ready` is 200 |
| `RMA_OPERATIONS_KEY` | web | `prod.env` | `web` | `/metrics` is 200 with the new key, 404 with the old |
| `RAG_ADMIN_KEY` | rag | `prod.env` | `rag` | `rag` reads `healthy` in `$COMPOSE ps` |
| `OIDC_OPERATOR_CLIENT_SECRET` | web | the identity provider, client `rma-operator` | `web` | an operator signs in at the back office |
| `STRIPE_SECRET_KEY` | web, ops | the Stripe dashboard | `web` | a sweep runs: `reconcile-payments --older-than 24` |
| `STRIPE_WEBHOOK_SECRET` | web | the Stripe webhook endpoint | `web` | "Send test event" answers 200 in Stripe |
| `AI_API_KEY` | web | the model provider | `web` | one wizard triage completes |
| `EMBEDDINGS_API_KEY` | web, `kb-ingest` | the embedding provider | `web` | `kb-ingest` exits 0 |
| `MCP_CLIENT_ID` (allow-list) | mcp | the identity provider, then `prod.env` | `mcp` | 401 without a token, 200 with one |
| `MCP_AUDIT_HASH_KEY` | mcp | `openssl rand -base64 32`, then `prod.env` | `mcp` | `mcp` reads `healthy` in `$COMPOSE ps`; new `mcp_tool_calls` rows carry fingerprints that differ from the old ones for the same argument |
| `backup.age.key` | `scripts/backup.sh` | `age-keygen` on the host | nothing | `backup` then `fetch` |
| `rclone.conf` | `scripts/backup.sh` | the storage provider | nothing | `scripts/backup.sh list` |

`scripts/rehearse-key-rotation.sh` proves the local restart path on a throwaway pack for `POSTGRES_PASSWORD`, `RMA_OPERATIONS_KEY`, `RAG_ADMIN_KEY`, `MCP_AUDIT_HASH_KEY` and `STRIPE_WEBHOOK_SECRET`: the new value is accepted, the old value is refused where the host has a check, and the recreated host is healthy. The other values in the table need the owner's provider or identity provider account and are proved by the proof in the last column.

Recreate only the services in the table:

```bash
scripts/prod-up.sh up -d --no-build web
```

This starts no build, so the running release stays the running release.

### Database password

The password in `prod.env` is used by the containers. The server's password is the one stored in
PostgreSQL. Change both, and expect a short outage between the two steps.

```bash
# 1. the new value goes in prod.env
# 2. change it in the server; read the role, database and new value from prod.env
POSTGRES_USER=$(sed -n 's/^POSTGRES_USER=//p' prod.env)
POSTGRES_DB=$(sed -n 's/^POSTGRES_DB=//p' prod.env)
new_db_password=$(sed -n 's/^POSTGRES_PASSWORD=//p' prod.env)
# the SQL goes to psql on stdin, so the password is not in a command line
$COMPOSE exec -T postgres psql -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" <<SQL
ALTER ROLE "$POSTGRES_USER" WITH PASSWORD '$new_db_password';
SQL
# 3. recreate the clients
scripts/prod-up.sh up -d --no-build web mcp
```

Do not restart the `postgres` container for this. `POSTGRES_PASSWORD` is read only when the data
directory is first created, so a restart changes nothing. If step 3 fails, set the password back in
the database and in `prod.env`, and recreate the clients.

### Operator and RAG admin keys

Generate two new random values, one for `RMA_OPERATIONS_KEY` and one for `RAG_ADMIN_KEY`. Put both
in `prod.env`, because the two hosts need different values. Then recreate `web` and `rag`. To prove
the change, send the header on stdin, so the key stays out of the command line:

```bash
printf 'X-Rag-Admin-Key: %s\n' "$NEW_KEY" | curl -sS -H @- -o /dev/null -w '%{http_code}\n' "https://$RMA_WEB_HOST/metrics"   # 200
printf 'X-Rag-Admin-Key: %s\n' "$OLD_KEY" | curl -sS -H @- -o /dev/null -w '%{http_code}\n' "https://$RMA_WEB_HOST/metrics"   # 404
```

A refusal is `404`, not `401`. The endpoints are not advertised, so a caller that was not told they
exist is not told they do.

The RAG host is not published by Caddy, so its key has no outside endpoint to test. Its proof is
that it starts: a placeholder or empty key stops the host at startup outside Development. Check
`$COMPOSE ps rag` and `$COMPOSE logs rag --tail 20`.

### MCP audit fingerprint key

`MCP_AUDIT_HASH_KEY` keys the short fingerprints the tool server stores for each argument in
`mcp_tool_calls`. There is nothing to revoke elsewhere: generate a new value, put it in `prod.env` and
recreate `mcp`. The tool server refuses to start in Production without it, so a missing or malformed
value shows as an unhealthy `mcp`. Rows written before the rotation stay comparable only with each other:
repeated probing with one value is visible within a key, not across the change. Keep the key out of the
database and its backups, or the table alone is enough to read low-entropy arguments back.

### Stripe webhook secret

Roll the secret on the endpoint in the Stripe dashboard, put the new value in
`prod.env`, then recreate `web`. Events that arrive in between fail the signature check and Stripe
retries them, so a short window is safe. Recreate the ops service only when it runs next; it reads
`prod.env` at each run.

### Identity provider client secret

Regenerate the `rma-operator` client secret in the identity provider, put it in `prod.env`, and
recreate `web`. The MCP host checks tokens against the issuer's keys, so it needs no change for this
secret. Changing `MCP_CLIENT_ID` is a different job: it is an allow-list, and it needs `mcp`
recreated.

### Backup key

```bash
age-keygen -o /etc/aienabledrma/backup.age.key.new
# put the new file in place as backup.age.key, keep the old file aside
scripts/backup.sh backup
scripts/backup.sh fetch
```

The old key stays valid for the objects that were written with it, so keep it until
`BACKUP_KEEP_DAYS` days have passed. Prove the whole path with
`scripts/with-age.sh scripts/restore-drill.sh` after the change.

## Local gate lock and cleanup

`scripts/verify-all.sh` holds a host-wide lock folder, `/tmp/rma-verify-all.lock` by default, so
one gate run per machine uses the shared container and network names. A run with another
`RMA_VERIFY_ALL_LOCK` value gets its own container and network names with a short hash suffix
from that path, so two runs with different lock values do not remove each other's containers.

Keep the lock held through cleanup until the shard containers, the network and the copied tree
are gone. Do not move the lock release earlier: a second run that took the lock early could
lose its own containers to that cleanup. If a run is killed, the next run clears the lock when
its owner PID is gone or has been reused. If the lock reports a live process, check it with
`ps -fp <pid>`; remove the lock folder by hand only when no gate run is active. List leftover
shard containers with `docker ps -a --format '{{.Names}}' | grep '^rma-verify-all-pg'`, remove
them with `docker rm -f`, and remove a leftover network with `docker network rm rma-verify-all`
(add the hash suffix from the run output when `RMA_VERIFY_ALL_LOCK` was set). If cleanup fails to
delete the copied tree, the gate deletes its contents from inside the SDK container before it
releases the lock.

## What this runbook does not cover

- Writing a schema migration, and the review rule for a corpus article: see `AGENTS.md` and
  `knowledge-base/README.md`.
- The identity provider's realm, the token flows and the MCP transport: see [`mcp.md`](mcp.md).
- Choosing an embedding model, and turning the vector store on: see the "Knowledge store" section of
  `README.md`.

## Owner handover

Each owner check needs a value or an account that only the owner can supply. Each check stays open until
its closing proof passes and `progress.md` records `Owner check <n> closed`. The check headings are
numbered 1 to N with no gaps; the scripts refuse a gap. The table below lists
what each check needs; `scripts/handover-status.sh` is the source of the current state.
No real hostname, mailbox, reviewer name or credential is stored in this repository: the values in
`deploy/prod.env.example` are published examples and the hosts refuse them by name. Replace each
example with the owner's real value, keep `prod.env` and `/etc/aienabledrma/alert.env` out of git,
make them private to their owner and group (`chmod 600 prod.env`), and run the commands from
`/srv/aienabledrma` on the Linux host.

Use `scripts/owner-checklist.sh prod.env` for the status of every check in one run. It prints
every missing value for each check and one copyable command per check. Add `--only <n>` to work on
one check: it prints that check and, for check 2, the note that check 1 comes first. When that
check has its values set, it prints a ready `progress.md` entry to paste after the closing proof
passes. The same requests are described in [`owner-request.md`](owner-request.md), which links
each check below; `scripts/handover-status.sh --email` prints the ready-to-send draft of the checks
still open.
Use `scripts/handover-status.sh` for each check's real value state (set or missing) and its closed
record, and for the latest recorded pass of each local drill. Add `--fast` to check value shapes
only: it skips the corpus review and the Dataverse validator. `--closed-only` prints only the closed
or open record of each check and runs no value check. A drill counts as a pass only when its script
name and `passed` are in the same sentence of the entry. A pass older than 30 days, with no valid
heading date or with a future heading date is marked stale, and `--strict` exits 1 while a check is
open, a local drill has no recorded pass or a pass is stale. With `--closed-only`, `--strict` exits
1 while any check is open. `--format json` prints the same data as one JSON object for a script; it needs `perl` and exits 2 when `perl` is missing,
and `--today <YYYY-MM-DD>` pins the day used for the pass age check (default today UTC).
`--next` prints the first open check, its value state and the command to run it; it cannot be combined with `--closed-only`, `--format json` or `--strict`. `--email` prints a plain-text email draft of the still-open checks and their value state; it cannot be combined with `--next`, `--closed-only`, `--format json` or `--strict`. `scripts/handover-report.sh` prints the report: each closed check with its date and proof, each
open check with its value state and each local drill's latest pass. Add `--since <YYYY-MM-DD>` to show only the checks closed on or after that day; a closure with no valid heading date stays shown, and `--since` cannot be combined with `--record`. Add `--record` to append the
final `owner handover complete` entry to `progress.md` when every check is closed and every local
drill has a fresh pass; otherwise it exits 1 and leaves `progress.md` unchanged. `scripts/handover-status.sh` is a live view; its output is not copied into `progress.md`. `progress.md` is append-only: entries are added and never rewritten, and there is no separate index or archive file.

| Check | Owner | Needed value or account | Closing proof |
|---|---|---|---|
| 1. Trial hostname, mailbox, DNS and TLS | Owner | `RMA_WEB_HOST`, `RMA_MCP_HOST`, `ACME_EMAIL`, `RMA_ALERT_WEBHOOK_URL`, DNS A/AAAA and TCP 80/443 | `scripts/trial-preflight.sh prod.env`, certificate check and one alert |
| 2. Stripe test-mode run | Owner | Test keys `sk_test_...`, `pk_test_...`, `whsec_...` and webhook endpoint registration | Paid test return, signed webhook 200, failed/cancelled queue item, `reconcile-payments --older-than 24` |
| 3. Hosted-provider eval run | Owner | OpenAI-compatible base URL `/v1`, model and `RMA_EVAL_AI_API_KEY` | `scripts/record-measurement.sh triage` appends one reviewed entry |
| 4. Signed corpus review | Owner | Named reviewer full name | Reviewed articles and `REVIEWED.sha256` in one commit; `scripts/corpus-review.sh` exits 0 |
| 5. Dataverse CRM import | Owner | Tenant URL, Entra tenant/client/secret, read access and field confirmation | Dry-run report reviewed, then approved publish |
| 6. Registry push and rotation rehearsal | Owner | Registry host/user/token and second Linux host values | `scripts/push-images.sh`, second-host rotation and refusal proofs |

When a check closes, run `scripts/close-owner-check.sh <n> --proof "<what the proof printed>"` to
append one `###` entry to `progress.md` whose body says `Owner check <n> closed` and to check that
`scripts/handover-status.sh` lists the check as closed. Use `--proof -` to read the proof text from
standard input; the helper folds line breaks onto one line. Add `--dry-run` to print the entry and leave `progress.md` unchanged. It refuses text that looks like a key,
token or other long secret value: write what the proof printed, not the credential. The helper
checks the entry on a temporary copy first, so a failed check leaves `progress.md` unchanged. After
the append it lists the owner checks still open, in order, and warns when check 2 closes while
check 1 is still open. You can also add the entry by hand, with the date, the command and what it
printed. For example:

```markdown
### 2026-12-21 (owner check 5 closed)

- Owner check 5 closed: the dry-run report listed 12 prepared cases and the approved publish
  indexed the 12 keys.
```

### 1. Trial hostname, mailbox, DNS and TLS

The owner supplies these values:

| Value | Exact form needed |
|---|---|
| `RMA_WEB_HOST` | Real public DNS name for the Web front door, for example `returns.<owner-domain>`. Not `returns.example.com`. Must be different from `RMA_MCP_HOST`. |
| `RMA_MCP_HOST` | Real public DNS name for the MCP front door, for example `mcp.<owner-domain>`. Not `mcp.example.com`. |
| `ACME_EMAIL` | Real mailbox in a real public domain, for example `ops@<owner-domain>`. Not `ops@example.com`. Caddy sends certificate notices there. |
| `RMA_ALERT_WEBHOOK_URL` | Real https alert receiver in `/etc/aienabledrma/alert.env` (root:rma, mode 640), for example the trial chat webhook or `https://alerts.<owner-domain>/rma`. Not `https://alerts.example.com/rma`. |
| DNS | One A or AAAA record for `RMA_WEB_HOST` and one for `RMA_MCP_HOST`, both pointing at this host's public IP. Inbound TCP 80 and 443 must reach the host from the public internet. Caddy obtains and renews the TLS certificate for both names from `ACME_EMAIL` over HTTP-01 or TLS-ALPN-01. No certificate file is needed. |

The same `prod.env` must hold real values for the other settings `scripts/trial-preflight.sh`
checks: `POSTGRES_USER`, `POSTGRES_PASSWORD`, `POSTGRES_DB`, `RMA_OPERATIONS_KEY`, `RAG_ADMIN_KEY`
(a different random value), `MCP_AUDIT_HASH_KEY` (`openssl rand -base64 32`),
`OIDC_AUTHORITY` (https), `OIDC_OPERATOR_CLIENT_ID`, `OIDC_OPERATOR_CLIENT_SECRET`, `MCP_CLIENT_ID`,
`STRIPE_SECRET_KEY`, `STRIPE_WEBHOOK_SECRET`, optional `STRIPE_PUBLISHABLE_KEY`, `BACKUP_REMOTE`
(an rclone destination outside the host, with `/etc/aienabledrma/rclone.conf` and
`/etc/aienabledrma/backup.age.key`), `AI_PROVIDER=openai-compatible`, `AI_BASE_URL` (https) and
`AI_API_KEY` for a hosted model.

Run in order:

```bash
cd /srv/aienabledrma
RMA_WEB_HOST=$(sed -n 's/^RMA_WEB_HOST=//p' prod.env)
RMA_MCP_HOST=$(sed -n 's/^RMA_MCP_HOST=//p' prod.env)
getent hosts "$RMA_WEB_HOST" "$RMA_MCP_HOST"       # both names must print an address
scripts/trial-preflight.sh prod.env
scripts/verify-compose.sh
scripts/prod-release.sh
curl -sS -o /dev/null -w '%{http_code}\n' "https://$RMA_WEB_HOST/health/ready"   # 200
for host in "$RMA_WEB_HOST" "$RMA_MCP_HOST"; do
  echo | openssl s_client -connect "$host:443" -servername "$host" 2>/dev/null |
    openssl x509 -noout -subject -issuer -enddate
done
```

The certificate must name each host and be valid. Send one test alert to prove the receiver is
read (render the Alertmanager configuration itself as in "Route an alert" above):

```bash
set -a; . /etc/aienabledrma/alert.env; set +a
scripts/alert-webhook.sh rma-route-test.service
```

Set the GitHub repository variables `RMA_WEB_HOST` and `RMA_MCP_HOST` to the same two host names
so the nightly watchdog watches their certificate expiry (see "4. Renew the TLS certificate").
Optionally set the repository secret `RMA_ALERT_WEBHOOK_URL` so the nightly alert issues also
reach the alert receiver (see "Route an alert").

### 2. Stripe test-mode run and webhook

The owner supplies a Stripe account in test mode and these values for `prod.env`:

| Value | Exact form needed |
|---|---|
| `STRIPE_SECRET_KEY` | Test-mode secret key `sk_test_...`. |
| `STRIPE_PUBLISHABLE_KEY` | Test-mode publishable key `pk_test_...`; needed to show the Stripe Elements card form. Leave it out only to use the plain `PaymentMethodToken` field with `pm_card_visa`. |
| `STRIPE_WEBHOOK_SECRET` | Signing secret `whsec_...` from the webhook endpoint registered in the Stripe Dashboard. |

Register the endpoint in the Stripe Dashboard with URL
`https://$RMA_WEB_HOST/payments/stripe/webhook`. This uses the hostname and TLS from check 1.
Subscribe it to the events the host handles: `payment_intent.payment_failed`,
`payment_intent.canceled`, `charge.refunded`, `charge.dispute.created` and
`charge.dispute.closed` (other signed events are recorded with no action).

Then put the keys in `prod.env` and run:

```bash
cd /srv/aienabledrma
scripts/prod-up.sh up -d --no-build web
COMPOSE="docker compose -f docker-compose.prod.yml --env-file prod.env"
$COMPOSE run --rm reconcile-payments --older-than 24
```

On `https://$RMA_WEB_HOST/`, start a paid return, open the payment page, and pay with a Stripe
test card (or `pm_card_visa` when no publishable key is set). Check that Stripe's test dashboard
shows the PaymentIntent and the return moves on. In the Stripe Dashboard use "Send test event" for
the endpoint; it must answer HTTP 200. A `payment_intent.payment_failed` or
`payment_intent.canceled` event must file an item in the human review queue at
`https://$RMA_WEB_HOST/Operator`, and `$COMPOSE logs web --tail 50` must name the accepted event.
`reconcile-payments --older-than 24` must list no disagreement for the test return.

For a local proof of the signature path without a Stripe account, `scripts/local-owner-drill.sh`
starts a local receiver and sends a signed event with `scripts/fake-stripe-webhook.sh`. That proves
the sender and HTTP path; the webhook reader and signature rules are covered by
`StripeWebhookReaderTests` and `WebhookDedupeTests`. The real test-mode run still needs the owner
keys above.

### 3. Hosted-provider eval run

The owner supplies an OpenAI-compatible chat endpoint and key:

| Value | Exact form needed |
|---|---|
| Provider base URL | An https OpenAI-compatible endpoint ending in `/v1`, for example `https://<provider-host>/v1`. The run posts to `/v1/chat/completions`. |
| Model name | The provider's exact model id, for example `<model-name>`. |
| API key | The provider's bearer key. `scripts/record-measurement.sh` passes it in `RMA_EVAL_AI_API_KEY` and never puts its value in a command line. |

The script also sets `RMA_EVAL_AI_PROVIDER=openai-compatible`, `RMA_EVAL_AI_BASE_URL` and
`RMA_EVAL_AI_MODEL` from the flags. There is no hosted eval workflow in the tree; the recording
script is the command.

```bash
cd /srv/aienabledrma
read -rsp 'RMA_EVAL_AI_API_KEY: ' RMA_EVAL_AI_API_KEY && export RMA_EVAL_AI_API_KEY
scripts/record-measurement.sh triage \
  --provider openai-compatible \
  --base-url "https://<provider-host>/v1" \
  --model "<model-name>" \
  --index "openai-compatible:<model-name>" \
  --notes "hosted-provider run by <owner> on <date>"
```

The script prints the new entry, appends one entry to `eval/triage-golden.json`, and exits 0. The
test it runs stops on purpose after the write, so the script checks for the guard message rather
than a green test run. Read `git --no-pager diff -- eval/triage-golden.json` and commit the golden
file with the change. The run needs Docker and network access to the provider; the script uses the
`mcr.microsoft.com/dotnet/sdk:10.0` image and the `rma-verify-all-nuget` volume.

### 4. Signed corpus review

The owner supplies the full name of the named reviewer, `<reviewer-name>`, a real person and not
`docs-team`. No hostname, mailbox or credential is needed; the reviewer reads the articles and
signs under their own name. `REVIEWED.sha256` proves the bytes match what a reviewer recorded; it
does not prove a person read them.

```bash
cd /srv/aienabledrma
scripts/corpus-review.sh          # exits non-zero while any article is CHANGED or NEW
# read every article the report marks CHANGED or NEW
scripts/corpus-sign.sh --env-file prod.env --by "<reviewer-name>"          # dry run: lists one command per article
scripts/corpus-sign.sh --env-file prod.env --by "<reviewer-name>" --apply  # signs every article and rewrites REVIEWED.sha256
scripts/corpus-review.sh          # must exit 0
git --no-pager diff -- knowledge-base/REVIEWED.sha256 knowledge-base
git add knowledge-base
git commit -m "docs: sign corpus review by <reviewer-name>"
```

`scripts/corpus-sign.sh` runs `DbAdmin kb-mark-reviewed` in the pack's one-shot `migrate` service
with the checkout's `knowledge-base/` mounted at `/corpus`. It needs Docker Compose and `prod.env`
on the host, but no .NET SDK. The compose run uses `--no-deps`; signing reads and writes files
only, so it needs no database. On Git Bash the script converts the corpus and env-file paths for
Docker and sets `MSYS_NO_PATHCONV=1` for the compose call. The default is a dry run that lists one
command per article; `--apply` marks every article and runs `scripts/corpus-review.sh --write`.
Run `--write` after the reading, not before: it
records what is on disk. The manifest and the articles it signs must be in the same commit.

### 5. Dataverse CRM import

The owner supplies:

| Value | Exact form needed |
|---|---|
| Dataverse organisation URL | The tenant's organisation URL, for example `https://<org>.crm.dynamics.com`. The API base is `https://<org>.crm.dynamics.com/api/data/v9.2/`. |
| App registration | Microsoft Entra ID application with client credentials: tenant ID `<tenant-id>`, application (client) ID `<client-id>` and client secret `<client-secret>`. The Dataverse application user needs read access to incidents, resolutions, annotations and products. |
| Field list | Confirm the logical names the source requests: incident `incidentid`, `title`, `description`, `statecode`, `statuscode`, `modifiedon`, `_productid_value`; resolution `description`, `actualend`; annotation `subject`, `notetext`. The filter is `statecode eq 1` (resolved). |

`DbAdmin kb-cases` accepts one source: `--file <cases.json>` or `--dataverse`. The Dataverse path
uses the client-credentials token provider in `DataverseClient.cs`, reads the four settings from
`DATAVERSE_BASE_URL`, `DATAVERSE_TENANT_ID`, `DATAVERSE_CLIENT_ID` and `DATAVERSE_CLIENT_SECRET`,
and refuses an example or placeholder host before it calls Microsoft. In Production,
`DATAVERSE_AUTHORITY_BASE_URL` must use `https://login.microsoftonline.com` unless its host is in
`DATAVERSE_AUTHORITY_HOST_ALLOWLIST` (comma-separated hosts). `scripts/owner-checklist.sh` runs
`DbAdmin validate-dataverse` in the `migrate` service for the same validation, so its check reports
the real rules; that command needs the built `migrate` image and makes no network request. Put the
values in `prod.env` (the pack passes them to the `migrate` service) and run from the host:

```bash
cd /srv/aienabledrma
mkdir -p artifacts
docker compose -f docker-compose.prod.yml --env-file prod.env run --rm \
  -v "$PWD/artifacts:/artifacts" migrate kb-cases --dataverse --report /artifacts/dataverse-report.json
# read artifacts/dataverse-report.json; it holds counts and opaque keys, never case values
docker compose -f docker-compose.prod.yml --env-file prod.env run --rm \
  -v "$PWD/artifacts:/artifacts" migrate kb-cases --dataverse --publish \
  --approve <key1,key2> --reviewed-by "<reviewer-name>"
```

Only the approved prepared cases are indexed. The report lists one opaque key per prepared case;
an unapproved prepared case stays out and the watermark does not move, so the next run reads it
again. A quarantined case is never published. Save the dry-run report before the publish; it is
the evidence that the approval keys came from the prepared cases.

### 6. Registry push and second-host key rotation

The owner supplies:

- A registry host and push credentials: `<registry-host>`, a user name and an access token or password.
- Repository names or a namespace for the images, for example `<registry-host>/<namespace>/rma-web:<commit>`, `<registry-host>/<namespace>/rma-mcp:<commit>`, `<registry-host>/<namespace>/rma-rag:<commit>` and, for the ops profile, `<registry-host>/<namespace>/rma-dbadmin:<commit>`.
- A second Linux host for the rotation rehearsal: SSH host name or IP, SSH user and key, Docker with the compose plugin, its own checkout of the release and its own `prod.env`. Give it its own `RMA_WEB_HOST`, `RMA_MCP_HOST`, `ACME_EMAIL`, `RMA_ALERT_WEBHOOK_URL`, DNS records pointing at its public IP and inbound TCP 80 and 443, as in check 1.

The pack builds the Web, MCP, RAG and DbAdmin images on the host today. Set
`RMA_IMAGE_REGISTRY` to `<registry-host>/<namespace>` and `RMA_IMAGE_TAG` to the release commit in
`prod.env` on a host that pulls images. Push them from the Linux checkout after logging in:

```bash
cd /srv/aienabledrma
export REGISTRY_HOST=<registry-host> REGISTRY_USER=<registry-user>
read -rsp 'REGISTRY_TOKEN: ' REGISTRY_TOKEN && export REGISTRY_TOKEN
scripts/push-images.sh --dry-run     # prints the four build/tag/push commands, token redacted
scripts/push-images.sh
```

The script builds and tags `rma-web`, `rma-mcp`, `rma-rag` and `rma-dbadmin` with the commit and
pushes them. To sign every pushed image by digest with cosign, set `RMA_SIGN_IMAGES=1` and
`COSIGN_KEY_FILE=<path-to-key>`; the script then requires `cosign` and signs each pushed digest, and
`--dry-run` prints the signing commands with a placeholder digest. The signature covers the digest,
not the mutable tag. A host that pulls images uses the optional override file:

```bash
docker compose -f docker-compose.prod.yml -f deploy/compose.registry.yml --env-file prod.env pull
docker compose -f docker-compose.prod.yml -f deploy/compose.registry.yml --env-file prod.env \
  --profile ops run --rm migrate migrate
docker compose -f docker-compose.prod.yml -f deploy/compose.registry.yml --env-file prod.env \
  up -d --no-build --wait
```

`scripts/prod-release.sh` remains the build-on-host deploy path. On a pulling host, run the pull,
migrate and `up` commands above instead.

Release evidence: a tag `v*` runs `.github/workflows/release-evidence.yml`, which checks out the
tagged commit (a manual run must name an existing `v*` tag), builds and scans
the four images, writes `artifacts/release-manifest.json` (tag, commit, workflow provenance, each
image ID, revision label and SBOM SHA-256) and attaches the manifest and the four CycloneDX SBOMs
to the GitHub Release for the tag. The manifest script refuses an image whose revision label does
not match the commit.

The workflow then attests the manifest and the SBOMs as build provenance with GitHub artifact
attestations, using its OIDC identity and no repository secret. Check an asset with:

```bash
gh attestation verify release-manifest.json --repo <owner/name>
```

The workflow runs the same check itself for every attached file. After the upload, it downloads
the attached release assets and runs `scripts/release-manifest.sh --verify <tag>`. The check
proves that the tag, the commit, the four images (their `rma-scan-<name>:local` reference, sha256
ID and revision), every SBOM hash and the provenance block match what was built. A GitHub Actions
manifest must name the `push` or `workflow_dispatch` event, the tag ref `refs/tags/<tag>`, a
numeric run id and attempt, the repository (when `GITHUB_REPOSITORY` is set) and a workflow run
URL that matches that repository and run id. A local manifest must name its builder, repository,
event and ref; its run fields stay empty. To do the same on a host:
`KEEP_IMAGES=1 scripts/verify-image-scan.sh`, `scripts/release-manifest.sh <tag>`, then
`scripts/release-manifest.sh --verify <tag>`. A manual workflow run with the `dry_run` input
builds, attests and verifies the files on disk without creating or changing a GitHub Release.

A tag signing key is never stored in this repository. Create a signed release tag with your own
git signing key:

```bash
scripts/sign-release-tag.sh v1.2.3
```

The script refuses a tag that already exists. Set the repository variable
`REQUIRE_SIGNED_RELEASE_TAG=true` to make the workflow refuse a tag with no valid signature. The
check is off until the variable is set.

Before using the second host, rehearse the rotation locally with synthetic values and no owner
account: `scripts/rehearse-key-rotation.sh` starts a throwaway pack and proves the old/new
`RMA_OPERATIONS_KEY`, database password, `RAG_ADMIN_KEY`, `MCP_AUDIT_HASH_KEY` and
`STRIPE_WEBHOOK_SECRET` restart path.
`scripts/rehearse-local-registry.sh` starts a second pack from the pulled registry images and
proves the old/new `RMA_OPERATIONS_KEY` there.

### Second-host preflight

Before the rotation, run this on the second host from its own checkout:

```bash
cd /srv/aienabledrma
scripts/second-host-preflight.sh prod.env
```

The script checks `RMA_IMAGE_REGISTRY` and `RMA_IMAGE_TAG`, runs `scripts/trial-preflight.sh prod.env`
for the values, hostnames, mailbox, alert receiver and DNS, and resolves the pack with the registry
override.

Then set the shell for the rotation steps without sourcing `prod.env`, which would export every
secret to each child process:

```bash
cd /srv/aienabledrma
OLD_KEY=$(sed -n 's/^RMA_OPERATIONS_KEY=//p' prod.env)   # keep the old key to prove refusal
RMA_WEB_HOST=$(sed -n 's/^RMA_WEB_HOST=//p' prod.env)
COMPOSE="docker compose -f docker-compose.prod.yml -f deploy/compose.registry.yml --env-file prod.env"
```

Rotate the five values in the order of [section 5](#5-rotate-a-key): `POSTGRES_PASSWORD`,
`RMA_OPERATIONS_KEY`, `RAG_ADMIN_KEY`, `MCP_AUDIT_HASH_KEY` and `STRIPE_WEBHOOK_SECRET`. Put each
new value in `prod.env`, run the section 5 steps, and use
`$COMPOSE up -d --no-build --wait <service>` where section 5 calls `scripts/prod-up.sh` to recreate
a service. The `POSTGRES_PASSWORD` step still sends the `ALTER ROLE` SQL through `psql` on stdin,
never in a command line. Then prove the old operator key is refused and the new key works. The header
goes to curl on stdin, so the key stays out of the command line:

```bash
NEW_KEY=$(sed -n 's/^RMA_OPERATIONS_KEY=//p' prod.env)
printf 'X-Rag-Admin-Key: %s\n' "$NEW_KEY" | curl -sS -H @- -o /dev/null -w '%{http_code}\n' "https://$RMA_WEB_HOST/metrics"   # 200
printf 'X-Rag-Admin-Key: %s\n' "$OLD_KEY" | curl -sS -H @- -o /dev/null -w '%{http_code}\n' "https://$RMA_WEB_HOST/metrics"   # 404
```

## Local owner drills and launch checklist

Run these proofs on a Linux host or any machine with Docker before the owner accounts exist:

```bash
scripts/local-owner-drill.sh
```

The drill runs `scripts/verify-proxy.sh` (the committed Caddyfile with test certificates), starts
a local webhook receiver, sends a signed Stripe event with `scripts/fake-stripe-webhook.sh` and
posts the systemd failure alert with `scripts/alert-webhook.sh` to that receiver, signs a
temporary copy of the corpus through the Compose `migrate` service with
`scripts/corpus-sign.sh`, runs `scripts/rehearse-key-rotation.sh`, the local registry, fake
Dataverse and fake Stripe API rehearsals, then runs `scripts/release-rehearsal.sh` (full production
pack deploy and rollback) and `scripts/with-age.sh scripts/restore-drill.sh`. Use
`--skip-pack --skip-restore` for the quick set, `--skip-corpus` to leave out the signing proof, or
`--skip-extra` to leave out the three extra rehearsals. These use synthetic values only. They do
not close an owner check, but they prove the paths around it. The local certificate test is for
the front door path; production TLS still needs the owner DNS names in check 1. On success the
drill prints a ready `progress.md` entry with the date and one `passed` line for each drill it
ran; paste it into `progress.md` so `scripts/handover-status.sh` shows the pass. To append the
entry from a saved log instead, run `scripts/local-owner-drill.sh > drill.log 2>&1` and then
`scripts/record-drill-pass.sh`; the helper refuses a log without the success line and checks the
new entry on a temporary copy first. The weekly
`.github/workflows/local-rehearsals-scheduled.yml` workflow runs
`scripts/local-owner-drill.sh --skip-pack --skip-restore` on a schedule and on demand and writes
the ready entry into the run summary. A person must paste that entry into `progress.md`, or copy the lines inside the block, without the fence lines, into `drill.log` and run `scripts/record-drill-pass.sh`; the
workflow has read-only permission and never changes the repository. `progress.md` keeps older
drill records as history. A pass turns stale 30 days after its heading date, so run the drill
again and paste the new entry to refresh it. The scheduled workflows are the recurring proof, and
`progress.md` is the record: when `scripts/handover-status.sh` shows a pass as stale and the
matching scheduled workflow (`local-rehearsals-scheduled`, `restore-drill-scheduled` or
`release-rehearsal`) has a green run, append a dated `###` entry to `progress.md` that names the
drill script, the word `passed` and the run URL, for example
``- `scripts/restore-drill.sh` passed in <run-url>.``; `scripts/handover-status.sh` then lists that
entry as the latest pass. A pass older than 30 days with no green scheduled run is a drill to run
again. The daily `nightly-alert` watchdog opens an issue when
a drill pass in `progress.md` is missing or older than 30 days, and closes it when a fresh pass is
recorded.

Extra local proofs run on their own and need no owner account:

- `scripts/rehearse-local-registry.sh` starts a throwaway local registry on `127.0.0.1`, pushes
the four images with `scripts/push-images.sh`, removes the local tags, pulls them back through
`deploy/compose.registry.yml`, starts a second pack from the pulled images and rotates
`RMA_OPERATIONS_KEY` there.
- `scripts/rehearse-dataverse.sh` starts a fake Dataverse endpoint on a throwaway project network
and runs `migrate kb-cases --dataverse` against it. It sets `DATAVERSE_ALLOW_LOCAL=true`, which lets
`DATAVERSE_AUTHORITY_BASE_URL` name the fake endpoint; DbAdmin refuses the local setting in
Production.
- `scripts/rehearse-stripe-api.sh` points the Stripe client at a fake PaymentIntents endpoint with
`STRIPE_API_BASE_URL`, seeds two returns with transactions, and proves `reconcile-payments` files
one disagreement and `audit-payments` reports one provider-only drift without changing anything.

### Launch checklist

Run each proof on the Linux host (or the monitoring host where noted) before launch:

| Step | Proof command | Must show |
|---|---|---|
| Owner values | `scripts/owner-checklist.sh prod.env` | every check shows its values set; each proof below still runs |
| Handover status | `scripts/handover-status.sh --strict` | exit 0: every check is closed and every local drill has a fresh recorded pass |
| Trial preflight | `scripts/trial-preflight.sh prod.env` | `The trial env is ready` |
| Compose resolve | `scripts/verify-compose.sh` | the pack resolves with no error |
| Deploy and record | `scripts/prod-release.sh` | a release line in `deploy/releases.log` |
| Front door smoke | `RMA_BASE_URL=https://$RMA_WEB_HOST RMA_OPERATIONS_KEY=$OPERATOR_KEY scripts/smoke-front-door.sh` | all checks pass |
| TLS certificate | `curl -sS -o /dev/null -w '%{http_code}\n' "https://$RMA_WEB_HOST/health/ready"` | `200` and a valid certificate for both names |
| Alert route on every host | `set -a; . /etc/aienabledrma/alert.env; set +a; scripts/alert-webhook.sh rma-route-test.service` | the receiver shows each host name |
| Restore drill | `scripts/with-age.sh scripts/restore-drill.sh` | `all restore-drill checks passed` |
| Rollback rehearsal | `scripts/release-rehearsal.sh` | `all release-rehearsal checks passed` |
| Local drills | `scripts/local-owner-drill.sh` | `all requested local owner drill checks passed` |
| Stripe test-mode run | `STRIPE_WEBHOOK_SECRET=$(sed -n 's/^STRIPE_WEBHOOK_SECRET=//p' prod.env) scripts/fake-stripe-webhook.sh --url "https://$(sed -n 's/^RMA_WEB_HOST=//p' prod.env)/payments/stripe/webhook"` | `HTTP 200`, then a dashboard test event and a paid test return |
| Hosted eval | `scripts/record-measurement.sh triage ...` | one reviewed entry appended to `eval/triage-golden.json` |
| Signed corpus | `scripts/corpus-review.sh` | exit 0 after `scripts/corpus-sign.sh --env-file prod.env --by "<reviewer-name>" --apply` |
| Dataverse dry run | `kb-cases --dataverse --report ...` | report keys reviewed before `--publish --approve ...` |
| Key rotation rehearsal | `scripts/rehearse-key-rotation.sh` | `all key-rotation rehearsal checks passed` |
| Local registry drill | `scripts/rehearse-local-registry.sh` | `all local registry rehearsal checks passed` |
| Fake Dataverse drill | `scripts/rehearse-dataverse.sh` | `all fake Dataverse rehearsal checks passed` |
| Fake Stripe API drill | `scripts/rehearse-stripe-api.sh` | `all fake Stripe API rehearsal checks passed` |
