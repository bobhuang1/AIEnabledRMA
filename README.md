# AI-Enabled RMA

An end-to-end returns (RMA) reference implementation. A language model helps the customer
describe and troubleshoot the fault, while a **deterministic, auditable policy** decides
eligibility, coverage, and money. The AI can suggest a fix — it can quote nothing and approve
nothing. Every eligibility decision, every price, and every state change comes from the same
policy evaluator whether the caller is the web wizard, an MCP agent, or a test.

GPL-3.0 licensed — see [LICENSE.md](LICENSE.md).

## What you can try in five minutes

```bash
docker compose up -d                                  # PostgreSQL 16 on :5432
export ConnectionStrings__Rma='Host=localhost;Port=5432;Database=rmadev;Username=rmauser;Password=rmapassword'
dotnet run --project tools/DbAdmin -- reset --force  # migrate + seed demo data
dotnet run --project src/AIEnabledRma.Web            # wizard on http://localhost:5xxx
```

Open the wizard and start a return. The shipped demo catalog gives you a device for every
policy outcome:

| Serial | Warranty | Wizard behaviour |
| --- | --- | --- |
| `AX2-0001-0001` | In warranty | Free replacement, no payment step |
| `AX2-0001-0005` | Expired, in window | **Paid repair — walks the payment step, $69.00** (`AX-200-HS`) |
| `BX1-0003-0001` | Shipped 1,200 days ago | Refused: outside the return window |
| `AX2-0001-0002` | Return already on its way | Human review: duplicate request |
| `NO-SUCH-SERIAL-0000` | Unknown | Refused: not in the catalog |

Use customer `j.smith@example.com` (a seeded account). Typing just `Smyth` exercises the
ambiguous-identity path; `j.smith@example.com` resolves to exactly one customer.

> The seeder expresses every warranty and shipping window relative to the day it runs, so the
> table above holds whenever the demo is seeded. These are stored dates, not rules, so a
> database seeded months ago drifts as the wall clock moves — re-anchor it with
> `dotnet run --project tools/DbAdmin -- reset --force`. The live wizard suite does not rely on
> the calendar at all: it seeds from a fixed anchor and pins the host clock to it.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Docker (for the PostgreSQL server) — or any PostgreSQL 16 you can point the connection at
- `RMA_TEST_CONNECTION` if you want the live-database tests to run (see [Tests](#tests))

## Repository layout

| Project | Purpose |
| --- | --- |
| `src/AIEnabledRma.Domain` | Entities, `RmaWorkflow` state machine, policy evaluator, abstractions. No I/O. |
| `src/AIEnabledRma.Data` | PostgreSQL via EF Core 10, repositories, migrations, schema bootstrap, demo seed. |
| `src/AIEnabledRma.Ai` | Provider selection, startup validation, the bundled fake payment gateway. |
| `src/AIEnabledRma.Rag` | In-process knowledge index (BM25-ish retrieval) that feeds the AI with troubleshooting articles. |
| `src/AIEnabledRma.Http` | Shared ASP.NET Core request-id middleware and HTTP request context used by the Web, MCP and RAG hosts. |
| `src/AIEnabledRma.Mcp` | MCP tool server: the same policy and lookups exposed to an agent. |
| `src/AIEnabledRma.Web` | Customer-facing return wizard (ASP.NET Core MVC). |
| `tools/DbAdmin` | Migrate, seed, reset, prune and inspect the database from the command line. |
| `tests/AIEnabledRma.Tests` | The full suite, incl. live PostgreSQL sequence and end-to-end wizard suites. |

The Web and MCP hosts call the same `AddRmaData` registration, so the fuzzy-match thresholds an
agent's lookup tool uses cannot drift apart from the ones the tests exercise. The RAG host
serves the knowledge index and references the domain and privacy projects, not the data project, so
it opens no database unless the vector store is enabled.

The Web, MCP and RAG hosts share one request-id middleware from `AIEnabledRma.Http`. A caller may
send an `X-Request-ID` header: a value of 8 to 64 letters, digits, `.`, `_` or `-` is kept and
echoed; a missing or malformed value is replaced with a fresh 32-hex id instead of being refused.
The resolved id is on the response header, in the log scope and in stored audit rows (triage
refusals and MCP tool calls), so one request can be followed across hosts.

The customer wizard is the deliberate exception. Its intake calls `LookupExactAsync`, which
accepts only a serial number or alternate identifier (MAC, IMEI) the caller typed in full — no
fuzzy scoring, no catalog scan. Fuzzy intake was an enumeration oracle: an anonymous visitor
could walk the catalog a serial prefix at a time, and every hit opened a return against the
real unit, which then blocked its owner as a duplicate.

Intake also counts only returns that have actually committed the unit — `AwaitingShipment`
through `Repaired`. A return someone is still filling in used to count, which meant anyone who
knew a serial could hold a unit by starting a return and walking away; the owner was then turned
away as a duplicate. Confirmation re-checks the unit with its own id excluded, so two returns for
one unit cannot both reach `AwaitingShipment`. Agent paths (`find_device`,
`check_warranty_coverage`, `get_fee_quote`) keep fuzzy resolution, because that caller is supposed to
already hold partial information.

## Setup

### 1. Start PostgreSQL

```bash
docker compose up -d
```

This runs PostgreSQL 16 exposed on `localhost:5432` with `rmauser`/`rmapassword` (demo
credentials only).

### 2. Configure the connection

The checked-in `appsettings.json` ships a **placeholder** connection string — nothing that
touches the database will work until you supply a real one. Use an environment variable
(exactly the name EF config binding expects):

```bash
export ConnectionStrings__Rma='Host=localhost;Port=5432;Database=rmadev;Username=rmauser;Password=rmapassword'
```

On Windows PowerShell:

```powershell
$env:ConnectionStrings__Rma='Host=localhost;Port=5432;Database=rmadev;Username=rmauser;Password=rmapassword'
```

Never commit a connection string containing a real password. Local overrides go in
`appsettings.Development.json` / `appsettings.Local.json`, both git-ignored.

### 3. Create the schema and seed demo data

```bash
dotnet run --project tools/DbAdmin -- reset --force
```

or, if the database already exists:

```bash
dotnet run --project tools/DbAdmin -- migrate
dotnet run --project tools/DbAdmin -- seed
```

`DbAdmin` commands: `migrate` (exits non-zero when any migration is still pending), `migrations`,
`seed` (only when the catalog is empty), `reset --force` (drop schema, migrate, seed, realign the
RMA number sequence), `stats`, `refusals` (what the scope guard turned away, ranked — see below),
`prune` (delete rows past their retention window — see below), `erase-customer` (anonymise one
customer and remove addresses, dry run by default), `kb-review-due` (list knowledge articles due
for review, exits non-zero when any are due), `kb-mark-reviewed` (update an article's review fields
and `REVIEWED.sha256` in one step, dry run by default), `kb-cases` (turn resolved support cases
into knowledge, dry run by default; publishing needs the approved case keys), `weekly-digest`
(print open review items and failed customer messages, optionally queue one weekly email), and
`gaps` (rank refused questions by shared words), and `request-timeline <request-id> [--json]`
(one view of triage refusals and MCP audit rows for that request id; `--json` writes one object).

### Retention

Five audit tables and terminal outbox messages are kept for their retention window, and terminal
returns are kept for seven years. `prune` is an operator-run command: it is not a background job in a host and not an HTTP
endpoint, for the same reason `migrate` and `seed` are not — a running site should never be a way to
delete production data.

| Table | Kept | Aged from |
| --- | --- | --- |
| `mcp_tool_calls` | 90 days | the call (`at_utc`) |
| `operator_actions` | 730 days — the default return window | the action (`at_utc`) |
| `review_items` | 90 days **after resolution** | `resolved_at_utc`; an open item is never pruned |
| `webhook_events` | 90 days | the delivery (`received_at_utc`) |
| `triage_refusals` | 365 days | the refusal (`at_utc`) |
| `notification_outbox` (sent or failed only) | 90 days | created (`created_at_utc`); a pending message is never pruned |
| `rma_requests` (closed, cancelled or rejected only) | 2555 days (seven years) | `updated_at_utc`; an open return is never pruned |

`DbAdmin stats` prints these five tables after the business ones, because the number an operator wants
before a prune run is how much has accumulated, not only how many returns exist. `--json` writes the
same counts as one object, in the same two groups (`{"business":{…},"audit":{…}}`, one line), so a
monitor can scrape how fast the audit tables fill between prune runs instead of parsing the padding;
the text view is unchanged, and is still the one to read.

```bash
dotnet run --project tools/DbAdmin -- stats                              # row counts, business and audit
dotnet run --project tools/DbAdmin -- stats --json                       # the same counts, one JSON object
dotnet run --project tools/DbAdmin -- prune                              # dry run: counts only
dotnet run --project tools/DbAdmin -- prune --apply                      # delete what the dry run counted
dotnet run --project tools/DbAdmin -- prune --webhook-events --apply     # one table at a time
dotnet run --project tools/DbAdmin -- prune --check                      # exit 3 when any table is past its window
```

`prune --check` is the read-only question the daily host timer runs (`deploy/rma-retention-check.timer` at 05:47): it prints the same dry-run report, records no sweep run, deletes nothing, and exits 3 when the total is not zero, which starts `rma-alert@rma-retention-check.service`. Exit 1 stays for a usage or database error, so a misconfigured host never reads as rows to delete. The prune itself stays an operator command.

The dry run is the default and prints the cutoff it would use and the rows it would lose per table, so
`--apply` is a decision about a number somebody has seen rather than a guess. Naming no table prunes
all seven; naming one limits the run; an unrecognised flag is refused rather than treated as "no table
named", because with `--apply` that would quietly turn one table into the whole trail. Each delete is a
range scan on the column the table already indexes for time, and the count and the delete are built
from one query, so the report cannot promise a number the next command does not remove.

`erase-customer --email <email> [--customer-id <guid>] [--apply]` anonymises the matching customer
row, clears its personal fields, removes its address rows and leaves every return in place; the
email becomes a non-deliverable address unique to the customer id. Outbox messages addressed to the
customer are redacted in the same transaction, keeping only their delivery state. It is a dry run unless
`--apply` is passed, and stops the service that emails the customer from reaching them again.

`operator_actions` is tied to the return window on purpose: an action explains a decision for as long
as that decision can be disputed, and keeping the return while deleting who moved it would leave the
evidence half gone. `review_items` is aged from resolution rather than creation, so an item opened long
ago and closed yesterday is one day old as far as the queue is concerned. A window of zero or less is
refused at startup of the command rather than honoured, because it is not a short retention period —
it deletes the row that was just written. Raising `RmaPolicy:ReturnWindowDays` in a deployment does
not move the retention window with it; the two are equal at their defaults, and moving one without the
other is a decision for whoever changes it.

### Reconcile payments

A webhook is the fast path: the provider reports a capture and the return moves. A delivery that was
lost, rejected or never configured leaves the opposite state — the money has moved at the provider,
the row still says the deposit is only authorised, and nothing records that anybody asked.
`reconcile-payments` asks.

```bash
# returns carrying a transaction, untouched for the six-hour default window
dotnet run --project tools/DbAdmin -- reconcile-payments
dotnet run --project tools/DbAdmin -- reconcile-payments --older-than 24 --take 50
```

It reads those returns, asks the gateway what each transaction became, and files a `payment-mismatch`
review item where the answer is not what the return's own status implies: captured for a return in
repair or beyond, voided for a cancelled one, still authorised before that. It never changes a
return — the operator reads the item and decides — and it files at most one open item per return, so
a nightly run does not bury the queue in the same sentence; resolving the item lets a later run file
it again. Exit code 2 means the provider could not be asked about something and nothing was filed for
it, which is a different answer from "nothing was wrong".

Against the bundled fake gateway every process starts with an empty authorisation book, so a
development run reports those transactions as unanswered rather than as disagreements — that is the
fake's memory, not the command's judgement; against Stripe the same run is the real check.

### Scheduled reconciliation

`reconcile-payments` only finds a lost delivery when it runs, so the production pack ships it as a
one-shot service and the deployment runs that on a timer. It cannot run from the host's crontab: the
pack's `postgres` publishes no port, and the sweep runs on the pack's network instead — a container
that exits when the sweep is done. It sits behind the `ops` profile, so `docker compose up` never
starts it, and it has no restart policy of its own, because a run that finished is not a run that
crashed.

```bash
# one sweep, by hand
docker compose -f docker-compose.prod.yml --env-file prod.env --profile ops run --rm reconcile-payments

# flags pass through
docker compose -f docker-compose.prod.yml --env-file prod.env --profile ops run --rm reconcile-payments --older-than 24 --take 200
```

Two units are in `deploy/`: `rma-reconcile.service` runs that one command, and `rma-reconcile.timer`
fires it nightly at 02:40 with `Persistent=true`, so a night the host was down is swept when it comes
back rather than skipped. Install them on the host that holds `prod.env`, adjusting `WorkingDirectory`
and `User` in the service to that checkout:

```bash
sudo cp deploy/rma-reconcile.service deploy/rma-reconcile.timer /etc/systemd/system/
sudo cp deploy/rma-alert@.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now rma-reconcile.timer
systemctl list-timers rma-reconcile.timer      # when it next fires
journalctl -u rma-reconcile.service -n 50      # what the last run said
```

A failed sweep carries `OnFailure=rma-alert@%n.service` and reaches the same alert receiver as the
backup units.

A crontab line does the same where there is no systemd, at the cost of the journal:

```cron
40 2 * * * cd /srv/aienabledrma && docker compose -f docker-compose.prod.yml --env-file prod.env --profile ops run --rm reconcile-payments >> /var/log/rma-reconcile.log 2>&1
```

What the run means: exit 0 is every transaction answering as the return implies, exit 2 is the
provider not answering about something — systemd records that as a failed unit, cron as a log line,
and it is the case worth reading rather than retrying. The default `--older-than` window is six hours,
so running it much more often than that mostly re-reads rows the previous run already answered;
mismatches arrive in the operator queue as one open `payment-mismatch` item per return, and resolving
one lets a later run file it again.

Every run is recorded in `sweep_runs`, because a clean review queue is what a healthy nightly
run and a timer that stopped a week ago both leave behind. `/health`'s gated details carry it
under `reconciliation` (`outcome`, `lastRunAtUtc`, `ageHours`, `stale`, `needsAttention`, and the
sentence in words), and the operator dashboard prints that sentence above the queue. A run the
provider left half-answered is recorded as failed rather than as a quiet night, a run that
crashed is recorded before the process exits, and no run at all reads as stale: 26 hours after
the last one, because the timer fires at 02:40 and a missed night is exactly what that silence
means. The sentence lives in one place, so the words an operator reads and the fields a monitor
scrapes cannot disagree.

### Audit payments

`audit-payments` is the sweep that finds a capture or a void the two sides disagree about, whichever
side is wrong. It compares every return carrying a transaction with the provider and has no staleness
window, because the shape it exists for is a capture whose row write lost a race: the money moved, the
row still says `Received`, and that row was written seconds ago — the one case `reconcile-payments`
skips on purpose, since its window is what tells a lost delivery from a slow one.

```bash
dotnet run --project tools/DbAdmin -- audit-payments            # every return carrying a transaction
dotnet run --project tools/DbAdmin -- audit-payments --take 50  # the first 50, and the report says so
```

Each drifting line starts with the side that holds the capture or void. `provider only` means the
money moved and this database never recorded it; `row only` means the return claims a capture the
provider never took, which is a customer told they paid when they did not; `mismatch` means both hold
one and they are not the same. It files nothing and changes nothing — `reconcile-payments` is the
command that files review items — so exit code 3 means drift was found, 2 means the provider could not
be asked about something, and 0 means every transaction agreed. Against the bundled fake gateway every
process starts with an empty authorisation book, so a development run reports those transactions as
unanswered rather than as drift; against Stripe it is the real comparison.

### The review queue

The operator dashboard is where a review item is resolved, but a headless deployment has no
browser and no sign-in, and the payment mismatch the 02:40 sweep files is a row only a psql
session could see until now. `review-queue` prints the open items with the five facts one is
judged on: its source, its reason, the return it names, the transaction, and the two sums the
reconciliation run stored.

```bash
dotnet run --project tools/DbAdmin -- review-queue            # every open item, up to 100
dotnet run --project tools/DbAdmin -- review-queue --take 50  # the oldest 50, and the report says so
```

Each line ends in `expected` and `provider holds`, and says `unknown` where the item recorded
nothing rather than printing a bare amount or a zero: an item that is not about money has no sum,
which is a different answer from one that recorded 0.00. An item that names no return -- a start
the policy sent to a person creates none -- prints `(no return)` instead of a blank. The two
sums are there because the reason code cannot carry them: two equal states holding two different
amounts is money that moved unrecorded, and a queue that printed only the states would call it a
match. It reads and never resolves; the dashboard is still the only place that closes an item,
and it exits 0 whatever the queue holds, because items waiting is not a failure of the listing.

### Refused questions

A question the scope guard turns away never reaches the model, and until the pipeline started
recording it nothing said what had been asked: the customer saw a canned sentence and the question
was gone. `refusals` prints what was refused, grouped by the guard's reason and the redacted
statement, most asked first — the cheapest evidence of what the corpus cannot answer, and the input
to the next corpus review.

```bash
dotnet run --project tools/DbAdmin -- refusals                             # last 30 days, 20 most asked
dotnet run --project tools/DbAdmin -- refusals --days 90 --take 50         # a wider window, a longer list
```

The statement is stored after the pipeline's redaction pass, so it carries `[EMAIL_1]` and friends
where identifiers were typed rather than the identifiers themselves; it is truncated to a sentence,
and `prune --triage-refusals` applies the 365-day window above. A refusal is a corpus gap rather than
a fault, so the command exits 0 whatever it finds, and a window with nothing in it says so instead of
printing a bare header.

### One request across hosts

Every Web, MCP and RAG HTTP response carries `X-Request-ID`: a safe value from the caller is kept,
and a missing or malformed one is replaced with a fresh 32-hex id. The id is in the response header,
in the log scope and in stored audit rows, so one request can be followed across hosts.
`request-timeline <request-id>` prints every stored audit row that carries one id, oldest first:
triage refusals (the model-side trail) and MCP tool calls. Model calls are not stored as separate
rows. The command only reads. It exits 2 for an id it does not accept (8 to 64 letters, digits,
`.`, `_` or `-`), and prints `(none)` when no row carries the id. `--json` writes the same rows as
one compact line with `request_id` and `entries` (`at`, `source`, `summary`), like `stats --json`.

```bash
dotnet run --project tools/DbAdmin -- request-timeline 8f3c2a91
dotnet run --project tools/DbAdmin -- request-timeline 8f3c2a91 --json
```

### Database backups

A dump on the host that holds the database is not a backup: it fails with the disk, the host and the
account that made it. `scripts/backup.sh` writes one to a destination outside the host, keeps a local
copy so a restore does not have to reach the network first, and prunes both to the retention window
in the same run.

```bash
BACKUP_REMOTE=s3:rma-prod-backups/postgres scripts/backup.sh backup   # dump, verify, encrypt, upload, prune
BACKUP_REMOTE=s3:rma-prod-backups/postgres scripts/backup.sh list     # names at the destination
BACKUP_REMOTE=s3:rma-prod-backups/postgres scripts/backup.sh fetch    # newest one back; name on stdout
BACKUP_REMOTE=s3:rma-prod-backups/postgres scripts/backup.sh purge-plaintext  # delete the old *.dump objects
```

`BACKUP_REMOTE` is an rclone destination, so one command covers object storage and a remote host:
`s3:bucket/prefix`, `b2:bucket/prefix`, `sftp:backup.example.com:/srv/rma`, or
`local:/mnt/offsite/rma` for a volume mounted from somewhere else. `local:` is a directory mounted
into the rclone container, which is the case the restore drill uses because it needs no credentials.
Object-store and SFTP credentials live in `rclone.conf` on the host (`RCLONE_CONFIG_DIR`, default
`/etc/aienabledrma`), never in `prod.env`: a storage key in the same file as the database password is
one file to leak instead of two, and `prod.env` is copied into every container.

The dump does not run on the host. `scripts/backup.sh` invokes it in the pack's own database
service -- `docker compose -f docker-compose.prod.yml --env-file prod.env exec -T postgres` --
because that server publishes no port and its container is where the credentials already are.
`COMPOSE_FILE` and `ENV_FILE` name another pack if the database lives in one. It is the only
route to the database, and the restore drill takes it too: the drill starts its throwaway server
as a `postgres` service, so the command the 01:20 timer runs is the command the gate proves, and
a service renamed on either side fails a test rather than a night's backup.

The destination holds ciphertext. Every dump is encrypted with [age](https://age-encryption.org/v1)
to an X25519 identity before it is uploaded, so a bucket, a backup host or a mounted disk is
unreadable to the people its own access policy admits, who are not the people allowed to read this
database. age authenticates what it writes: a wrong key, a damaged object or one altered at the
destination fails to open instead of decrypting to something shaped like a dump, and the header names
the format version -- which is what a file whose job is to still open in ten years needs. `fetch`
opens the newest object back into `BACKUP_STAGING`, so a restore gets a dump rather than having to
know how it was wrapped.

The identity is `BACKUP_AGE_IDENTITY`, default `$RCLONE_CONFIG_DIR/backup.age.key` -- beside
`rclone.conf`, never in `prod.env`, which is copied into every container. `age` is packaged for
Debian and Ubuntu; nothing else on the host is needed.

```bash
sudo apt install age
sudo install -d -o root -g rma -m 750 /etc/aienabledrma
age-keygen -o /etc/aienabledrma/backup.age.key
sudo chown root:rma /etc/aienabledrma/backup.age.key
sudo chmod 640 /etc/aienabledrma/backup.age.key
```

Keep a copy of that file somewhere other than the destination. A dump without its identity is a
bucket of noise, and losing the key loses every copy at once. The script refuses to run without it,
and it derives the recipient from the identity on every run rather than keeping a second file that
can drift from the key beside it.

Copies written before the move to age were AES-256-CBC, and they stayed restorable until retention
deleted the last of them: the migration on 2026-11-24, plus the default fourteen-day window, plus the
hour the last copy was written. That made 2026-12-08 the last day a restore could need the old branch.
Everything at the destination is now age v1 and `decrypt()` is age only. The passphrase file that
branch read was removed with it on 2026-12-09 — a file kept for objects that no longer exist is a
secret with no reader — so an object in the old format fails to open rather than being read by a
second cipher, and the restore drill no longer writes one.

Two checks run before the file leaves. It must be larger than a kilobyte (an empty dump uploads
happily and is found at the restore), and `pg_restore --list` must read it (a file the restore tool
cannot open is not a dump). Either failing deletes the file, uploads nothing, and exits non-zero.

Retention is `BACKUP_KEEP_DAYS` (default 14) and applies on the destination and in `BACKUP_STAGING`
(default `/var/backups/aienabledrma`), so neither side grows without somebody deciding it should.
Names are `rma-YYYYmmddTHHMMSSZ.dump.enc`: fixed-width UTC, which is what makes "the newest" a
sort rather than a guess — and what the drill and `fetch` both rely on. An unencrypted
`*.dump` left by an earlier version is still inside the retention window, so it ages out instead
of staying readable at the destination for ever; `fetch` never returns one.

Aging out is not soon enough for a copy that is readable today. `purge-plaintext` lists the `*.dump`
objects at the destination, prints them, deletes exactly those, and reads the destination again until
it stops listing them. Not once: an object store can still list an object it has just deleted, and a
single reading would call a purge that worked a failure. The wait is bounded — a destination that
still lists them after half a minute is a purge that failed, and the run says so and names them —
and no `*.dump.enc` matches its pattern, so the backups stay. It needs no key — it deletes rather
than opens — which is what lets a host that has lost its key still take the plaintext off. The
restore drill plants such a copy and fails unless the purge leaves no readable dump behind.

Because it is the mode that destroys something at the destination, it can be read first:
`purge-plaintext --dry-run` prints the same list and stops, saying that nothing was deleted. The
flag is accepted there and nowhere else — a `backup` that silently accepted it would look like a
rehearsal and behave like every other night.

`deploy/rma-backup.service` runs one backup and `deploy/rma-backup.timer` fires it nightly at 01:20,
before the reconciliation sweep, with `Persistent=true` so a night the host was down is not skipped.
`deploy/rma-backup-freshness.service` and its daily timer at 05:20 check that the newest encrypted
object at the destination is no older than `BACKUP_MAX_AGE_HOURS` (default 26).
`deploy/rma-disk-space.service` and its daily timer at 05:37 fail when the Docker volume store, the
backup staging directory or the checkout keeps less than `RMA_DISK_MIN_FREE_PERCENT` (default 10)
free. `deploy/rma-retention-check.service` and its daily timer at 05:47 run `prune --check` through
the pack's one-shot `migrate` service and fail when any audit table holds rows past its window; the
check deletes nothing and records no sweep run.
The backup, freshness, disk-space, retention-check and reconcile services carry `OnFailure=rma-alert@%n.service`, which runs `scripts/alert-webhook.sh` and sends an
Alertmanager-shaped alert to the receiver named by `RMA_ALERT_WEBHOOK_URL` in
`/etc/aienabledrma/alert.env`. The units run as `User=rma` in the `docker` group, so create that
account and the directories it reads and writes. Install on the host that holds `prod.env` and
`rclone.conf`:

```bash
sudo useradd --system --no-create-home --shell /usr/sbin/nologin rma
sudo usermod -aG docker rma
sudo install -d -o root -g rma -m 750 /etc/aienabledrma
sudo install -d -o rma -g rma -m 700 /var/backups/aienabledrma
sudo chown root:rma /etc/aienabledrma/rclone.conf /etc/aienabledrma/backup.age.key
sudo chmod 640 /etc/aienabledrma/rclone.conf /etc/aienabledrma/backup.age.key
sudo install -o root -g rma -m 640 deploy/alert.env.example /etc/aienabledrma/alert.env   # then edit the URL
sudo cp deploy/rma-backup.service deploy/rma-backup.timer /etc/systemd/system/
sudo cp deploy/rma-backup-freshness.service deploy/rma-backup-freshness.timer deploy/rma-alert@.service /etc/systemd/system/
sudo cp deploy/rma-disk-space.service deploy/rma-disk-space.timer deploy/rma-retention-check.service deploy/rma-retention-check.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now rma-backup.timer rma-backup-freshness.timer rma-disk-space.timer rma-retention-check.timer
systemctl list-timers rma-backup.timer rma-backup-freshness.timer rma-disk-space.timer rma-retention-check.timer
journalctl -u rma-backup.service -n 50      # what the last run said
journalctl -u rma-backup-freshness.service -n 50
```

A nightly run that cannot reach its destination exits non-zero, so systemd reports the unit failed
and starts the alert unit. That is deliberate: a schedule that answers 0 while uploading nothing is the
failure this job exists to make impossible.

### Restore drill

A dump is a backup only if it can be restored into a database this application can migrate and read
back. `scripts/restore-drill.sh` proves that end to end, and it restores what the deployment's own
backup wrote off the host rather than a dump it made a moment earlier: throwaway PostgreSQL started as the pack's `postgres` service, so the dump goes through
`docker compose exec postgres` exactly as the timer's does, seeded
through `DbAdmin seed`, `scripts/backup.sh` run twice against a destination beside the drill (so
there is a newest copy to choose and a copy past the window to prune), a fetch with the wrong
identity that has to be refused, the local copies deleted, `fetch` bringing the newest one back
decrypted, `pg_restore --exit-on-error` into a second database, `DbAdmin
migrate` with nothing left pending, and every row count read back through the application's own
context and compared with the source.

```bash
scripts/restore-drill.sh            # or: scripts/verify-all.sh restore
```

The drill needs `age` and `age-keygen` on `PATH`. `scripts/with-age.sh` runs a command with both: when
the host has neither, it downloads the official release archive, checks it against the pinned
SHA-256 digest for its platform, puts it in front of `PATH` and deletes it afterwards. Another
`AGE_VERSION` is refused until its digest is added. Nothing is installed, and the same line runs on
a host where age is present. The three pinned digests were re-checked on 2026-12-25 against the
`digest` field of the v1.4.0 assets in the GitHub releases API, and all three matched.

```bash
scripts/with-age.sh scripts/verify-all.sh restore
```

On Debian or Ubuntu the same two programs come from the package, and this script then adds nothing:

```bash
sudo apt install age
scripts/restore-drill.sh
```

It is a step of `scripts/verify-all.sh` and the `restore-drill` job in CI, because migrations
are forward-only and `reset --force` drops the database rather than restoring it — a dump that cannot
be restored into a scratch database is the failure with no other way back. It costs minutes rather
than seconds (it publishes `DbAdmin` and moves a dump through two containers), so it runs near the end;
`KEEP=1` leaves the container and the dump behind for inspection. It also runs from
`.github/workflows/restore-drill-scheduled.yml` every night at 02:17 UTC and on demand, because a
backup path breaks from outside the repository — a republished base image, a dump format change — on a
day nobody edits anything; the run's summary carries the verdict, so a red night does not need a
reviewer to say what failed. The production pack's
`web`, `mcp` and `rag` services carry a readiness check that asks their own `/health` for an HTTP 200,
and `proxy` waits for `service_healthy` before it fronts them. The probe uses bash's `/dev/tcp`
rather than curl, because none of these images ships curl and a package installed into three
production images to answer one question is a cost already declined. The MCP host's `/health` is
unauthenticated and answers only `{"status":"ok"}`: a probe cannot present a token, and that host
has no corpus or model detail to name.

### Mutation testing

A green suite says the tests pass; it does not say they would notice a wrong branch. Every change in
this repository used to be mutation-checked by hand — break the code, watch a test go red, put it back
— which is exactly the step that disappears when a change is rushed. `scripts/mutation.sh` does it
mechanically over the types where a wrong branch is a wrong decision: the policy evaluator,
`OperatorService`, the payment reconciler, the retention pruner, the webhook ledger, `PiiRedactor`, the
model half of the name pass, `ModelNameRecognizer`, and the triage scope guard, `ScopeGuard`.

```bash
scripts/mutation.sh                      # every shard, one after another
MUTATION_PROJECTS=privacy scripts/mutation.sh   # one of them, while working on it
```

It runs [Stryker.NET](https://stryker-mutator.io) inside the pinned SDK image (pinned in
`.config/dotnet-tools.json`), starts its own PostgreSQL because the operation suites are live, counts
what survived from the JSON report, and compares the counts with `mutation/baseline.json`. Two numbers
are compared per project: mutants no test killed (`survivors`) and mutants no test even reached
(`never executed`).

The report also names the test behind every kill. `killedBy` in the JSON carries test ids, and the same
document names them under `testFiles` — the classes the shard's filter ran — so
`perl scripts/mutation-report.pl killers <tree> <project>` prints each killed mutant with the tests that
killed it, from a directory laid out as a run leaves it (`mutation-reports/<project>/*.json`, which is
what unzipping the uploaded artifacts into `mutation-reports/` gives). Whether a test class earns its
place in a shard's filter is a question about that list, and the artifact answers it without a replay of
the shard: on 2026-12-05 the two policy mutants only `WebWizardTests` killed were pinned in the fast
evaluator suite red-first and the class left the filter, after which the same 95 mutants took **2 m 22 s
on the runner against 1 h 54 m 44 s**. A mutant stops at the first test that fails, so what a shard's
filter costs depends on where its mutants die in the order, not on how long the filter is.

A mutant is a mutant the run put through the tests. Rows Stryker creates and never runs — Ignored,
CompileError and Pending — are outside the population: they are counted apart and printed as not
counted, and a mutant that times out is detected rather than counted as neither a kill nor a survivor.

A budget is a measurement or it is nothing. The file records the date it was measured (`measured`) and,
under `projects`, the mutant total each project's budgets were taken from; the script refuses a file
with no date, an entry that exists without a mutant total, or a budget larger than that total, because
a number nothing can exceed cannot fail. It no longer refuses a project with no entry: every run gates
the projects that have one and reports the rest, naming each ungated shard with the command that
measures it. The placeholder this file used to hold (`9999`) passed every night for exactly that reason,
and the run prints each project's counts beside its budgets and the total they were compared with.

A survivor the budget allows carries one more record: `reasons` in `mutation/baseline.json` holds one
argument per key in `survivingMutants`, and the two have to be the same set. `MutationGateTests` refuses a
budget where an allowance has no reason, where a reason's mutant is no longer allowed, or where the
reason is a label rather than a sentence — "equivalent" on its own is a claim about every test that
could ever exist, and the sentence has to say which property makes the mutant indistinguishable, so a
reader can disagree with it. Until 2026-12-07 only privacy's five were written down (in
`mutation/trials/privacy-survivors.txt`); the three other shards allowed one each on an argument that
lived in this README and the plan, where the budget could not check it.

Two reports agree when they hold the same mutants and say the same thing about each, and what each says
is the class the counting assigns, not the status Stryker recorded: `Killed`, `Timeout` and
`RuntimeError` are all detected. Which of the three a mutant lands in is how long its test host was
allowed, not the answer the code gave — on 2026-12-06 the privacy shard's `Negate expression` on
`PiiRedactor.cs:295` was killed on one run and timed out on the next — so comparing statuses would call
two honest runs a disagreement, and a rule two runs cannot meet is one that gets waived. `perl
scripts/mutation-report.pl compare <first> <second> <project>` reads two directories copied by
`MUTATION_REPORTS` and prints a line for a mutant one report holds and the other does not, or one that
was detected on one run and survived or went unexecuted on the other; rows Stryker created and never
ran are counted apart rather than compared, because they are not part of the population a budget
describes. It exits non-zero on any difference, which is the point a budget may be written from.
`scripts/mutation-summary.sh <first> <second> <project> [measured-date]` runs that comparison and prints
the baseline counts, the surviving mutant keys and a README sentence template for the project, so a
budget is copied from the two reports instead of added up by hand. The measured date defaults to today
in UTC. It reads both reports once through
`perl scripts/mutation-report.pl summary <first> <second> <project>`, and its timeout count comes
from the first report because agreement compares detection class, not timeout status.

The budgets are per project because the measurements arrive separately, so one pair of numbers could not
say which project produced it, and a budget borrowed from the other project would be a measurement of
neither.

The budget must not rise. A survivor is either a missing test or an equivalent mutant, and raising the
budget is a decision that belongs in the change that causes it, with the reason in the message — a
budget that moves silently is the hand-run step this replaced.

The population is compared too, and not only the survivors. A run that **tests fewer mutants than the budget records**
fails its shard: a `mutate` glob that stopped matching after a file moved, a type
carried into another project, or code deleted without a new measurement leaves a shard whose survivors
fit inside its budget and whose population is no longer the one that budget describes, and two lists of
survivors can agree while the population under them has shrunk. Growth is not a failure — a change
that adds mutants and kills them is still inside its budget — while a shortfall is a stale
measurement, and the answer is the pair of runs that measures the shard at this commit. The webhooks
shard is the case that asked for this: on 2026-12-03 it ran in 3m22s having created no mutants at all,
because its `mutate` glob named a file that holds none, and a gate that counted only survivors would
have reported it within budget.

The privacy project is measured on 2026-12-06: **192 mutants tested, 187 detected (2 of them by timing out),
5 surviving and none that no test executed**, from two consecutive runs whose reports agree on all 192, and confirmed on the runner at that commit, where the pair `47707585284` and `47707773880` agrees on all 192 as well and lists the same five survivor keys; and the gate itself has run at the pushed tip — dispatch `47713164893` at `29f720d`, with the comparison on rather than measuring — printing `mutation survivors within budget` for all six shards, privacy among them at 5 survivors of 192. The
five survivors are equivalent, each with its reason in `mutation/trials/privacy-survivors.txt` — the boundary
after the last word, the whitespace key no recogniser produces, Luhn's guard behind the call site's length
check, the doubled digit that can never be 9, and the sum whose direction cancels — and the fourteen holes
beside them are pinned by tests that fail on them alone: 14 rows, 14 killed, control `PiiRedactorTests` green
at 39 passed. A sixth survivor was allowed at first: the `Logical mutation` on `458`, recorded as equivalent
because every matched token was said to carry a letter and a digit. The serial pattern's dashed alternative
accepts an all-digit right side, so "123456-7890" is an identifier under the mutant and a phone under the
original; `A_dashed_order_of_digits_is_a_phone_rather_than_an_identifier` kills it, and the budget allows
five. The budget it replaces
was 158 tested and none surviving, measured 2026-12-02, which was true of neither the file as it stands — 14
of the 192 mutants are the name pass added on 2026-12-06 — nor of the day it was taken, which counted no
holes because none had been looked for. `domain-retention` is measured on
2026-12-03 the same way: **23 mutants tested, 23 killed, none surviving and none that no test executed**, again from
two consecutive runs whose reports agree mutant for mutant. Its four survivors were pinned before the
measurement rather than after it — each of the four `<=` to `<` mutants of `EnsureUsable` was applied
alone, the class went red on exactly its own window, and the pin is one theory over all five windows.

`domain-payment` is measured on 2026-12-03 with the same two runs: **35 mutants tested, 35 killed**,
none surviving and none that no test executed. Its eleven survivors were pinned red first, one applied
at a time — two argument guards, the deduplication filter, the unanswered line, both halves of the
explanation sentence and the operator's warning — and only then measured.

`domain-webhooks` is measured on 2026-12-31 from two consecutive runs of its own at the pinned
Stryker 5.2.0 whose reports agree mutant for mutant: **66 mutants tested, 66 detected, none
surviving and none that no test executed**. The earlier 2026-12-04 budget of 18 mutants was
measured with Stryker 5.1.0 and predates the provider-id filing and merge code; the first run at
5.2.0 found 25 survivors. The blank-number `return` in `LinkAsync` is killed by
`A_blank_number_is_answered_without_a_lookup`, which watches the SQL and fails if a blank number
reaches the database. Of the 25 survivors from that run, 24 are killed by tests in
`WebhookEventLedgerTests`: the blank-provider branch returns before the advisory lock and the
provider lookup, a provider item takes the lock before it looks for an existing item, the first
provider item naming a return is linked to it, the merge copies money only when the delivery
carries both amount and currency, and it copies an explanation only when the link rule allows it.
The last survivor, the explicit `RollbackAsync`, is killed by
`A_cancelled_duplicate_delivery_does_not_report_the_event_as_handled`: it cancels the token after
the duplicate insert returns zero rows and requires the cancellation rather than a handled
answer. Its budget is therefore 66 mutants with no survivors allowed, and the first survivor takes
it over budget.

`domain-operations` is measured on 2026-12-05 from two dispatches at `f0fa18f` — `47487315990` and
`47488874821` — whose reports agree mutant for mutant: 175 entries, **130 killed, none surviving and
none that no test executed**, the other 45 ignored or unbuildable. Its budget is therefore 130 tested
mutants with no allowance for a survivor, and a single survivor takes it over budget.

`domain-policy` is measured on 2026-12-31 from two consecutive runs of its own at the pinned
Stryker 5.2.0 whose reports agree mutant for mutant: **100 mutants tested, 98 detected, 2
surviving and none that no test executed**. The earlier 2026-12-05 budget of 95 mutants was
measured with Stryker 5.1.0; the first run at 5.2.0 found four survivors. Two are killed by tests
added for them in `RmaPolicyEvaluatorTests`: a term that is only the end of a word does not match
(`A_term_that_is_only_the_end_of_a_word_does_not_match`), and `WarrantySelector.SelectGoverning`
rejects a null device (`SelectGoverning_rejects_a_null_device`). The two survivors the budget
allows are equivalent. The first is the statement mutation of the guard at
`RmaPolicyEvaluator.cs:222:9`: `SelectWarranty` passes `device` straight to `SelectGoverning`, which
throws the same `ArgumentNullException` for `device` at its own guard. The second is the `String`
mutation of `ruleId = string.Empty` at `RmaPolicyEvaluator.cs:300:18`, on the false path of
`MatchesFraudIndicator`, where the `out` parameter's value is never read because no caller reads it
there. Its budget is therefore 100 mutants with two survivors allowed, and a third survivor takes
it over budget.

`namepass` is measured on 2026-12-06 from two consecutive runs of its own: **45 mutants tested, 44 killed,
one surviving and none that no test executed**, from two consecutive runs whose reports agree on all 45.
Its four holes were pinned first, each applied alone and failing its own test: the guard's own
`ArgumentNullException` naming `redactedTexts` rather than the one LINQ raises further down, the refusal of
an answer that is empty, the `||` that makes a `names` value of the wrong kind a failure instead of an
empty list, and the refusal of an answer with no names array. All four are rows in
`mutation/trials/name-pass-model.txt`, which reruns them one at a time against that class (**4 rows, 4
killed**, control 16 passed), and the equivalent survivor is noted beside them there. That survivor is the `Equality mutation` of
`start < 0 || end <= start` to `end < start` in `Parse`: `start` is the index of a `{` and `end` the index
of a `}`, so the two can never be equal, no text exists that tells the two comparisons apart, and the
budget allows the one.

`domain-scope` is measured on 2026-12-15 from two consecutive runs of its own: **47 mutants tested, 47
killed, none surviving and none that no test executed**, from two consecutive runs whose reports agree on
all 47. The earlier 2026-12-07 budget of 34 mutants went stale on 2026-12-13, when `ScopeGuard.cs` gained
the `OnTopic` flag and the ratio check; the next run found 47 mutants and four survivors, one per new
decision: the default and the refusal value of `OnTopic`, a topic share below the minimum, and the
zero-token ratio floor. Two new tests (`A_topic_word_below_the_ratio_is_still_off_topic` and
`A_zero_ratio_floor_keeps_a_function_word_question_on_topic`) and two assertions on the existing
in-scope and off-topic tests close those four. Its fifteen original holes came out of a probe of
`ScopeGuard.cs` and `ScopeGuardVocabulary.cs` together
(98 mutants, 23 detected, 75 surviving) and were pinned first, each applied alone and failing its own
test: the two constructor guards, a vocabulary with no topic word refused with the whole message it
states, the `request` guard, the reason each of the six refusals writes to the audit log, the boundary
where the topic ratio equals its minimum, and which turns of a conversation count
(`mutation/trials/scope-guard.txt`: 15 rows, 15 killed, control 14 passed). The shard mutates
`ScopeGuard.cs` alone, because the vocabulary file's share of that probe cannot be gated the same way.
Of its 64 tested mutants 60 survived: 59 are the function-word literals and one the null guard at the
top of `Derive`. Three of those are holes and are pinned red first
(`mutation/trials/scope-vocabulary.txt`: 3 rows, 3 killed, control 6 passed) - the null guard, and
`not` and `please`, the list's only two live entries: neither is a tokeniser stopword, so emptying its
literal lets the word through as a topic term. The other 57 are equivalent by the code that runs first:
every one of those words is in `TextTokens.Stopwords`, so the tokeniser drops it before this filter and
the guard's own entry never removes a token. A shard over the file would not see the two pinned ones
either: on the shard runner all 59 literals come back surviving, because the function-word set is a
static initializer that the runner's in-process execution initialises once and never re-runs, while
every row of a trial is a fresh build. So the file is measured, its holes are pinned, and a shard over
it would add a count that understates its tests.

`rag-retrieval` is measured on 2026-12-15, the first shard over `KnowledgeIndex.cs` and the first run under
Stryker 5.2.0: **153 mutants tested, 149 killed, four surviving and none that no test executed**, from two
consecutive runs whose reports agree on all 153 (`compare`: "agree ... about all 153 mutants"). The filter
names the five deterministic classes that reach the index - `KnowledgeIndexTests`, `RetrievalGoldenSetTests`,
`TriageGoldenSetTests`, `KnowledgeBaseHardeningTests`, plus `CaseIngestionTests` for its own path through the
corpus. `RetrievalCostTests` was removed from the filter on 2026-12-15: its 200 ms bound fails on unmutated
code on a slower machine, and Stryker counts that failing test as killing almost every mutant - 149 of 153
on the machine that first measured the shard - while the faster CI runner passes it and leaves 42 real
survivors. The four survivors the budget allows are equivalent, each with its reason in
`mutation/baseline.json`: the zero-candidate arm of `KnowledgeIndex.cs:122:28` (the early return keeps
`scoredAll` non-empty), the `TopK + 1` cap at `155:81` (a larger reservation cannot lower the clamped
`directSlots`), the removed score-zero guard at `278:9` (the token loop already leaves `matched` at zero),
and `categoryHints.Count >= 0` at `323:29` (a count is never negative and an empty hint set contains
nothing). All other mutants are killed by deterministic assertions. The earlier 2026-12-13 run recorded 153
killed and no survivors; it ran on the slow side of the timing bound and so did not measure the tests. The
earlier probe of the same file recorded 138 mutants, 95 detected and 43 surviving against four of those
classes; the hardening and ingestion cases are what the survivors were waiting for, which is why the
shard's filter still names them.

With that, every shard in the matrix has a budget: a run gates `privacy`, `namepass`, `domain-scope`, `domain-retention`,
`domain-payment`, `domain-webhooks`, `domain-operations`, `domain-policy` and `rag-retrieval`, and still names any
shard that has no entry and fails a run in which nothing could be gated rather than passing with no
number behind it. Budgets arrived one shard at a time, so the file's `measured` date is the newest one
it records and each project carries the day its own numbers came from. Each entry also names the
Stryker version its numbers came from - 5.1.0 for the seven older shards, 5.2.0 for `domain-scope` and
`rag-retrieval` -
and `scripts/mutation.sh` prints the pin beside the recorded versions before the first mutant runs.

The disagreement that held the first budget back was not the mutant hand-off it looked like. The
committed config carries `concurrency: 2`, and Stryker 5.x misattributes kills when several MTP sessions
run at once (stryker-net #3832): the failing run was 79 killed with 67 surviving and 12 timing out, the
shape that issue reports, while two runs at concurrency 1 killed all 158. A probe that recorded, for
every mutant session, the id in the file named by `STRYKER_MUTANT_FILE` saw one distinct id per
session, in run order, all 48 static mutants included; the injected control reads that id on every
`IsActive` call, and a concurrency-2 diagnostic that also read the control's cached id found it equal
to the file's in all 10 of its sessions, from two hosts. The host was told the right mutant each time,
so the defect was the result attribution, not the activation. Both configs pin `concurrency: 1`, and a
suite fact keeps a measured project on the runner its budget was taken from.

`.github/workflows/mutation.yml` runs it nightly at 03:17 UTC and on demand. It is deliberately not
part of per-push CI: it mutates hundreds of code paths, and the answer changes over days, not minutes.

It runs **one job per shard**, each with all six hours GitHub allows and its own artifact. The shards
together are more than one job may take — the five domain shards were costed at about 5 h 06 when they
were split, and the privacy shard is hours of its own — and a single job that runs all eight is cancelled
inside the last one. A cancelled Stryker writes no JSON and the report lives in a tree the script
deletes, so that night would leave nothing to compare and no shard would have had the ceiling it could
have used alone. Split, the wall clock is the slowest shard, a shard that hangs costs its own report
rather than the other five, and one shard going red no longer cancels its siblings. A dispatch names
the shards it wants, so a measurement is still one shard at a time; the nightly names none and gets all
eight. Each job is named for the shard it runs - `mutation domain-policy`, not `mutation` - and a
job the dispatch did not name says so in its name and runs a step named after the `Mutation-test` one
it skipped. A skipped step does not appear in a run's check list at all, so without that a dispatch
of one project listed six green jobs and read as a night that gated six.

A pull request runs the shards its change can reach. Every pull request starts the same matrix, and each
job asks its own question: does the diff against the base commit match a glob in
`mutation/stryker-<shard>.json`, or live in a test file that config's `test-case-filter` runs?
`scripts/mutation-touched.sh` answers it per shard by reading that file — the globs, and each filter
entry as the test class it names, matched against a test file's name and the types it declares — not
against any mention of the name, so a comment about `PiiRedactor` in the mutation gate's own tests no
longer schedules privacy's shard — because one file can hold several classes. So the matrix stays the
only list of shards: there is no `paths:` filter on the
trigger and no second copy of the mapping to keep in step. The tests are
half of the mapping because deleting one, or weakening it until it stops asserting, is how a survivor
is created without touching a file the shard mutates; a selector that read only the globs would run
nothing for exactly that change. The gate's own files are the third: `scripts/mutation.sh` and
`mutation/baseline.json` select every shard, because a change to either can move any shard's survivors,
and `mutation/stryker-<project>.json` selects its own shard alone, because it decides what that shard
mutates and can change its population and its survivors without touching a line the shard runs on. A
shard that starts mutating a new file, or running a new test class, is selectable the moment its config
says so. A config the selector cannot read — no file, or no `mutate` globs in it — is not "untouched":
that shard's `Decide` step fails and the review names it, because Stryker with no globs mutates the whole
project and a shard that reported a number about a population nobody chose is worse than one that went
red. The shards a change does reach run the gate, comparing survivors with the budget,
and a shard it cannot reach says so in a step of its own and measures nothing: eight green jobs on a
review that changed a paragraph would read as eight shards gated. A pull request also gets a
concurrency group of its own, keyed on the pull request rather than on the run: a review cannot be
cancelled by — or wait hours behind — the nightly measurement of the same shard, and a second push
cancels its own predecessor on the same shard instead of queueing behind it. That last part was learned
the hard way on 2026-12-13: two pushes to one pull request put `domain-operations` in one group, the
older held it for 50 minutes, and the newer job waited as "queued" with no runner until the older
finished, so the flag now cancels on a pull request and stays false for the nightly and for dispatches.

The lists in `mutation/trials/` are the evidence behind every "pinned" claim above, and nothing ran them
once they were written. `.github/workflows/mutation-trials-scheduled.yml` runs
`scripts/mutation-trials.sh` nightly at 03:47 UTC and on demand: every list in the directory, one mutant
at a time, each against the file, project and control its own header names. A row that survives — or a
control class that stops passing — fails the run, and each row is bounded: ten minutes, `TRIAL_TIMEOUT`, so
a test host that never answers reports `TIMEOUT` and fails its row instead of holding the job until its
ceiling. The one-time build in front of the rows is under the same bound — it is the one step that runs
before any row's bound can fire — and a timed-out row puts back the assemblies it was writing, the mutated
project's and the copy in the test host's bin, as well as the source file, so the next row's `--no-build`
host cannot load a half-written one; a build that times out removes its output instead, because a truncated
assembly reads as up to date to the next incremental build. A row's verdict is checked against its build as
well: the assembly its test host loaded is compared with the unmutated copy, and an identical one is reported
`UNCHANGED` rather than `SURVIVED`, so a build that skipped the mutated source cannot pass as an unpinned
mutant. Each list is also stopped at its own ceiling —
three times what it cost in the log committed beside it, plus ten minutes, or 240 seconds a row plus five
for a list that has never run — because a bound on a row is not a bound on the list: ten minutes a row for the longest list is
eleven hours, and the job would be killed with the lists after that one never run. That ceiling is also
capped by what the job has left after reserving every later list's measured time and a ten-minute deferral
— a stop cannot land before the row in flight returns from its own bound — so one list cannot spend the
night the later ones need. The caps bound a list rather than the night: the ten row-count defaults are 686
minutes against the job's 300, and the measured ceilings about 406, so the share above is what ends a night
several times slower than the logs, by stopping or skipping the lists that no longer fit; only an overridden
or absent share leaves the job timeout to kill it. The logs committed beside the ten lists add up to 6,111 s
(102 minutes end to end), which is what the job's 300 covers: the 2026-12-07 pass took 5,322 s and the
scope-guard list was re-run on 2026-12-14 in 1,157 s on a slower machine, and each list's own figure is
in its log. A stopped list fails like a survivor does and the lists after it still run. The list of lists is the directory, so a new
list is run by being committed. It is also the only check that can kill what a shard could not: a shard over
the vocabulary file reported all 59 of its literal
mutants surviving, and three of them — `not`, `please` and the null guard — die at once against a trial that
rebuilds the file, so on that shard they were never activated; the other 57 are words the tokeniser drops
before the vocabulary is consulted, which no test distinguishes. The cheap half of the job runs first —
`scripts/mutation-trials.sh --check` resolves every row against the file it names in about a second, without
docker. `scripts/mutation-totals.sh` sums the totals in those logs and names any of the three files that
no longer states the pass. On Linux the trial containers run as the checkout's own user and mount the
NuGet cache at `/nuget`, so the host-side restore can overwrite the build output a mutant's build wrote.

```bash
scripts/mutation-trials.sh            # every list, one mutant at a time
scripts/mutation-trials.sh --check    # every row still resolves; no docker
scripts/mutation-totals.sh            # sum the committed logs; check the three files state the pass
```

## Run the web wizard

```bash
dotnet run --project src/AIEnabledRma.Web
```

Walk a return:

1. **Start** (`/RmaWizard/Start`) — enter customer + serial(s), one per line.
2. **Triage** (`/RmaWizard/Triage/{id}`) — describe the fault. The bundled `example-local`
   model (deterministic canned text, not a real model) is the default AI provider in Development,
   so no API key is needed. Production refuses it: a deployment must name a real provider
   (`Ai:Provider=openai-compatible`). The description is also re-checked
   against the deterministic excluded-cause rules (`RmaPolicy:ExcludedCauses` →
   `RmaPolicyEvaluator`), so liquid or impact damage reported here is refused now rather than
   covered, because intake runs before any fault description exists.
3. **Problems** (`/RmaWizard/Problems/{id}`) — per-line detail for the bench. These descriptions
   are re-evaluated by the same rules as the triage statement, so a cause that only appears
   here can still refuse the return or turn it into a priced repair.
4. **Shipping** (`/RmaWizard/Shipping/{id}`) — choose a stored address or type a free-text one
   (matched, falling back to the customer's default with a warning).
5. **Payment** only when money is due (an out-of-warranty repair) — the fee is authorised for
   manual capture later; nothing is charged instantly.
6. **Confirm** — the review page shows the total (or "Nothing to pay. This repair is
   covered."), and submitting commits the request.

Route-id steps are addressed by the request GUID, not a session (see [Security model](#security-model-of-the-wizard)).

## Run the MCP server

The MCP server exposes the *same* policy and repositories an agent can call:

```bash
dotnet run --project src/AIEnabledRma.Mcp
```

It is a stdio MCP server by default. Configure it in Claude / an MCP client via
`npx`-style launch, or test the tools directly through their classes in
`src/AIEnabledRma.Mcp/Tools`.

For the remote transport — the same tools behind a Keycloak-issued token — see
[`docs/mcp.md`](docs/mcp.md). It starts the realm from
`infra/keycloak/realm-aienabledrma.json` with `docker compose up -d keycloak`, mints a token for
the `mcp-agent` client, and ends with a `200` from `/mcp` and a `401` without one.

Tools:

| Tool | What it does |
| --- | --- |
| `check_warranty_coverage` | Policy verdict for a serial on a given date (`Eligible`, `EligibleForPaidRepair`, `RequiresHumanReview`, `NotEligible`) + explanation + rule trace |
| `get_fee_quote` | Repair price for a device from the same per-product price table the wizard bills from |
| `find_device` | Catalog lookup by serial, MAC, IMEI or asset tag, fuzzy enough for a mistyped serial, with the warranty that governs the unit today |
| `search_devices` | Product-first search — name, model or SKU — for when the caller has no identifier to hand |
| `get_open_returns_for_device` | The in-progress returns for a unit, so an agent does not open a second one |
| `find_customer` | Customer lookup by partial name, or confirmation by complete email or phone. Every field is masked |
| `get_customer_addresses` | A customer's saved addresses, each reduced to label, postcode prefix and country |
| `get_customer_returns` | A customer's return history, so an agent sees existing requests before adding one |
| `resolve_shipping_address` | Matches free text to a customer's stored addresses, never claiming a weak match is confident, and returns the match masked |
| `reveal_customer_contact` | The same customer unmasked — name, email, phone and saved addresses — for a caller holding the support scope, with a recorded reason |

Everything the agent sees about a person comes from `CustomerProjection`, the same masking the
wizard uses: first name and surname initial, `j•••@e•••.com`, the last two phone digits, and an
address reduced to its label, postcode prefix and country. `externalCustomerId` is not exposed.
Name searches stay fuzzy — a name is not an identifier — but email and phone must be complete and
match exactly, because a partial contact search is an enumeration oracle however well the answer
is masked; terms shorter than three characters are refused outright.

Every call of every MCP tool — these five, the device lookups, and the policy tools — writes a row
to `mcp_tool_calls` (tool, caller, keyed argument fingerprints rather than values, result count, latency) and
counts against a per-caller limit of 60 calls a minute, configurable under `Mcp:Budget` — one
caller is the process on stdio and the token's client and subject on the HTTP transport. Both happen
at one choke point on the `tools/call` request rather than inside each tool, so a tool added later
is audited and throttled without anyone remembering to wrap it; a refused call is recorded before
it reaches the tool. On top of that, the customer tools above are limited to 200 customer lookups
per caller per day, because that cap is about what a call is for rather than how many there are.
The counters live in PostgreSQL (`mcp_call_stamps`), not in the process, so the limit is the caller's
limit and not each replica's: two replicas of the HTTP transport spend one allowance, and a refused
call leaves no stamp behind.
Every tool above masks except the last. `reveal_customer_contact` is D3's audited exception: the
token has to carry the support scope (`Mcp:Http:SupportScope`, `rma:support` by default), which is
a separate grant from the read scope because reading masked data and reading one unmasked record
are different permissions; the call has to state a reason; and the reason is the one argument
value `mcp_tool_calls` keeps as written, while every other argument stays a keyed fingerprint. A caller without
the grant is refused before the record is read, so a refusal is not an existence check. stdio has
no token, so a local agent's only view of a customer is the masked one, and the committed realm
lets `mcp-agent` request the scope without holding it by default — an everyday agent token cannot
unmask by accident. The HTTP transport refuses to start when that setting is empty or equal to
`Mcp:Http:RequiredScope` (ignoring case and padding): the first would make the tool permanently
unreachable, and the second would make every read caller an unmasker while still looking configured.

Example agent question: *"AX2-0001-0005 is dead on arrival and out of warranty — what happens
if the customer returns it, and how much would it cost?"* — `check_warranty_coverage` routes it to a
paid repair and `get_fee_quote` answers `$69.00` for the `AX-200-HS`.

## Tests

```bash
export RMA_TEST_CONNECTION='Host=localhost;Port=5432;Database=postgres;Username=rmauser;Password=rmapassword'
dotnet test
```

Tests that need a real server (`RmaNumberSequenceTests`, `WebWizardTests`) **skip** rather
than fail when `RMA_TEST_CONNECTION` is unset or PostgreSQL is unreachable, so `dotnet test`
with no environment still goes green. A gate does not: `scripts/verify-all.sh suite` and CI run the
same command against a service database and **fail the run when any test was skipped**, because a
suite that silently dropped its database tests answers a smaller question than the one it claims. The two live suites exist because concurrency semantics
(sequence allocation) and persistence (every wizard step reads what it wrote through a real
host) cannot be faked.

`WebWizardTests` boots the real web host against a throwaway database and walks the wizard
end to end, including the paid-repair path that lands on the payment step and bills the
per-product price.

`scripts/check-line-endings.sh` checks the tracked index for line-ending and script-mode rules:
scripts and corpus articles stay LF, no file has mixed endings, and every `scripts/*.sh` except the
sourced `*-lib.sh` libraries is executable. `scripts/verify-all.sh suite` runs it before the
container starts, and CI's `test-shard` job runs the same script; `LineEndingCheckTests` covers each
refusal in a throwaway repository and requires the script in both gates.

`scripts/verify-linux-checkout.sh` clones HEAD with Linux git defaults inside the SDK container and
runs the line-ending and mode check, `bash -n` on every command script, one command script, the
locked restore and the `-warnaserror` build. It is an optional check; `scripts/verify-all.sh` does
not run it.

`scripts/verify-all.sh suite` runs the suite as four test shards when Docker reports at least
4 CPUs and 4 GiB of memory, and as one shard otherwise. Set `RMA_GATE_SHARDS` to any positive
integer to override that; `1` runs serially. A run holds the host-wide lock
`/tmp/rma-verify-all.lock` while it runs, so a second run stops before it touches the first
run's containers. Set `RMA_VERIFY_ALL_LOCK` to use another lock folder: that run gets its own
container and network names with a hash suffix from the lock path.

If a gate run is killed, the next run clears a stale lock when its PID is gone. If the lock
reports a live process that is not a gate run, check it with `ps -fp <pid>`; remove
`/tmp/rma-verify-all.lock` by hand only when no gate run is active. Leftover shard containers
are named `rma-verify-all-pg-*`. List them with `docker ps -a --format '{{.Names}}'`,
remove them with `docker rm -f`, and remove a leftover network with
`docker network rm rma-verify-all`. Add the hash suffix from the run output when
`RMA_VERIFY_ALL_LOCK` was set.

CI runs the suite as four shards. `scripts/test-shard.sh` assigns each test class to one shard by
its measured cost in `scripts/test-shard-weights.tsv` (per-class times summed from the suite log
named in the file header), not by its count of test methods, so the slowest classes are spread
across shards.
`scripts/measure-test-classes.sh <suite-log>` regenerates the file from any suite log; it reads
`[N ms]`, `[N s]` and `[N m M s]` durations and refuses a format it does not know. A class with no
weight row is weighted by its test count, and `TestShardTests` requires a row for every test class
under `tests/` and checks the generator's parsing.

Two evaluations run as ordinary tests, because a number nobody re-measures is a claim about
last month. `eval/retrieval-golden.json` holds forty-eight questions with the articles that would
answer them, and `RetrievalGoldenSetTests` scores whatever `IKnowledgeRetriever` the host
registers against recorded recall@3, MRR and precision@3 floors. `eval/triage-golden.json`
holds twenty-four fault statements with the class each request should end in, and
`TriageGoldenSetTests` runs them through the registered pipeline — redaction, retrieval, the
scope guard, the bundled model, citation verification and the fail-closed fallback —
recording class agreement, recall@6, MRR, citation validity and precision, the human-review
rate and the prompt-injection pass rate. Both files are append-only history: a run adds an
entry rather than editing one, and every entry records the corpus hashes it was measured on.

## CI cost

Hosted-runner minutes are billed per account, so the pipeline is deliberately narrow. These
rules hold until someone changes the workflow on purpose:

- **Every push to `main`, every pull request, and manual runs.** Exempting `main` looked cheaper,
  but a merge is only pre-tested if the pull request actually ran, and this repository once had
  twenty commits reach origin without CI seeing them. `workflow_dispatch` is still there for a run
  on demand.
- **A documentation-only change starts the run and stops it.** Root-level markdown (`README.md`,
  `plan.md`, `progress.md`, the licence) and `docs/` count as documentation. Each job starts, asks
  `scripts/docs-only.sh` what the change touches, and skips the steps that do work when the answer is
  documentation: the seven required checks report green in seconds. This replaced a `paths-ignore`
  filter, which was cheaper but left a required check absent rather than green, so a docs-only push
  to `main` could only get in through an admin bypass. `knowledge-base/**/*.md` is deliberately not
  documentation: those files are data the retrieval tests read, so editing one can change what the
  suite sees.
- **A superseded pull-request run is cancelled**, so a fixup push does not also pay for the run
  it replaced. A `main` run is never cancelled: its run is the only evidence that commit has. Every
  job has a hard timeout so a hung test cannot bill indefinitely.
- **Five jobs, each with its own reason.** `build-and-test` does restore, build, the EF
  model/migration comparison, the suite, the skip guard and the dependency audit. `auth-flows` boots
  the committed realm and drives the token flows. `runtime-images` builds the three images, boots
  both corpus hosts, starts the production pack's three application services and resolves the pack
  with `docker compose config`. `image-scan` scans the four images for vulnerabilities and writes
  their SBOMs. `restore-drill` restores a dump into a database the binary can migrate and read. No
  matrix, no second operating system, no sixth job without a sentence in the pull request saying
  what the added minutes buy.

- **The images are read for vulnerabilities, and their SBOMs are published.** The NuGet audit reads
  the package graph and cannot see a base image's operating-system packages, the runtime, or
  anything a Dockerfile adds. `scripts/verify-image-scan.sh` builds the web, MCP, RAG and DbAdmin
  images, reads each one with Trivy (pinned by tag and digest) and fails on a HIGH or CRITICAL
  finding that has a published fix; an unfixed CVE in a base image fails nothing and stays in the
  CycloneDX SBOM, which `image-scan` uploads on every run, including a failed one. The scan reads a
  saved tar rather than the daemon's socket, so the script is the same command on a workstation.
- **The full history is scanned for credentials**, by `.github/workflows/secrets.yml` on every push and pull
  request with no path filter: `ci.yml` ignores `*.md`, and a key pasted into a document is still a key. The
  scanner is pinned by digest and run over every commit; `.gitleaks.toml` allows three published examples - the
  README line that names `OperatorAuth`'s settings, the base64 placeholder the example settings used to
  ship for `MCP_AUDIT_HASH_KEY`, and the synthetic trial-preflight values in `TrialPreflightTests.cs` - as
  regexes rather than path exclusions, so a real secret in any of them still fails.
- **The auth gate runs in its own compose project.** `scripts/verify-auth.sh` defaults to
  `COMPOSE_PROJECT_NAME=aienabledrma-auth-gate`, PostgreSQL directory `./data/pgdata-auth-gate` and
  ports 18080/15080/15432, so it never recreates or stops the development stack on 8080/5080/5432.
  `COMPOSE_PROJECT_NAME`, `POSTGRES_DATA_DIR`, `KEYCLOAK_PORT`, `MCP_HTTP_PORT` and `POSTGRES_PORT`
  still override the defaults for a stack of your own.
- **Local first.** `dotnet test` runs the whole suite against a local PostgreSQL in about four
  minutes; CI is a gate for what already passed locally, not the first place a change runs.

## Scheduled workflows and alerts

A red scheduled run is silent until a person opens the Actions tab, and a schedule that stops
running is silent even then. `.github/workflows/nightly-alert.yml` closes both gaps with the
repository token:

- After a scheduled run of a watched workflow fails, times out or is cancelled, it opens or updates
  one issue for that workflow. A later success closes the issue. It watches `mutation`,
  `mutation-trials-scheduled`, `browser-test-scheduled`, `dependency-audit-scheduled`,
  `hybrid-scale-scheduled`, `restore-drill-scheduled`, `local-rehearsals-scheduled` and `codeql`.
- A daily 07:17 UTC watchdog checks that each scheduled workflow on the watch list, `nightly-alert.yml`
  included, has a recent successful scheduled run. It also checks the TLS certificates of
  `RMA_WEB_HOST` and `RMA_MCP_HOST` when those repository variables are set, and the local drill
  pass record in `progress.md`.
- The watchdog watches itself. `nightly-alert.yml` is on its own check list, and a failed watchdog
  run reports itself from a step in the same workflow. It does not use `workflow_run` for itself,
  because that would start another run after each failure and could loop. A successful watchdog run
  clears both its failed-run issue and its own missing-run issue.
- **Optional webhook.** Set the repository secret `RMA_ALERT_WEBHOOK_URL` to the same Alertmanager
  webhook receiver the host alerts use. Opening a new issue then also posts one Alertmanager-shaped
  payload (alertname `RmaNightlyAlert`, status `firing`), and closing an open issue posts a
  `resolved` one; a comment on an already open issue does not notify again. A URL that is not a real
  https URL, or a failed post, is printed as a warning and does not stop the issue from being
  managed. Without the secret the workflow still uses only the repository token.

## Dependency updates

Three things here are pinned by hand and drift if nobody watches them: every action runs from a
commit sha, every package version lives in `Directory.Packages.props`, and each Dockerfile pins its
base image by digest. `.github/dependabot.yml` opens a pull request for all three once a week — the
action's sha and its version comment together, the package version in the central props file, and
the digest in each Dockerfile.

- Each pull request is judged by the same gate as any other change: `ci.yml` runs on every pull
  request and ignores only `*.md` and `docs/**`, so restore, build, the model and migration check,
  the suite, the skip guard, the vulnerability audit, the two image jobs and the restore drill all
  run. Nothing is merged automatically.
- Nothing here needs a secret: the checks read the repository and start local containers.
- **A package pull request can need one more commit.** Dependabot does not always refresh a lock
  file for a project that only references the changed one (`dependabot-core#13950`), and restore
  runs `--locked-mode`, so that project fails with `NU1004`. The fix is one command on the pull
  request's branch, then commit what it changed:

```bash
dotnet restore AIEnabledRma.slnx --force-evaluate
git status --short -- '**/packages.lock.json'
```

- Dependabot's **security alerts and security updates** are a repository setting (Settings →
  Code security), not a file. Turning them on is what makes an advisory open a pull request
  between the weekly runs.
- **Docker base images** are updated by Dependabot for the four Dockerfile directories. The image
  scan still decides whether a new digest passes.
- **Code scanning:** `.github/workflows/codeql.yml` runs GitHub CodeQL on pull requests, on `main`
  and weekly for C# and the browser scripts. It is advisory and not one of the required checks.
## Containers

Build and run the three shipped Dockerfiles:

```bash
docker build -f src/AIEnabledRma.Web/Dockerfile -t aienabledrma-web .
docker build -f src/AIEnabledRma.Mcp/Dockerfile -t aienabledrma-mcp .
docker build -f src/AIEnabledRma.Rag/Dockerfile -t aienabledrma-rag .
docker run -p 8080:8080 -e ConnectionStrings__Rma="$ConnectionStrings__Rma" aienabledrma-web
```

To push images to a registry, use `scripts/push-images.sh` (see owner check 6 in
`docs/operations.md`). With `RMA_SIGN_IMAGES=1` and `COSIGN_KEY_FILE` set, the script signs each
pushed image by digest with cosign. A release tag `v*` runs
`.github/workflows/release-evidence.yml`. It checks out the tagged commit, builds and scans the
four images, writes `artifacts/release-manifest.json` (tag, commit, workflow provenance, each
image ID and revision label, and each SBOM SHA-256), and attaches the manifest and the four
CycloneDX SBOMs to the GitHub Release for that tag. The workflow signs the manifest and SBOMs as
build provenance with GitHub artifact attestations, using its own OIDC identity and no repository
secret; check one with `gh attestation verify <file> --repo <owner/name>`, and the workflow runs
that check itself for every attached file. Then it downloads the attached assets and runs
`scripts/release-manifest.sh --verify <tag>`, which checks the tag, the commit, the four images
(local reference, sha256 ID and revision), every SBOM hash and the provenance block: builder,
repository, event and ref, plus a numeric run id and attempt, the tag ref and a run URL for a
GitHub Actions manifest. A manual run with the
`dry_run` input does the build, attestation and checks on disk without touching a release. To do
the same on a host:
`KEEP_IMAGES=1 scripts/verify-image-scan.sh`, `scripts/release-manifest.sh <tag>`, then
`scripts/release-manifest.sh --verify <tag>`. Create a signed tag with
`scripts/sign-release-tag.sh <tag>`, which uses the operator's own git signing key. Set the
repository variable `REQUIRE_SIGNED_RELEASE_TAG=true` to make the workflow refuse a tag without a
valid signature; it is off by default.

## Configuration

Bind via `IConfiguration`, i.e. `appsettings.json` or environment overrides
(`RmaPolicy__...`). The important tree:

```
RmaPolicy:
  ReturnWindowDays            # 730
  GracePeriodDays             # 30
  DefaultRepairFee            # fallback price when a product has no table entry (99.00)
  RepairPrices:               # per-product price table — the source of truth for
    - Sku: AX-200-HS         #   both the wizard's bill and the MCP fee-quote tool
      ProductName: AX-200 Handheld Terminal
      RepairFee: 69.00
    ...
  Tiers:                     # coverage + turnaround; fees live in RepairPrices, not tiers
    - Name: standard
      IsCovered: true
    - Name: no-service       # kept as the example of an uncovered tier → paid repair
      IsCovered: false
  ExcludedCauses:            # matched on problem text (e.g. liquid damage) → refused
  FraudIndicatorSerialPrefixes:
  HumanReviewOnlyRegions:
  AiIsAdvisoryOnly: true     # when false, low AI confidence can relax only the fallback
  HumanReviewConfidenceThreshold: 0.45
  FallbackEligibility: RequiresHumanReview

Ai:
  Provider:                  # example-local | openai-compatible; Production refuses example-local
  BaseUrl:                   # absolute URL, required + validated for openai-compatible
  ApiKey:                    # optional for local runtimes; never commit a real key
  ProviderGuard:
    MaxCallsPerDay: 2000     # per UTC day; 0 disables the daily cap
    FailureThreshold: 5      # consecutive provider failures open the breaker
    CooldownSeconds: 60      # paused time before one probe call is allowed

Privacy:
  NamePass:
    Enabled: false           # the model half of the name pass; one extra completion per triage

Payments:
  Fake:
    AllowInProduction: false # the accept-everything gateway exists for Development only

Wizard:
  CapabilityExpiryDays: 30   # an unconfirmed request id stops working after this

Rag:
  Admin:
    ApiKey: ""               # required outside Development; the host refuses to start without it
  KnowledgeBase:
    MaxFileBytes: 262144     # an article is prose, not a dataset
    MaxArticles: 2000
    MaxFrontMatterCharacters: 4096
    RequireReview: false     # always on in Production, whatever this says
    ReviewIntervalDays: 365  # fallback when an article has no next_review
    OverdueGraceDays: 30     # grace after next_review before startup refusal
    RefuseStartupWhenOverdue: false  # refuse non-Development startup past the grace period
    Reminders:
      Enabled: false         # send review reminders to article owners through the outbox
      LeadDays: 14           # remind this many days before next_review
      PollHours: 6
      BatchLimit: 100
      OwnerEmails: {}        # owner name -> email address, e.g. {docs-team: docs@example.com}
```

Both hosts use the same header, `X-Rag-Admin-Key`, with different values: `RMA_OPERATIONS_KEY` on
the Web host (bound there as `Rag:Admin:ApiKey`) guards `/metrics` and the detailed `/health`, while
`RAG_ADMIN_KEY` on the RAG host guards `/diagnostics`, `/retrieve` and `/rag/reload`. The Web host
refuses to start outside Development when its key is empty, because without a key those endpoints
admit any loopback caller — and behind a reverse proxy on the same machine every caller is loopback,
so a keyless Production would publish the corpus size, the load errors and the model name to whoever
can reach the proxy. In Development an empty key admits loopback only, which is why the value is
blank here and why a deployment sets it from its secret store rather than this file.

`Ai:ProviderGuard` wraps the configured model. Once `MaxCallsPerDay` calls have been attempted in a
UTC day, or `FailureThreshold` consecutive provider failures open the breaker for
`CooldownSeconds`, triage does not call the provider and uses the fail-closed fallback. Both cases
are counted in `rma_chat_refusals_total` with the label `reason` (`daily-cap` or `circuit-open`).
The count is in memory per process, so a restart resets it. Set the values with environment
overrides such as `Ai__ProviderGuard__MaxCallsPerDay`.

## Knowledge store (vector search)

By default the assistant retrieves from an in-memory BM25-style index of the reviewed articles. For hybrid
retrieval (PostgreSQL full-text + pgvector cosine, fused by reciprocal rank) publish the knowledge base to
the database and switch it on:

```powershell
dotnet run --project tools\DbAdmin -- kb-ingest            # chunk, embed, publish (idempotent)
$env:Rag__VectorStore__Enabled = 'true'
dotnet run --project src\AIEnabledRma.Web
```

- **Schema:** `kb_documents`, `kb_chunks` (HNSW index on `embedding`, GIN on a generated `tsvector`) and
  `kb_meta`, created by `kb-ingest` itself rather than the EF migrations, so the application schema still runs
  on a PostgreSQL without the extension. The compose file uses `pgvector/pgvector:pg16`.
- **Chunking:** markdown-aware; split on headings with the title and heading path as each chunk's prefix,
  packed towards 350 and at most 500 estimated tokens, short overlap inside long sections, lists and code
  blocks never split (`Rag:Chunking`).
- **Embeddings:** a configuration choice (`Embeddings` section), see "Choosing the embedding model" below.
  The store records the model and dimension on every chunk and in `kb_meta`, and refuses to mix: ingesting
  or querying with a different model fails until `kb-ingest --rebuild` re-embeds everything (retrieval falls
  back to the in-memory index meanwhile).
- **Publishing:** each run writes a new generation and activates it only when every chunk has a vector;
  unchanged content is a no-op, unchanged chunks reuse their stored vectors, and a failed embedding leaves the
  previous generation in service (exit code 2) for a retry.
- **Similarity floor:** a document only the store found is dropped when its best chunk is below
  `Rag:VectorStore:SimilarityFloor` (0.30). The lexical index is never subject to it. The default was
  measured on the 1,200-article scale corpus: 0.359 was the lowest best-chunk score for a question the
  corpus answers, 0.186 the highest for one it does not. Measure it again for the embedding model a
  deployment runs; the value is a starting point, not a constant.
- **Scope:** the product-scope rule of the lexical index is applied in SQL before ranking. If the store is
  unreachable, retrieval falls back to the in-memory index.
- **Ranking:** the in-memory synonym-expanding lexical retriever stays the authority for articles (it is the
  measured baseline on `eval/retrieval-golden.json`); the store adds what it cannot see, chiefly redacted CRM
  cases, plus chunk-level snippets. With the hashing embedder both score recall@3 0.925 on the golden set.

### Choosing the embedding model

The default is a **local Ollama model**, so article and case text never leave the company:

```powershell
ollama pull nomic-embed-text      # once; or: ollama pull bge-m3
```

On a machine that uses the development compose file, the same server runs in a container behind the
`ollama` profile instead of on the host. `docker compose up` still starts only the database and the
identity provider; the profile publishes the server on `http://localhost:11434`, which is where the
default `Embeddings:BaseUrl` already points:

```bash
docker compose --profile ollama up -d ollama
docker compose exec ollama ollama pull nomic-embed-text   # once per volume
```

When hybrid retrieval is on (`Rag:VectorStore:Enabled=true`) and that server does not answer, each
query logs a warning naming the model and saying retrieval fell back to the lexical index — the answer
is lexical-only until the server answers, rather than failing or pretending the store was consulted.

| Setting | Ollama (default) | Hosted / OpenAI-compatible | Offline tests |
| --- | --- | --- | --- |
| `Embeddings:Provider` | `ollama` | `openai-compatible` | `hashing` |
| `Embeddings:BaseUrl` | `http://localhost:11434` | e.g. `https://embeddings.example.com/v1` | (none) |
| `Embeddings:Model` | `nomic-embed-text` or `bge-m3` | e.g. `text-embedding-3-small` | (none) |
| `Embeddings:Dimensions` | `768` (nomic) or `1024` (bge-m3) | the model's size, e.g. `1536` | e.g. `384` |
| `Embeddings:ApiKey` | (none) | from the environment only | (none) |

Switching is a configuration change plus a re-embed:

```powershell
$env:Embeddings__Provider = 'ollama'; $env:Embeddings__Model = 'bge-m3'; $env:Embeddings__Dimensions = '1024'
dotnet run --project tools\DbAdmin -- kb-ingest --rebuild
```

Use the same `Embeddings` settings for `DbAdmin` and the web host: a host whose model differs from the store's is
refused (vectors from different models are never compared). Vectors of the wrong size are refused at ingest.
In Production a hosted endpoint must be `https`; Ollama is expected on the internal network
(`docker-compose.prod.yml` runs it as the `ollama` service). CI and the unit tests use `hashing`.

## Resolved CRM cases as knowledge

`DbAdmin kb-cases` turns resolved support cases into troubleshooting knowledge with the customer removed:

```powershell
dotnet run --project tools\DbAdmin -- kb-cases --file cases.json --report report.json          # dry run
dotnet run --project tools\DbAdmin -- kb-cases --file cases.json --publish --approve <key1,key2> --reviewed-by "J. Reviewer"
```

- The case model (`SupportCase`) has no customer, account, contact, owner or order field; a source drops them
  when it maps the CRM record. `DataverseCaseSource` requests only troubleshooting columns of resolved
  incidents (`$select`), incrementally on `modifiedon`; wiring it to a tenant waits on decision D1.
- Only resolved cases with a resolution are used. E-mail header lines, quoted replies and signature blocks
  are removed; names from greetings, sign-offs and labels ("Agent: ...") are redacted throughout the case,
  together with everything the PII redactor recognises.
- **Fails closed:** a verification pass looks for anything identifying that survived (an `@`, a long digit run,
  a case/order reference, a recognisable identifier). Such a case is quarantined, not indexed.
- The default is a dry run whose report holds counts per kind per case and the quarantine list, never values.
  Publishing needs `--reviewed-by` and `--approve <key1,key2>`: a person reviews the dry-run report and
  names the opaque case keys they approve. Only approved prepared cases are indexed; the rest stay out
  and the watermark waits so they are read again on the next run.
- Cases are stored as symptom / diagnosis / resolution chunks (`kind = crm_case`), scoped to their product,
  keyed by an opaque hash, and cited as "Resolved case (product, month)", never by case number.
- The leak test (`CaseLeakLiveTests`) ingests a synthetic corpus with planted personal data end to end and checks
  that none of it reaches the store, the logs, the report or retrieval results.

## Operator back office

`/Operator` is the authenticated back office:

- **Human review queue** (`review_items`): starts the policy sent to a person (these create no return, so before
  this they were shown to the customer and lost), triage that fell back or came back below the confidence
  threshold, and failed payment authorisations. Operators resolve each item with a note, or select several
  items and resolve them together; every action writes its own audit row. The queue can be searched by RMA
  number or customer email, and a payment-difference report shows each open mismatch with its age.
- **Returns in progress:** mark received, record the inspection and capture the authorised repair fee, or void
  the authorisation and cancel. Capture is refused before the item is received.
- **Knowledge base review:** articles refused at load, a filter by owner and review state with per-owner
  overdue counts, and (Development only) unreviewed articles with the content hash to stamp. The dashboard
  also shows the top knowledge gaps from recent refused questions and the latest retrieval and triage
  evaluation measurements. **CRM ingestion:** the last `kb-cases` report (counts and opaque keys only).
- Every action, refused or not, is written to `operator_actions` with the operator's name.

Sign-in is OpenID Connect (`OperatorAuth:Authority`, `ClientId`, `ClientSecret` from the environment) and the
token must carry the `rma:operator` role or scope. The committed development realm
(`infra/keycloak/realm-aienabledrma.json`) carries the confidential `rma-operator` client, the `rma:operator`
realm role and a mapper that flattens the user's realm roles into the flat `roles` claim this policy reads;
`scripts/verify-auth.sh` mints a token for `operator-demo` and asserts the claim, and that a user without the
role does not get it. For local development only, set
`OperatorAuth:DevSignIn=true` in `appsettings.Development.json` for a one-click `dev-operator` sign-in; the app
refuses to start with it in any other environment. In Production the host also refuses to start when
`OperatorAuth:Authority` and `ClientId` are missing: the dev sign-in is unavailable there, so `/Operator` would
otherwise be a sign-in page that can never complete.

## Why the AI is advisory

A return touches a customer's money, a company's stock, and a warranty obligation. A model
that can approve a return is a model that can be talked into approving a return:

- `RmaPolicyEvaluator` is the only thing that decides eligibility, tier, and money. It is
  ordinary, testable C# with no model in the call path.
- The model contributes a troubleshooting verdict and a step list, stored on the line as
  advisory text.
- A model timeout, malformed output, empty retrieval, or low confidence all fall back to
  `RequiresHumanReview`. There is no path where a model failure becomes an approval.
- `ScopeGuard` refuses questions outside the vocabulary its own corpus declares rather than
  guessing: the topic words are derived from the knowledge base's categories and keywords, not
  maintained as a second list that drifts from it.
- When triage resolves the fault by troubleshooting, the RMA is **cancelled**, not approved.

## What the model is allowed to see

Customer text is redacted before it leaves the process (`AIEnabledRma.Privacy`), because an
MCP-free, vendor-free architecture still ends at somebody else's server:

- Email, phone numbers, Luhn-valid card numbers, postal addresses, dashed identifiers such as
tax ids, and serial- or order-looking tokens are replaced with placeholders — `[EMAIL_1]`,
`[ADDRESS_1]` — numbered in order of first appearance, so the same value keeps the same
placeholder for the length of a conversation and the model can still follow "the one above".
- The name on the return is redacted too, from the record rather than from a guess: a pattern
cannot tell a person's name from any other capitalised pair.
- The device serial, SKU and product stay, because the policy question is about a specific
item and a redacted serial would make the answer useless. The caller states which values are
protected rather than leaving it to the detector to guess.
- The reply is scanned before it is shown or stored. One that repeats an identifier is
replaced by the fail-closed result and the case goes to a human.
- Logs carry counts by kind (`email=1`), never the values. A log line that names the email is
the leak this exists to stop, and logs travel further than prompts.

This is pattern-based, with no NER model: it catches the identifiers the system knows the shape
of, which is the set that appears in fault statements. It is not a guarantee about free text
nobody has seen yet.

A name with no cue in front of it is the gap that leaves: measured on 2026-12-06, **0 of 6** such
cases were masked (a bare name, a two-word name, Cyrillic, Han, an honourific outside the list, a
name beside a role word). `Privacy:NamePass:Enabled` adds the model half — the configured chat model
reads the text *after* the patterns have run and proposes names, which the same session masks under
the same placeholders — and the same six cases measured **6 of 6 masked** with
`qwen2.5:1.5b-instruct` behind it. The switch is off by default: it spends one more completion per
triage and needs a chat model installed, which the production pack does not have until a deployment
pulls one. The model is `qwen2.5:1.5b-instruct` because it tied the only other 1B model tested at 6 of 6
while being the smaller download, where a 0.5B model masked 4 of 6 and missed both non-Latin names. The
pass runs at the pipeline seam: `Redact` itself stays synchronous and model-free, so a caller that redacts
text without a model — the ingestion path, the detector's own probe — never starts paying for one. Where it
does not help, it stays out of the way: seven in-scope statements with no person in them (a platform name, the
product and its serial, a fault code, a weekday, an order number, a place) came through with no extra
placeholder, which is the measurement that found and removed a masked fault code.

**Decision (2027-01-02): keep the model half off by default.** The measured benefit is 6 of 6
cue-less names masked with `qwen2.5:1.5b-instruct`, and the measured false-mask result is zero on
seven statements with no person in them. Each triage spends one more model completion, and the
production pack carries no chat model, so a deployment must pull a 986 MB model to use it. A
deployment that has that model and accepts the cost turns `Privacy:NamePass:Enabled` on; the
switch stays opt-in until a deployment makes that choice.

## What the corpus is allowed to add

The knowledge base is hand-written and code-reviewed, but it is still text going into a
prompt, so the loader treats it as untrusted input with a known shape:

- **Refused and reported**, never silently dropped: files over `MaxFileBytes`, front matter
  over `MaxFrontMatterCharacters`, more than `MaxArticles` articles, non-UTF-8 bytes, symlinks
  and paths that resolve outside the corpus root.
- **Provenance**: each article carries `owner`, `reviewed_by`, `reviewed_at`, `next_review` and a
  SHA-256 content hash, so "the article is what was reviewed and who keeps it current" is
  checkable. Production refuses any article without it.
- **Sanitised before indexing**: HTML tags and comments, markdown and bare link targets, and
  lines that address the model (`ignore previous instructions`, role markers, prompt-reveal
  requests) are removed or neutralised. This covers the **title**, which is rendered into the
  prompt as a heading, as well as the body: an instruction hidden in a title is neutralised the
  same way, and an article whose title is nothing but an instruction is refused. A keyword that
  had to be neutralised is dropped rather than indexed. Every removal is counted on the article
  and logged as a count, never as the text.
- **Delimited in the prompt**: the pipeline wraps each hit in `<article>` and
  `<article_body>`, and the system prompt declares both blocks data rather than instructions.

## Paid repairs

An out-of-warranty unit is neither refused nor treated as free: it is offered as a **paid
repair** with its own wizard step. In-warranty units (including the grace period) are replaced
or repaired free. Refusal happens only outside the return window, on an excluded cause, or
for an unknown device.

- The charge comes from a per-product price table (`RmaPolicy:RepairPrices`), matched by SKU then
  product name, falling back to `DefaultRepairFee`. Prices are per product, not per tier: two
  units on one request each contribute their own price, summed once per request.
- The table is the single source of truth for the wizard and the MCP `get_fee_quote` tool, so
  an agent's quote and the wizard's charge can never disagree.
- The fee is stored on the request as its deposit amount. The payment step authorises it with
  manual-capture semantics ("authorised now; captured once the item is received and
  inspected"), matching the bundled gateway's behaviour.

## Mixed batches

A customer routinely returns a broken unit together with something we cannot accept. The
workflow keeps the eligible lines, drops the rest, and returns `StepOutcome.PartiallyCreated`
— deliberately distinct from a complete `Continue`, so a caller that ignores the detail list
cannot mistake a partial return for a complete one.

Exclusions are **persisted** in `rma_exclusions` (one row per dropped item, reason and
eligibility stored as enum names), not kept in the session. The triage page rebuilds its
warning from the database, so a refresh or a new browser session cannot silently drop the
notice that part of the submission was refused.

## Security model of the wizard

Route-id steps (`/RmaWizard/Triage/{id}` and later) are intentionally **not** guarded by a
session or a customer-ownership check. The product decision is that the GUID is the
capability: a 122-bit unguessable token plays the role a session would play, so a bookmarked
step works across browsers, and a shareable link lets a second device finish a return.
Accepted trade-off: anyone holding a request URL can drive that return until it is confirmed.

Because the wizard is anonymous, it never shows another customer's details in full:

- An email or phone lookup always answers with the same account chooser, whether it matched
  one account, several, or none. Attaching on an exact hit and showing a chooser only for a
  near miss made the redirect itself the answer to "is this address on file?". Candidates
  are **masked** (`Jane S.`, `j•••@e•••.com`, `••• 77`), the exact match is offered first,
  and only an account from that server-issued list can be picked — or the visitor continues
  without one.
- An unconfirmed request expires after `Wizard:CapabilityExpiryDays` (30 by default) and
  every step then answers **410 Gone**. The GUID is the capability, so the link has to stop
  working eventually.
- Every response carries `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`,
  `X-Frame-Options: DENY` and a CSP that allows nothing but the site's own CSS and JS, with
  `frame-ancestors 'none'`. A clickjacked confirm button is a confirmed return.
- Stored addresses are shown masked (label plus `•••, 62••• US`) on the shipping and
  confirmation steps.
- The payment currency comes from the price table (`RmaPolicy:RepairPrices`), never from
  the browser.
Revisit before the wizard gains authenticated pages, an operator portal, or multiple users
per return.

## RMA numbering

References look like `RMA-2026-00042` but come from a **single global PostgreSQL sequence**
(`CACHE 1`, year is display-only). The obvious `MAX(rma_number) + 1` is wrong under
concurrency: two requests read the same maximum and one collides. `RmaNumberSequence` handles
allocation, migration of an existing database, and post-seed realignment so seeded demo rows
and the sequence can never disagree.

## Payments (Stripe)

`Payments:Provider=stripe` switches to `StripePaymentGateway` (PaymentIntents over the REST API):

- repair fees are authorised with `capture_method=manual` and captured by an operator after inspection
  (`/Operator`), or voided; immediate charges use automatic capture;
- every call carries an idempotency key derived from the RMA and the operation, so a retry never charges twice;
- a payment that needs 3-D Secure is cancelled and sent to human review (the card form collects a PaymentMethod; it does not run 3-D Secure confirmation);
- `/payments/stripe/webhook` verifies the `Stripe-Signature` HMAC with a five-minute replay window and files
  failed or cancelled intents as review items;
- `Payments:Stripe:SecretKey` and `WebhookSecret` come from the environment. Outside Production only test-mode
  keys (`sk_test_...`) are accepted.

When `Payments:Provider=stripe` and `Payments:Stripe:PublishableKey` is set, the payment page renders the Stripe
Elements card form (`wwwroot/js/payment-elements.js`). The Content-Security-Policy allows `js.stripe.com`,
`hooks.stripe.com` and `api.stripe.com`, and the form posts the resulting PaymentMethod id in the existing
hidden `PaymentMethodToken` field. Without a publishable key the page keeps the PaymentMethod id text field
(for Stripe test mode, `pm_card_visa`). `BrowserChatTests` proves the form without a Stripe account: it serves
a local `js.stripe.com` stub and points `Payments:Stripe:BaseUrl` at a local PaymentIntents stub. The live
Stripe test-mode run still needs the owner's account, keys and webhook registration (decision D5).

## Payments (development)

The bundled gateway (`FakePaymentGateway`) holds authorisations in memory, honours the
immediate-versus-manual-capture split, and **accepts every positive amount** — the point is to
exercise the payment plumbing, not simulate who gets approved. It is registered only in
Development: outside Development the host refuses to start unless
`Payments:Fake:AllowInProduction` is explicitly set to `true`. Replace the `IPaymentGateway`
registration with a real provider before taking money.

## Health

`GET /health` answers `{"status":"ok"}` to anyone, which is what the container and edge probes
read. With the operator key in `X-Rag-Admin-Key` it also reports the loaded knowledge base
(including per-file load errors), the configured AI provider, and the reconciliation sweep status.
It does **not** check the database; read `/health/ready` for that. Do not wire `/health/ready` into
a liveness probe: a host that lost its database is still running.

## Metrics

`GET /metrics` answers with the five instruments an operator needs without reading the log: what
triage decided, whether retrieval answered from the vector store or fell back to the lexical
index, which payments did not complete, how long the model call took, and how many provider tokens
it used. The body is the Prometheus text format, so a scraper reads it as it is.

```bash
curl -H "X-Rag-Admin-Key: $RMA_OPERATIONS_KEY" https://returns.example.com/metrics
```

- The gate is the Web host's operator key, `RMA_OPERATIONS_KEY` (bound as `Rag:Admin:ApiKey`):
  the header is compared in fixed time, loopback is admitted when no key is configured, and a
  refusal is a 404 rather than a body that confirms the path exists.
- `rma_triage_outcomes_total{outcome=...,reason=...}` counts each triage by the class the
  workflow acts on — `refused`, `failed`, `review`, `guided` or `resolved` — with the failure
  reason beside it (`model-call-failed`, `schema-validation-failed`, `pii-in-output`).
- `rma_retrieval_fallbacks_total{reason=...}` counts a query the vector store could not answer and
  the lexical index did: `embedding`, `model-mismatch` or `store`.
- `rma_payments_failures_total{stage=...}` counts a payment attempt that did not complete, by the
  stage that refused it: `authorize`, `declined`, `capture`, `void`, `lookup` or `webhook`.
- `rma_chat_duration_seconds` is a histogram of the model call wait, by result
  (`result="ok"` or `result="failed"`), and `rma_chat_tokens_total` counts the tokens the
  provider reported using.
- Every series is present from startup with a value of 0, so a dashboard can tell "zero" from
  "missing". The counters live in the process, so they reset with the host — what a rate query
  over a counter expects.

The counters are `System.Diagnostics.Metrics` instruments in `AIEnabledRma.Domain`
(`RmaMetrics`), written where each decision is made, and `MetricsSnapshot` turns them into the
text document. No exporter package is added: a deployment that grows a collector replaces that
one listener and keeps the instruments.
## Production

`docker-compose.prod.yml` runs the web host, the MCP server (HTTP) and the RAG host behind Caddy
(`deploy/Caddyfile`, automatic TLS); PostgreSQL with pgvector is not published. Copy
`deploy/prod.env.example` to `prod.env` (ignored by git) and fill it in; compose refuses to start while any
required value is missing.

The operations runbook is [`docs/operations.md`](docs/operations.md): deploy, rollback, restore,
certificate renewal and key rotation, with the command and the check for each. The checks that
wait on owner accounts or values are listed in [Owner handover](docs/operations.md#owner-handover),
with a copyable [owner request](docs/owner-request.md) and a [launch checklist](docs/operations.md#launch-checklist)
that links every proof to its command.
`scripts/owner-checklist.sh` reports every missing value and one command per check, and its
`--only <n>` option reports one check at a time and prints a ready `progress.md` entry when the
check has its values set. `scripts/close-owner-check.sh <n> --proof "<what the proof printed>"`
appends that entry and checks that `scripts/handover-status.sh` sees it; `--dry-run` prints the entry and changes nothing. `scripts/handover-status.sh`
summarizes each check's value state and closed record and the latest recorded local drill pass;
`--fast` checks value shapes only (no corpus review or Dataverse validator), `--closed-only` prints
only the closed records, `--next` prints the first open check and its command, `--format json` prints the same data as one JSON object (it needs `perl`), `--today` pins the
day used for the pass age check, and `--strict` exits 1 while a check is open, a drill has no pass
or a pass is older than 30 days. `scripts/handover-report.sh` prints the closed and open checks and
the local drills, its `--since <YYYY-MM-DD>` option shows only the checks closed on or after that day (a closure with no valid heading date stays shown), and its `--record` option appends the final record when handover is ready; `--since` cannot be used with `--record`.
`scripts/second-host-preflight.sh prod.env` checks the pull values and
registry override for check 6. Local proofs that need no owner account are in the runbook, and
`scripts/local-owner-drill.sh` runs them together: the corpus-signing, local-registry, fake
Dataverse and fake Stripe API drills, plus a local alert-route proof. `scripts/record-drill-pass.sh`
appends the ready entry from a saved drill log, including the block the weekly workflow prints. A weekly scheduled workflow
also runs the local drills and writes the ready `progress.md` entry into its run summary for a
person to paste.

- Every image names the commit it was built from, in its label and in the web, mcp and rag hosts' startup log lines.
  Compose cannot run git, so the deploy command is `scripts/prod-up.sh`: it resolves the checkout's
  commit, refuses when git cannot name one rather than labelling the images `unknown`, and runs
  `up -d --build` against `prod.env` (`PROD_ENV_FILE` overrides the file; any compose subcommand can be
  passed instead of the default). A bare `docker compose ... up -d --build` still works and writes
  `unknown`, which is the state the script removes from the documented path;
  `scripts/verify-images.sh` builds the pack with the same value and asserts both places it lands.
- Every deploy can be named and undone: `scripts/prod-release.sh` runs `scripts/prod-up.sh` and
  then records the commit and the image id of `web`, `mcp` and `rag` in `deploy/releases.log`
  (ignored by git, one line per release), reading the commit from the image label so the record
  names what runs rather than what the checkout says. It refuses a pack that is not running, an
  image with no commit, or a pack of two commits, and writes nothing. `scripts/prod-rollback.sh`
  re-tags the release before the running one and starts the pack with `up -d --no-build`, so a
  rollback is a restart and cannot fail on a feed, a lock file or a commit that no longer builds;
  it refuses with exit 3, and changes nothing, when there is no previous release, when that line
  does not name all three services, or when one of its images is no longer on the host.
- Base images are pinned by digest. All three images copy their lock files and restore with `--locked-mode`, so
  a dependency change that was not committed fails the image build instead of being resolved from the feed.
- App containers run as non-root with a read-only root filesystem, `no-new-privileges` and no capabilities.
- Caddy routes web traffic only while `/health/ready` (database reachable) answers.
- Database backups leave the host: `scripts/backup.sh` dumps through the pack's PostgreSQL image and
  copies the file to an rclone destination (`BACKUP_REMOTE`), pruning both sides to
  `BACKUP_KEEP_DAYS`; `deploy/rma-backup.timer` runs it nightly at 01:20.
- `scripts/verify-images.sh` starts this file's web service from `deploy/prod.env.example` (under its own
  project name, then removes it), so a value the example forgot, or a service the current host refuses, fails
  the gate instead of a deployment.
- `scripts/trial-preflight.sh prod.env` checks a trial env before a slow build: required values, placeholders,
  real distinct hostnames, a real mailbox, the alert receiver, DNS and the compose resolve. It also
  refuses an env file that is tracked by git or accessible to other users.
  `scripts/verify-proxy.sh` runs the committed `deploy/Caddyfile` with Caddy's internal CA and two local
  upstreams to prove both HTTPS front doors without public DNS or ACME.
- In Production every host refuses a development database password, an empty password, or a placeholder
  from `deploy/prod.env.example` (`ProductionConfiguration`, `ProductionSecrets`). The tool server applies that
  rule from the services its stdio and HTTP transports share, and the RAG host applies the database half
  whenever a database is configured, so a lexical-only RAG host still starts. The same rule refuses the
  example env file's placeholder operator secret and Stripe keys, and every host refuses the bundled
  `example-local` model: `AI_PROVIDER` is required by the compose file with no default. The web host
  additionally refuses plain-`http` model or embedding endpoints, on top of its own rules for the fake
  gateway, the operator key and the corpus manifest.

For a demo on another day, `Demo:Today` (Development only, `yyyy-MM-dd`) runs the wizard on a fixed date.

## License

This project is free software, released under the **GNU General Public License v3.0**. You may redistribute and/or modify it under those terms; see [LICENSE.md](LICENSE.md) for the full text.
