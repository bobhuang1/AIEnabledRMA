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
| Backup, reconcile and alert units | `deploy/rma-backup.service`, `deploy/rma-backup.timer`, `deploy/rma-backup-freshness.service`, `deploy/rma-backup-freshness.timer`, `deploy/rma-reconcile.service`, `deploy/rma-reconcile.timer`, `rma-alert@.service` | backup 01:20 nightly, reconcile 02:40, freshness check 05:20; `OnFailure` sends one alert |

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
curl -fsS -H "X-Rag-Admin-Key: $OPERATOR_KEY" "https://$RMA_WEB_HOST/metrics" | head -3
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
`rules.yml` holds eight alert rules: a triage failure, a retrieval fallback, a failed payment, a
model that answers slower than twenty seconds, a human-review queue above ten items for thirty
minutes, an overdue knowledge review, a failed customer notification, and a rate-limit fallback
to the in-process counter. Each one names the section of this runbook to read next. The fourth reads the histogram
beside the counters: `rma.chat.duration` is how long the model call took, and `rma.chat.tokens` is
what the provider said it used, so the cost and the wait of a real provider are numbers rather
than a guess.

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

Audit rows and terminal returns past their window are deleted by `prune`, dry run by default:

```bash
$COMPOSE run --rm reconcile-payments prune
$COMPOSE run --rm reconcile-payments prune --business-records --apply
```

A customer's personal details are anonymised in place and their address rows removed with
`erase-customer`; returns stay for accounting. The dry run prints the masked match first:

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
default next review is `ReviewIntervalDays` after the review date.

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
or stale successful runs. They use only the repository token. Host-side backup alerts also skip
Alertmanager: the backup, freshness and reconcile services carry `OnFailure=rma-alert@%n.service`, which runs
`scripts/alert-webhook.sh` and posts an Alertmanager-shaped payload to the https receiver in
`/etc/aienabledrma/alert.env` (copy `deploy/alert.env.example`, mode 600). The freshness timer checks
daily at 05:20 and fails when the newest encrypted destination object is older than
`BACKUP_MAX_AGE_HOURS` (default 26).

Prove the path once, with a test alert rather than a real incident:

```bash
amtool --alertmanager.url=http://alertmanager:9093 alert add alertname=RmaRouteTest severity=warning
```

The receiver answers, and the message names `RmaRouteTest`. Resolve it afterwards, and read the
Alertmanager log if nothing arrives: its configuration is the file above.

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
then checks DNS for both hostnames and runs `verify-compose.sh`. Use `--skip-dns --skip-compose`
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
# 2. change it in the server; the container's own variables name the role and the database
$COMPOSE exec postgres sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB"'
#    ALTER ROLE <the POSTGRES_USER value> WITH PASSWORD '<the new value>';
# 3. recreate the clients
scripts/prod-up.sh up -d --no-build web mcp
```

Do not restart the `postgres` container for this. `POSTGRES_PASSWORD` is read only when the data
directory is first created, so a restart changes nothing. If step 3 fails, set the password back in
the database and in `prod.env`, and recreate the clients.

### Operator and RAG admin keys

Generate two new random values, one for `RMA_OPERATIONS_KEY` and one for `RAG_ADMIN_KEY`. Put both
in `prod.env`, because the two hosts need different values. Then recreate `web` and `rag`. To prove
the change, send the header with the new value and with the old one:

```bash
curl -sS -o /dev/null -w '%{http_code}\n' -H "X-Rag-Admin-Key: $NEW_KEY" "https://$RMA_WEB_HOST/metrics"   # 200
curl -sS -o /dev/null -w '%{http_code}\n' -H "X-Rag-Admin-Key: $OLD_KEY" "https://$RMA_WEB_HOST/metrics"   # 404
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

## What this runbook does not cover

- Writing a schema migration, and the review rule for a corpus article: see `AGENTS.md` and
  `knowledge-base/README.md`.
- The identity provider's realm, the token flows and the MCP transport: see [`mcp.md`](mcp.md).
- Choosing an embedding model, and turning the vector store on: see the "Knowledge store" section of
  `README.md`.

## Trial launch: hostname, mailbox and TLS

The production pack is ready for a trial deployment, but three values come from the owner and not
from this repository: a real hostname for the Web and MCP front doors, a real mailbox for the ACME
account and alert receiver, and a TLS certificate for the hostname. Until they are supplied, the
example values in `deploy/prod.env.example` are refused by name at startup.

When the values arrive, do these checks in order:

1. Put the real `RMA_WEB_HOST`, `RMA_MCP_HOST` and `ACME_EMAIL` in `prod.env`, point both hostnames
   at the host, and confirm DNS answers:
   `getent hosts "$RMA_WEB_HOST" "$RMA_MCP_HOST"`.
2. Run `scripts/verify-compose.sh` and `scripts/prod-release.sh` as in sections 1 and 2.
3. Prove TLS from outside the host:
   `curl -sS -o /dev/null -w '%{http_code}\n' "https://$RMA_WEB_HOST/health/ready"` must print
   `200`, and `openssl s_client -connect "$RMA_WEB_HOST:443" -servername "$RMA_WEB_HOST" </dev/null`
   must show a certificate valid for that name.
4. Render the alert receiver with the trial mailbox or chat webhook and send one test alert, as in
   "Route an alert" above. The trial has no reader until this alert arrives.

A trial deployment with no mailbox and no TLS is not a trial: the host refuses to start without the
hostname, and the browser refuses the card form and operator sign-in without a trusted certificate.

## Release images from a registry and key-rotation rehearsal

The pack still builds the Web, MCP and RAG images on the host from the checked-out commit;
`scripts/prod-release.sh` records the image ids so `scripts/prod-rollback.sh` can put the previous
release back. A deployment that pulls images instead of building needs two things this repository
cannot supply: the registry to push them to, and a second host to prove that rotating
`POSTGRES_PASSWORD`, `RMA_OPERATIONS_KEY`, `RAG_ADMIN_KEY`, `MCP_AUDIT_HASH_KEY` and
`STRIPE_WEBHOOK_SECRET` against the live pack leaves the old credentials refused. Section 5 has
the per-secret steps and the proof for each one; run them on the second host when it exists.

## Corpus re-review sign-off

`REVIEWED.sha256` proves the bytes match what a reviewer recorded; it does not prove a person read
them. The synthetic `docs-team` provenance in the articles does not name a person. A named reviewer
must run `scripts/corpus-review.sh`, re-read every `CHANGED` or `NEW` article, then run
`scripts/corpus-review.sh --write` and commit the manifest with the articles in the same change.
Until that happens, the corpus is a reviewed-by-process corpus, not a signed one.
