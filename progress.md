# AIEnabledRMA — progress against plan.md

Monitor for [plan.md](plan.md). One row per workstream; the log below records what landed and what proved it.

## Index

- [How the evidence was produced](#how-the-evidence-was-produced)
- [Status](#status)
- [Log](#log) — oldest entries first. Newest entries:
  - [2027-01-02 full gate pass on fix/mutation-survivors](#2027-01-02-full-gate-pass-on-fixmutation-survivors)
  - [2027-01-02 follow-ups after the full gate](#2027-01-02-follow-ups-after-the-full-gate)
  - [2027-01-01 full gate on fix/mutation-survivors](#2027-01-01-full-gate-on-fixmutation-survivors)
  - [2026-12-31 mutation budgets: domain-policy and domain-webhooks](#2026-12-31-mutation-budgets-domain-policy-and-domain-webhooks)
- Gate logs under `artifacts/` have a cleanup rule: `scripts/prune-artifacts.sh` lists old logs, and
  `--delete` removes them. It keeps the newest 10 and every log named in this file.

## How the evidence was produced

Every number below comes from the gate scripts, not from a hand-run `dotnet test`. They are the same
commands CI runs, each with the database or containers it needs started as part of the step:

```bash
./scripts/verify-all.sh suite    # restore --locked-mode, build -warnaserror, EF model check, the suite
                                 # against a throwaway pgvector PostgreSQL, skip guard, audit
./scripts/verify-all.sh auth     # realm import, client-credentials and PKCE flows, refusals
./scripts/verify-all.sh images   # the three runtime images, both corpus boots, the production web boot
```

`suite` runs in the SDK container pinned by `global.json` and talks to a PostgreSQL on its own Docker
network; the working tree is copied in without `bin/`, `obj/` or `data/`, so a Windows artefact cannot
shadow the Linux build. `images` builds the Web, MCP and RAG images, checks the commit label and the
corpus content of each, boots both hosts that read the corpus in Production, and starts the production
compose web, mcp and rag services from `deploy/prod.env.example` (with synthetic non-placeholder secrets,
because the hosts now refuse the example's placeholders). `auth` runs from a scratch compose project on its
own ports.

CI runs the same three gates as separate jobs (`build-and-test`, `auth-flows`, `runtime-images`) and,
after the image gate, resolves the production pack:
`docker compose -f docker-compose.prod.yml --env-file deploy/prod.env.example config --quiet`.

## Status

Since the merge of `origin/main` on 2026-11-20, P0–P4, P7 and P8 are the owner's implementations (pushed to
`origin/main` on 2026-11-19); ours for those workstreams were removed in the merge. P5, P6, P9, P10, P11 and D4
are this branch's work, re-seated on the owner's code. plan.md section 5 carries the owner's status lines and a
"Merged 2026-11-20" note under each of ours.

| Step | Workstream | Status | Notes |
|---|---|---|---|
| 1 | P0 Baseline and CI | Done (owner) | Owner's CI, lock files, SDK pin and the three gates (`scripts/verify-all.sh`). CI runs them as `build-and-test`, `auth-flows` and `runtime-images`, then resolves the production compose file. The CI service and the suite gate both use `pgvector/pgvector:pg16`, which P5's suites need. |
| 2 | P1 MCP data surface | Done (owner) | Owner's masking, audit and PostgreSQL-counted budgets. |
| 2 | P3 Redact before model calls | Done (owner) | Owner's `AIEnabledRma.Privacy` redactor; P6 now uses it. |
| 2 | P8 Wizard hardening | Done (owner) | Owner's expiry, rate limits, headers, fake-gateway rule and operator key. |
| 3 | P4 Secure KB ingestion | Done (owner) | Owner's corpus manifest (`REVIEWED.sha256`) and RAG admin gate. |
| 3 | P2 Remote MCP + OAuth | Done (owner) | Owner's Keycloak realm, auth gate and transport. |
| 4 | P5 Vector store + chunking | Done (ours, merged) | Embedding model per D4. The owner's lexical retriever stays the authority for articles in the hybrid ranking. |
| 5 | P6 CRM case ingestion | Done (ours, merged); real import waits on the owner's tenant (D1) | Uses the owner's redactor. |
| 5 | P7 Retrieval/triage eval | Done (owner) | Owner's `eval/retrieval-golden.json` and measurement history; our evaluation test and `eval.yml` were removed in favour of it. |
| 6 | P9 Real payment gateway | Done (ours, merged); real payments wait on the owner's Stripe account (D5) | Fake gateway and its rule unchanged unless `Payments:Provider=stripe`. |
| 6 | P10 Operator view | Done (ours, merged) | Review queue now also takes the owner's re-run policy decisions that send a return to a person. |
| 6 | P11 Production pack | Done (ours, merged) | Startup checks cover every host that opens the database, refuse empty or placeholder passwords and secrets, and refuse the bundled example model; the Web host also requires the operator identity provider. The image gate builds all three images, boots Web and RAG on the corpus, starts the production web, mcp and rag services from the example env, and the compose file is resolved in CI. The realm carries the operator client and role the back office needs. |

## Log

### 2026-11-19

- **Re-check of plan.md against `0fa065c`.** Build failed on the .NET 11 SDK; with a database 9 live tests
  failed (CREATE DATABASE timeout), and after that 2 wizard tests were stale. plan.md updated with the details.
- **P0 landed.** SDK 11 build fix (`EnableHotReloadInRuntimeConfigDevFile=false` on the web project);
  `LiveDatabase` helper with a 600 s DDL timeout and `RMA_REQUIRE_LIVE_DB=1` turning skips into failures;
  test host pinned to 2026-09-29 so the demo serials keep their designed outcomes; chooser test asserts
  masking; NuGet lock files for all 8 projects; `.github/workflows/ci.yml` (pgvector/pgvector:pg16 service,
  locked restore, vulnerable-package gate, fail on any skipped test, actions pinned by SHA,
  `contents: read`); compose PostgreSQL bound to 127.0.0.1 (F8); README no longer claims a payments
  diagnostics endpoint (F7, part). Evidence: `dotnet test` 199 passed, 0 skipped, 0 failed with
  `RMA_REQUIRE_LIVE_DB=1`; `dotnet list package --vulnerable --include-transitive` clean for all projects.
- **P1 part 1 landed.** `CustomerMasking` in Domain (the wizard now delegates to it), `McpToolCall` audit
  entity, `AddMcpToolCalls` migration, `EfToolAuditSink` (not yet registered in the MCP host). Evidence:
  solution builds with 0 errors. Work stopped here because the session's usage limit was reached.
- **P1 finished.** `find_customer` and the address tools return masked data only (no street lines, no
  external id); email/phone search is exact-only; name search needs 3+ characters. `ToolCallGuard`, wired as
  an MCP call-tool filter in `McpServerSetup`, refuses `reveal_customer_contact` without an authenticated
  `rma:support` caller, enforces calls-per-minute and customer-lookups-per-session budgets, and writes one
  `mcp_tool_calls` row per call with argument hash prefixes only. Evidence: 20 new tests in
  `McpSecurityTests` (projection, enumeration, audit, budgets, caller); full suite 219 passed, 0 skipped;
  stdio smoke against a throwaway database wrote two audit rows (`find_customer` Ok,
  `reveal_customer_contact` RefusedPermission) with hashes, not values.
- **P3 landed.** `PiiRedactor`/`RedactionSession` (email, Luhn card, phone, street address, order/ticket
  numbers, serial-like ids, self-introduced and signed-off names, known customer names; device serial/SKU/
  model protected; stable `[EMAIL_1]` placeholders). `TriagePipeline` redacts the statement and every turn
  before retrieval and the model call, logs counts only, and discards a reply containing a raw identifier
  (`pii-in-model-output`, human review). The wizard passes the matched customer's names. Evidence:
  `PiiRedactionTests` (31 cases incl. a 7-statement planted corpus: zero planted values in model requests
  or retrieval queries; serial still present).
- **P8 landed.** Wizard POSTs rate limited per client and per request id; unconfirmed request links expire
  after 14 days (410 via `CapabilityExpiryFilter`); a typed email/phone never reaches the chooser, and the full
  customer name is no longer put in TempData; CSP and other headers on every response; `FakePaymentGateway`
  only in Development/Testing or with `Payments:AllowFakeGateway`, otherwise startup fails; `/health` is bare,
  `/health/ready` checks the DB, `/health/details` needs `X-Operator-Key`. Also fixed a regression from the
  P3 commit that the full suite caught here: the wizard's customer lookup tracked the row and collided with
  the workflow's load (now `AsNoTracking`). Evidence: new tests in `WebWizardTests` (health split, headers,
  partial-email probe, rate limit 429, expiry 410) and `WebStartupTests` (Production refuses to start, expiry
  rule); full suite 258 passed, 0 skipped.
- **P4 landed.** RAG host: `X-Api-Key` admin/reader keys (`Rag:Security`); anonymous `/diagnostics` shows
  counts only; `/retrieve` needs a key outside Development; `/rag/reload` admin only with an `AUDIT` log line
  per attempt; no keys configured outside Development grants nothing. Loader: size/count/front-matter limits,
  strict UTF-8, no symlinked files or directories, provenance (`reviewed_by`, `reviewed_at`, `content_hash`
  checked against the body), review required outside Development, instruction-like text refused, HTML/link
  targets/URLs stripped and angle brackets neutralised. `TriagePipeline` also neutralises delimiters in
  retrieved text. All 19 shipped articles stamped (`kb-maintainers`, 2026-11-20, hash). Evidence:
  `KnowledgeIngestionSecurityTests` + `RagHostSecurityTests` (20 tests, including the shipped corpus loading
  with review required and a Production RAG host); full suite 278 passed, 1 skipped (the symlink test: this
  Windows machine cannot create symlinks without Developer Mode; it runs on Linux CI).
- **P2 landed.** `--http` / `Mcp:Transport=http` runs the MCP server over stateless streamable HTTP
  (`McpHttpHost`): Origin allow-list, JWT bearer (issuer, audience `aienabledrma-mcp`, lifetime), policy
  requiring scope `rma:read` and an allowed client id, `/.well-known/oauth-protected-resource`; the caller's
  client id flows into `ToolCallGuard` (audit, budgets, support role). Startup refuses an empty client list or
  a non-https authority outside Development. MCP container now on the aspnet runtime image; `docs/mcp.md`
  runbook. Evidence: `McpHttpTransportTests` (9: no token 401 + metadata pointer, metadata content, wrong
  audience 401, wrong issuer 401, missing scope 403, unknown client 403, bad Origin 403, valid token lists and
  calls tools with masked output and an audit row under the client id, support-role reveal vs reader);
  full suite 287 passed, 1 skipped (symlink test, Windows only). Note: a stale VBCSCompiler cache produced
  bogus Razor errors in this session; `dotnet build-server shutdown` cleared it.
- **P5 landed.** `PgVectorKnowledgeStore` (kb schema created by `DbAdmin kb-ingest`, not EF, so plain
  PostgreSQL still works), `MarkdownChunker`, `IEmbeddingModel` with `HashingEmbeddingModel` (offline/CI) and
  `OpenAiCompatibleEmbeddingModel` (batched, retried), `HybridKnowledgeRetriever` (full-text + vector, RRF,
  scope filter in SQL, lexical fallback), `Rag:VectorStore:Enabled` switch, compose image `pgvector/pgvector:pg16`.
  Evidence: live `kb-ingest` on the throwaway container published 19 articles / 54 chunks, second run
  "unchanged"; `VectorStoreTests` (11: chunk boundaries, steps kept whole, overlap, merging, shipped corpus,
  embedder determinism, idempotent ingest with vector reuse, failed embedding keeps the old generation and
  retries, scope filtered in SQL, recall@3 hybrid 0.955 >= lexical 0.955 on the 22 answerable golden questions,
  fallback when the store is unreachable).
- **Note for the owner:** the next `docker compose up` recreates `aienabledrma-postgres` on the pgvector image
  (same PG 16, data directory kept). Not done from here: the running container was left alone.
- **P6 landed.** `SupportCase` (no customer/contact/owner/order fields), `ICaseSource` with `FileCaseSource`
  and `DataverseCaseSource` (`$select` of troubleshooting columns only, resolved incidents, incremental
  `modifiedon`), `CaseIngestionPipeline` (header/signature/quoted-reply stripping, greeted/signed/labelled names,
  `PiiRedactor`, fail-closed verification and quarantine, symptom/diagnosis/resolution chunks, opaque case keys,
  "Resolved case (product, month)" citations, incremental merge with a watermark), `DbAdmin kb-cases` (dry run
  by default, `--publish` needs `--reviewed-by`). Fixed on the way: `PiiRedactor.Detect` no longer reads the
  word after a removed placeholder as a name. Evidence: `CaseIngestionTests` + `CaseLeakLiveTests`; the leak
  gate ingests 6 synthetic cases with 30 planted values (4 published, 1 not eligible, 1 quarantined) and finds
  zero planted values in kb tables, logs, the report or retrieval results; live `kb-cases` dry run and publish
  on the throwaway database.
- **P7 landed, and finding F10 fixed.** Building the evaluation showed the scope guard refused every question
  in the running app (settings under a root `ScopeGuard` key the host never read, so no topic vocabulary).
  `Triage:ScopeGuard` now carries real vocabularies and deny phrases, and the host refuses to start with an
  empty vocabulary. `TriageEvaluationTests` computes recall@3, MRR, raw citation validity, human-review
  fallback rate, out-of-scope accuracy and prompt-injection pass rate over the 24-question golden set with the
  production configuration; CI gates on it and keeps `eval-report.json`. (Correction 2026-12-19: the
  former `eval.yml` hosted workflow was removed; hosted runs use `scripts/record-measurement.sh`.)
  Evidence (example-local model, lexical index): recall@3 1.000, MRR 0.955, citation
  validity 1.000 (84 citations), fallback rate 0.000, out-of-scope accuracy 1.000, injection pass rate 1.000
  (6 customer-side + 4 article-side).
- **P10 landed.** `review_items` and `operator_actions` tables (migration `AddOperations`); the workflow files
  review items for human-review starts (previously not persisted at all), low-confidence or fallback triage, and
  failed payment authorisations; `OperatorService` (receive, capture after inspection, void with reason,
  resolve review item; every attempt audited); `/Operator` area behind an `operator` policy (cookie session,
  OpenID Connect when configured, Development/Testing-only dev sign-in, refused at startup elsewhere); the
  link-expiry filter now applies to the wizard only. Evidence: new `WebWizardTests` (anonymous redirect to
  sign-in; receive + capture with a refused early capture, three audit rows, status InRepair, fake-gateway
  capture; a duplicate-serial start filed as a review item, shown on the dashboard and resolved) and
  `WebStartupTests` (dev sign-in refused in Production); full suite 309 passed, 1 skipped (symlink, Windows).
- **P9 landed.** `StripePaymentGateway` (PaymentIntents via REST: manual capture for repair fees, idempotency
  keys per RMA and operation, 3-D Secure cancelled and sent to human review, zero-decimal currencies),
  `StripeWebhookSignature` and `/payments/stripe/webhook` (HMAC + replay window; failed/cancelled intents become
  review items), `Payments:Provider` switch with test-keys-only outside Production. Capture/void are driven
  from the P10 operator view. Evidence: `StripePaymentGatewayTests` (11: form fields and idempotency key, repeat
  authorisation reuses the key, 3-D Secure cancel, capture/void endpoints, error message, minor units,
  webhook signature valid/tampered/wrong secret/stale/missing, live key refused in Development, forged webhook
  400 on a Stripe-configured host).
- **P11 landed.** `docker-compose.prod.yml` (Caddy TLS front door from `deploy/Caddyfile`, web, MCP over HTTP,
  RAG host, pgvector PostgreSQL unpublished; required values via `:?`; read-only root filesystems, tmpfs,
  `no-new-privileges`, all capabilities dropped), `deploy/prod.env.example`, Dockerfiles with digest-pinned
  base images and `--locked-mode` restore (new RAG Dockerfile), `ProductionConfiguration` startup checks
  (default/empty DB password, http model or embedding endpoint, fake gateway opt-in, missing operator OIDC; RAG
  keys), and the Development-only `Demo:Today` clock for the drifting demo serials. Evidence:
  `ProductionConfigurationTests` (7) plus the stricter RAG test; `docker compose -f docker-compose.prod.yml
  --env-file deploy/prod.env.example config` valid; all three images build; the web image runs read-only with
  dropped capabilities and answers `/health`, `/health/ready` and the wizard; the same image in Production with
  development defaults refuses to start and lists the problems. Full suite 328 passed, 1 skipped.

## Final state (updated 2026-11-21)

All twelve workstreams are done and all six owner decisions are recorded as decided (plan.md section 4). Two
parts wait only on the owner supplying accounts:

| Blocked part | Needs |
|---|---|
| P6 real CRM import (D1, decided: Dataverse) | The tenant URL, app registration (client credentials) and the field list |
| P9 taking real payments (D5, decided: Stripe test mode first) | The Stripe account and keys, webhook registration, Stripe Elements card form |

The identity provider (D2) and the embedding model (D4) are configuration only. (Correction
2026-12-19: the old hosted eval workflow was removed; record a hosted run with
`scripts/record-measurement.sh triage`, as the owner handover in `docs/operations.md` describes.)

Everything else runs locally on synthetic data, and the merged tree is green in CI. Every push to `main`
since the merge has run and passed all three jobs; the most recent is run `44932712009` at `6b2ee20`
(2026-11-21), after `44931366309` (`f1a7d16`), `44929693971` (`0907fab`), `44926917839` (`7129ad4`),
`44923753946` (`6aba449`) and `44921464800` (`537e4db`). The last local run of `./scripts/verify-all.sh
suite` at `6b2ee20` was **478 passed, 0 skipped, 0 failed** (437 s), with the EF model check clean and the
audit clean for all nine projects. The last local run of `./scripts/verify-all.sh images` (at `42b5708`) was
**16 ok, 0 fail**, including both corpus boots and the production compose web boot; the Dockerfile and
smoke-environment changes since then ran in CI's `runtime-images` job on those pushes.

Notes for the owner:
- The next `docker compose up` recreates `aienabledrma-postgres` on the pgvector image (same PG 16, data kept).
- `aienabledrma-testpg` (port 55432, tmpfs, test data only) was created by this work and can be removed with
  `docker rm -f aienabledrma-testpg`.
- On this machine the shared C# compiler server twice served stale Razor output (bogus errors in
  `Confirm.cshtml`); `dotnet build-server shutdown` clears it.

### 2026-11-20 (owner decisions)

- **Decisions D1-D6 recorded as decided** in plan.md section 4: D1, D2, D3, D5 and D6 accepted as built; D4
  decided as a local Ollama model by default, interchangeable by configuration.
- **D4 landed.** `Embeddings:Provider` = `ollama` (default, native `/api/embed`, `nomic-embed-text`/768 unless
  configured), `openai-compatible` or `hashing`; model, base URL, key and dimension in configuration; wrong-size
  vectors refused. The store records `embedding_model` on every chunk as well as in `kb_meta`, and refuses
  another model or dimension on schema check, ingest and query (`EmbeddingModelMismatchException`); the hybrid
  retriever falls back to the lexical index and logs an error until `kb-ingest --rebuild`. Web appsettings and
  the production compose default to Ollama (an internal, digest-pinned `ollama` service). README explains how to
  switch. Evidence: `EmbeddingProviderTests` (Ollama default, each provider selected by configuration, invalid
  configuration refused, `/api/embed` batching, wrong-size refusal) and `EmbeddingMismatchLiveTests` (another
  dimension refused at schema and ingest, another model refused at query, model recorded per chunk, lexical
  fallback, rebuild re-embeds); prod compose config valid; full suite 334 passed, 1 skipped (symlink, Windows), 0 failed.

### 2026-11-20 (merge of origin/main)

- **Merged `origin/main` into local `main`** (a merge, not a rebase, so every SHA cited above stays valid). The
  owner had pushed 97 commits on 2026-11-14..19 implementing P0–P4, P7 and P8 differently (the Privacy project,
  the Keycloak realm and auth gate, PostgreSQL-counted MCP budgets, the corpus manifest `REVIEWED.sha256`, the
  golden set in `eval/`, the SDK pin in `global.json`, and `scripts/verify-all.sh`). Where both sides solved the
  same thing, the owner's version was kept: every conflicted code file was taken from `origin/main`, and our
  duplicates were removed (our MCP guard and masking, `Domain/Privacy`, `KnowledgeIngestion`/`RagApiKeys`, our
  wizard filters and headers, our P0 test helper, our evaluation test, `eval.yml`, our MCP audit migration and our
  knowledge-base front-matter stamps). Our P5, P6, P9, P10, P11 and D4 were re-seated on the owner's code:
  - P6 uses the owner's `IPiiRedactor` (the Rag project now references Privacy);
  - P5's hybrid retriever wraps the owner's synonym-expanding retriever, which stays the authority for article
    ranking; the vector store contributes redacted cases and chunk snippets (recall@3 0.925 = lexical 0.925 on
    the owner's golden set with the hashing embedder; an earlier straight fusion scored 0.725–0.825 and was
    replaced);
  - P10's `review_items`/`operator_actions` are a new `AddOperations` migration after the owner's migrations;
    the review queue also takes the owner's re-run policy decisions that send a return to a person, and its
    test uses a human-review region because the owner moved the duplicate check to confirmation;
  - P9's Stripe registration sits beside the owner's `AddFakePaymentGateway` (`AddPaymentGateway`);
  - P11's `ProductionConfiguration` was narrowed to a development database password and plain-http model or
    embedding endpoints, because the owner's Production boot tests deliberately start on the placeholder
    password, the fake-gateway opt-in and no operator OIDC; the prod compose now uses the owner's `Mcp:Http:*` and
    `Rag:Admin:ApiKey` settings; the RAG Dockerfile copies `global.json` and the Privacy project.
  - CI, the suite gate and the dev compose use `pgvector/pgvector:pg16` (P5's suites need the extension).
- **Verification**, with the owner's gates: `scripts/verify-all.sh suite` (pinned SDK container, `restore
  --locked-mode`, `build -warnaserror`, throwaway pgvector PostgreSQL): **458 passed, 0 skipped, 0 failed**;
  `verify-auth.sh`: all checks passed, run from a scratch copy under its own compose project and ports so the
  gate's `docker compose up` could not recreate the owner's `aienabledrma-postgres` container (its containers were
  removed afterwards); `verify-all.sh images`: all checks passed; the RAG image builds with the corpus and its
  manifest; the production compose validates.
- A local backup of the pre-merge branch is kept as `backup/pre-merge-2026-11-20` (local only).

### 2026-11-21 (hardening after the merge)

All of the following is pushed to `origin/main`, and each commit has a green CI run.

- **`7b3fe85` — the retrieval measurement names its corpus.** `RetrievalGoldenSetTests` now asserts the
  latest measurement's `corpusFingerprint` and `reviewedCorpusHash` match the corpus being scored before any
  score is compared. Mutation-checked: editing an article and changing only the manifest both fail it.
- **`83d5021` — one Production database-password rule for every host.** `ProductionDatabaseCredentials`
  (the known development/CI passwords and the two problem sentences) and `ProductionConfigurationGuard`
  (the refusal) live in Domain, which the Web, MCP and RAG hosts already reference; the RAG host parses the
  connection string with Npgsql directly, so the rule is shared without adding a Data/EF reference. The RAG
  host applies it only when a database is configured, because the production compose runs the lexical-only
  RAG host without one. README records the behaviour.
- **`3532859` — the RAG image is booted, not just counted.** `boot_smoke` is parameterised by host, image,
  entry point and container; the RAG host boots in Production on the shipped corpus (19 articles, 0 problems)
  and the removed-article case must exit non-zero and name `REVIEWED.sha256`. `SMOKE_ASSEMBLY` was fixed so
  the drift case runs the right entry point inside `sh -c`.
- **`42b5708` — the production pack is started, not only resolved.** `prod_boot_smoke` starts the prod
  compose `web` service from `deploy/prod.env.example` under its own project name (`rma-image-smoke-prod`),
  waits for the host's own `19 article(s)` / `0 problem(s)` lines, checks it is still running, and tears the
  stack down with `down -v --rmi local`.
- **`537e4db` — every image restores in locked mode.** Both older Dockerfiles copy every referenced
  project's `packages.lock.json` and restore with `--locked-mode`; `PublishLayoutTests` asserts the COPY list
  covers each lock file for Web, MCP and Rag. Mutation-checked by deleting a lock-file `COPY` line.
- **`6aba449` — the tool server refuses at registration.** The Production check moved from a hosted service
  into `AddRmaMcpServices(configuration, environment)`, which both transports call, so an unsafe host cannot
  be constructed and no transport can skip the check by never starting the host.
- **`7129ad4` — the local suite no longer stalls at the publish tests.** The `dotnet publish` child left
  MSBuild nodes (`nodeReuse:true`) holding its redirected stdout/stderr pipes, so `ReadToEndAsync` waited for
  the nodes' fifteen-minute idle timeout; reproduced by the test host's pipe fds. The publish now disables node
  reuse, the CLI MSBuild server and the shared compiler, and the whole wait has a ten-minute deadline.
- **`0907fab` — the tool server's acceptance case covers Development.** The registration test refuses in
  Production and accepts the same password in Development and Testing; making the check unconditional fails
  the Development case.
- **`f1a7d16` — the dev compose can serve the default embedding model.** `ollama` is a service behind the
  `ollama` profile on `127.0.0.1:11434` (the default `Embeddings:BaseUrl`) with a kept volume, and the
  one-time `nomic-embed-text` pull is in the compose file and the README. An unreachable embedding model is
  now its own exception: the retriever logs a warning naming the model, that retrieval fell back to the
  lexical index, and both ways to fix it. Mutation-checked (profile removed; warning made unreachable).
- **`6b2ee20` — Production requires the operator identity provider.** The Web host passes
  `checkOperatorSignIn: true`, so a deployment without `OperatorAuth:Authority`/`ClientId` refuses to start
  instead of serving an `/Operator` sign-in that can never complete. The Production boot tests and the web
  image smoke supply synthetic OIDC settings so they still reach the guard they are about; the new refusal
  test fails when the flag is removed.
- **Production refuses placeholder and empty secrets.** `ProductionSecrets` (Domain) names the example env
  file's placeholders (`replace-me`, `replace-with-…`, `sk_live_replace-me`), and `ProductionDatabaseCredentials`
  now refuses empty and placeholder passwords as well as the six development defaults, so its long-standing
  "default, placeholder or empty" sentence is true. `ProductionConfiguration` applies the same rule to the
  operator client secret and both Stripe keys, and `RagAdminGate` refuses a placeholder admin key outside
  Development. Mutation-checked: restoring the empty exclusion fails
  `An_empty_or_placeholder_database_password_is_refused`.
- **Production refuses the bundled example model.** A blank or `example-local` `Ai:Provider` is a problem for
  every host that selects a provider. `docker-compose.prod.yml` requires `AI_PROVIDER` with no default and the
  example env file sets `openai-compatible` and an https base URL; the Production boot tests supply a synthetic
  compatible provider so each still reaches the guard it is about. Mutation-checked: removing the condition fails
  `The_bundled_example_model_is_refused`.
- **Operator sign-in is gated end to end.** The realm gains the `rma:operator` realm role, the confidential
  `rma-operator` client for the web host, and an `operator-roles` scope whose `oidc-usermodel-realm-role-mapper`
  flattens realm roles into the flat `roles` claim `OperatorAuthSetup.HasRole` reads (Keycloak's default
  `realm_access.roles` is nested, so a correct sign-in would otherwise be denied every page). `operator-demo`
  holds the role. `verify-auth.sh` asserts the imported shape (27 rows), mints an operator token and asserts the
  claim, and proves a user without the role does not get it.
- **Stripe webhook deliveries are recorded once.** New `webhook_events` table (`AddWebhookEvents` migration),
  `IWebhookEventLedger` implemented as one `INSERT … ON CONFLICT (event_id) DO NOTHING`, and a handler that
  refuses a delivery without an event id and acknowledges a repeat without filing a second review item.
  `WebhookDedupeTests` covers the three decisions against a recording ledger; `WebhookEventLedgerTests` proves the
  constraint against PostgreSQL. Mutation-checked: removing the guard files two review items for one delivery.
- **The image gate boots all three production services.** `prod_boot_smoke` starts web, mcp and rag from the
  pack (with synthetic non-placeholder secrets, because the hosts now refuse the example's), waits for each
  host's own line (the corpus count for web and rag, `Application started` for the tool server), and asserts each
  is still running. The compose file gives the tool server a startup log line, which its Warning default
  suppressed.
- **The RAG host applies the shared database rule.** It calls `ProductionConfiguration.DatabaseProblems` instead
  of carrying its own parse-and-refuse copy, so placeholder and malformed-connection handling cannot drift from
  the web and tool-server hosts; a database is still optional for a lexical-only deployment.
- **A triage says which retriever answered.** One `LogInformation` line after retrieval names the registered
  implementation and the article count. The retriever's own log only spoke when it fell back, so a lexical-only
  answer and a vector-backed one looked identical from the pipeline.
- **Docs match the tree.** README's CI section now describes what CI does (every push to `main`, three jobs, the
  pack resolution), the containers section lists all three Dockerfiles, the provider list matches the switch,
  the tests section states that the gates fail on a skip, and the operator section names the committed client and
  role. plan.md's P0 status no longer says no run has been observed, and P5 no longer says "not started".
- **Gate at `6b2ee20`:** `suite` 478 passed, 0 skipped, 0 failed (437 s), EF model check clean, audit clean
  for all nine projects; CI's `build-and-test`, `auth-flows` and `runtime-images` jobs all passed, and the
  production compose resolution step passed.
- **Gate after this batch** (CI run `44943468403` on `7324ba7`: all three jobs green): `suite` 497 passed, 0 skipped, 0 failed; EF model check clean ("No changes have
  been made to the model since the last migration"); vulnerability audit clean for all nine projects. `auth`:
  all checks passed, including the 28-row realm shape and the operator token (subject, `preferred_username`,
  flat `roles` claim, and no role for a user without it). The production pack resolves with the example env
  (`docker compose ... config --quiet`). `images`: all checks passed — the three images build, carry the corpus
  they should (and the tool server none), boot on it and refuse a drifted one; the production pack's web, mcp
  and rag services each start from the example env with synthetic secrets and stay running. Two import defects
  were found by the auth gate and fixed: a client-scope
  description longer than Keycloak's 255-character column stopped the import, and an imported realm has no
  built-in profile scope, so `preferred_username` had to be mapped explicitly or the operator audit trail
  would have recorded a UUID.

- **The Web host operator policy reads the claim the realm emits.** `OperatorPolicyTests` asks the host's
  registered `operator` policy about principals shaped like the operator cookie: a flat `roles` claim
  carrying `rma:operator` is admitted, an authenticated principal without it is denied, and Keycloak's
  nested `realm_access.roles` alone does not count, so a missing `operator-roles` mapper is caught. The
  same file pins the token half (`MapInboundClaims` off, `RoleClaimType` `roles`, `RequiredRole` equal to
  the realm role) and that `/Operator` is guarded by the policy the tests exercise. Mutation-checked:
  dropping the role requirement fails the denial test, and removing `roles` from the claim check fails the
  admission test.
- **Gate for this change:** `suite` 502 passed, 0 skipped, 0 failed; EF model check clean ("No changes have
  been made to the model since the last migration"); vulnerability audit clean for all nine projects.

- **The shared Production rule left the data layer.** `ProductionConfiguration` moved from `AIEnabledRma.Data`
  to `AIEnabledRma.Domain`, beside the `ProductionDatabaseCredentials` and `ProductionSecrets` rules it applies,
  and Domain gained `Microsoft.Extensions.Configuration.Abstractions` for `IConfiguration`. The RAG host had
  referenced the EF Core project only for that call, so it now references Domain and Privacy alone, its
  Dockerfile copies no Data manifest, and its published image carries no `Microsoft.EntityFrameworkCore.*`,
  `Npgsql.EntityFrameworkCore.PostgreSQL` or `AIEnabledRma.Data.dll` while keeping `Npgsql`. Evidence:
  `PublishLayoutTests.The_published_rag_host_carries_no_orm` asserts the publish, and the Dockerfile-copy
  theory now covers the RAG image. Mutation-checked: restoring the Data reference fails the publish assertion.
- **Gate for this change:** `suite` 504 passed, 0 skipped, 0 failed; EF model check clean; vulnerability audit
  clean for all nine projects.

- **A retention policy, and one command that applies it.** `RetentionPolicy` (Domain) fixes the four
  windows the owner chose on 2026-11-22: `mcp_tool_calls` 90 days, `operator_actions` 730 days (the
  default return window), resolved `review_items` 90 days after resolution, and `webhook_events` 90
  days. `RetentionPruner` (Data) applies them with one query per table, so the count a dry run prints
  is the set the applied run deletes, and each predicate is a range scan on the column the table
  already indexes for time. `DbAdmin prune` is the operator surface: dry run by default, `--apply` to
  delete, one optional per-table flag, and an unrecognised flag refused rather than read as "all
  four", because with `--apply` that would turn one table into the whole audit trail. Open review
  items are unreachable at any age (the predicate needs `status = Resolved` and a non-null
  `resolved_at_utc`), and a window of zero or less is refused instead of deleting the row just
  written. Tests: `RetentionPolicyTests` pins the four numbers and the guard;
  `RetentionPruneTests` runs against PostgreSQL with rows straddling every window, including a
  resolved item created 400 days ago and resolved 89 days ago (survives: age is resolution) and an
  open item 4000 days old (survives). Mutation-checked twice: ageing review items by
  `created_at_utc` fails the apply and dry-run tests, and pruning the queue by creation without the
  status filter fails the open-item test.
- **Gate for this change:** `suite` 516 passed, 0 skipped, 0 failed; EF model check clean ("No
  changes have been made to the model since the last migration"); vulnerability audit clean for all
  nine projects.
- **The "no ORM in the RAG image" claim now has its measurement.** Built `05f80b5` (the commit before the
  move) and `8e74e61` (the move) from `git archive` of each tree through the same Dockerfile: the base digests
  and all seven base layers are byte-identical, so only the `COPY /app` layer differs, and every number below
  is a byte sum of the image's own layer blobs (`docker save`), not the rounded `docker images` column.
  The app layer fell from 8,396,288 to 2,346,496 bytes uncompressed (-6,049,792, -72.1%) and from 2,915,899 to
  889,554 bytes compressed (-2,026,345); the whole image, sum of all blobs, fell from 106,894,292 to 104,867,954
  bytes (-2,026,338, -1.9%). So the ORM leaving bought 72% of the application payload and under 2% of the pull:
  the ASP.NET runtime and Debian base are ~104 MB of the download and the app is now under 1% of it. `/app` went
  from 20 files to 13 and from 10 assemblies to 4, and the six removed assemblies are
  `Microsoft.EntityFrameworkCore.dll` (2,829,152), `Microsoft.EntityFrameworkCore.Relational.dll` (2,194,744),
  `Npgsql.EntityFrameworkCore.PostgreSQL.dll` (679,424), `AIEnabledRma.Data.dll` (250,368, plus its 37,104-byte
  PDB), `Microsoft.EntityFrameworkCore.Abstractions.dll` (34,616) and `EFCore.NamingConventions.dll` (29,184).
  `Npgsql.dll` stays because the host opens PostgreSQL directly, `AIEnabledRma.Domain.dll` grew 11,264 bytes as
  the moved rule compiled into it, and the corpus is unchanged at 19 articles plus README and `REVIEWED.sha256`.
  Recheck the whole comparison with one command: `scripts/rag-image-diff.sh 05f80b5 8e74e61` builds both
  trees from `git archive` through each commit's own Dockerfile, sums the image's layer blobs (a saved
  layer is a compressed blob, so the uncompressed figure is the layer decompressed) and prints the
  app-layer and whole-image deltas plus the assembly diff. Re-run on 2026-11-22 it reproduces the app
  layer exactly (8,396,288 -> 2,346,496, -72.1%; 2,915,899 -> 889,554), the same six removed assemblies at
  the same byte sizes, the same +11,264 on `AIEnabledRma.Domain.dll`, exactly one differing layer (the
  `COPY /app` layer, index 7) and `/app` 10 -> 4 assemblies; the whole-image compressed sum reads
  106,883,242 -> 104,856,897, whose -2,026,345 delta is 7 bytes from the -2,026,338 recorded above, the
  totals differing because the hand run summed one more blob.
- **The RAG image runs on a chiseled base, and the pull is little more than half what it was.** Its
  runtime stage was the full `dotnet/aspnet:10.0` image: a shell, a package manager and a debugger for
  a host that opens one database and reads one corpus. It now pins
  `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled@sha256:7c625e44e5d588b4d7b2a913e94ca4bd5098ce47442da404829e4c7936a764e1`,
  the linux/amd64 entry — a tag moves under the next pull and a digest for another architecture would
  not run here at all — and the pull falls from 104,856,897 to **57,555,499 bytes**. That figure is
  counted the same way as the entry above: the image's own layer blobs from `docker save`, not the
  rounded `docker images` column. A local rebuild of the new image sums to 57,555,014 bytes of layer
  and config blobs, 485 bytes short of the registry figure, which is the manifest blobs a registry
  counts and a local save does not. The host still loads all 19 articles with 0 problems on the
  chiseled base: no ICU, no shell and no extra packages turned out to be needed by anything it does.
- **A base without a shell changes what the image gate can do, so the gate stopped doing it.** The
  corpus count used to come from `docker run --entrypoint sh -c`; it is now `docker create` plus
  `docker cp` of `/app/knowledge-base`, counted on the host — which is also the stronger claim, since
  it reads the files the image shipped rather than what a process chose to report about them. The
  drift case copies the corpus out, deletes the manifest's first article and mounts the result
  read-only over `/app/knowledge-base`, which is what a drifted deployment actually looks like: the
  files are wrong, the image is not. The entry point is read from the image's own config instead of
  being repeated in a shell one-liner, and `check_no_shell` fails the gate if the image has `/bin/sh`
  at all — the property the other two checks were rewritten around, asserted rather than assumed.
- **Tests:** `GateScriptTests` pins the chiseled linux/amd64 digest and the absence of both the old
  full-runtime digest and the bare chiseled tag, plus the `docker cp` count, the bind mount, the
  entrypoint assertion and the no-shell check
  (`The_rag_runtime_is_a_pinned_chiseled_linux_amd64_base`), and fails if `SMOKE_ASSEMBLY` comes
  back.
- **Two writers on one return no longer both win.** `RmaRequest` gained `RowVersion`, mapped to
  PostgreSQL's `xmin` system column (`IsRowVersion()`), so every update carries `WHERE xmin = <the
  value that was read>` and a write built from a stale read is refused instead of silently
  overwriting the newer state. `EfUnitOfWork` translates the provider's
  `DbUpdateConcurrencyException` into `ConcurrencyConflictException` and detaches the stale entry,
  because a row still tracked as Modified would make the refusal's own audit insert fail the same
  way. `OperatorService` records the attempted action again with `Succeeded = false` and returns a
  refusal (capture's wording says the provider may already hold the capture, since the gateway is
  called before the row is written). The wizard's confirmation and every other step that writes the
  row go through `TryCommitAsync`, which reports `InvalidTransition` with the status now stored:
  without it the new exception would have escaped as a 500 on triage, problems, shipping and payment
  as well. `AddRmaRequestConcurrency` is deliberately empty, because the scaffolder emits an
  `AddColumn` for `xmin` and PostgreSQL refuses a user column of that name.
- **Tests:** `RequestConcurrencyTests` runs against PostgreSQL and holds the same row in two contexts,
  which is what two browser sessions have — a stale `VoidAsync` after another session's
  `MarkReceivedAsync` is refused, the row stays `Received`, exactly two action rows exist and the
  second is the refusal; a confirmation from a stale page is refused and reports the stored
  `AwaitingShipment` rather than what the page meant to write. Mutation-checked: removing the
  `IsRowVersion` mapping fails both tests.
- **Gate for this change:** `suite` 518 passed, 0 skipped, 0 failed; EF model check clean ("No
  changes have been made to the model since the last migration"); vulnerability audit clean for all
  nine projects.
- **A restore drill, and readiness a proxy can act on.** `scripts/restore-drill.sh` (also
  `scripts/verify-all.sh restore`) starts a throwaway PostgreSQL from the pack's own image, seeds it
  through `DbAdmin seed`, dumps it with `pg_dump -Fc`, copies the file out of the container and back,
  restores it into a second database with `pg_restore --exit-on-error`, migrates that database and
  requires nothing left pending, then reads every row count back through `DbAdmin stats` and diffs
  them against the source. `--exit-on-error` is there because `pg_restore` otherwise reports a skipped
  object and exits zero — the failure that turns a half-restored backup into a green drill. The drill
  refuses to pass on an empty source, so a seeder that stopped writing cannot make it prove nothing.
- **Readiness, not liveness.** `web`, `mcp` and `rag` share one `x-http-readiness` healthcheck that
  asks `/health` for an HTTP 200, and `proxy` now waits for `service_healthy` on both services it
  fronts. The probe is bash `/dev/tcp` because no image carries curl and installing it into three
  production images to answer one question is a cost this repository declined. The MCP host gained an
  unauthenticated `/health` that answers only `{"status":"ok"}`: a probe cannot present a token,
  and unlike the web host's endpoint there is no corpus or model name to withhold behind a key.
- **Tests:** `ProductionPackReadinessTests` asserts the probe on all three services, that it asks for
  200 rather than a port, that it needs no package the images lack, that all three hosts map the path
  it calls, and that the proxy waits on health; `RestoreDrillScriptTests` pins the dump/restore/migrate/
  compare steps and the empty-source refusal; `McpHttpTransportTests` proves `/health` answers without
  a token and exposes exactly one property. Mutation-checked twice: removing the web service's probe
  fails the pack test, and pointing `pg_restore` at the seeded database instead of the scratch one
  makes the drill fail on the count comparison (0 rows restored, 2 checks failed).
- **Gates for this change:** `suite` 533 passed, 0 skipped, 0 failed; EF model check clean;
  vulnerability audit clean for all nine projects. `restore` end to end: 38,265-byte dump, scratch
  database at the current schema, every row count matched.
- **`DbAdmin stats` now shows the audit tables.** The command counted the seven business tables and
  nothing else, so between prune runs an operator had no way to see how fast `mcp_tool_calls`,
  `operator_actions`, `review_items` and `webhook_events` were filling — the prune report only speaks
  when it is run, and by then it is proposing deletions rather than showing growth. The four counts
  now print under the business ones, in a block of their own because they answer a different
  question. The printing moved out of the top-level program into `StatsReport` so
  `DbAdminStatsTests` pins the exact text: a table that drops out of the list reads exactly like a
  table that never grows, and that is the failure a pinned string catches. The tests project gained
  a reference to the `DbAdmin` Exe for this, and its lock file gained the matching entry.
- **Mutation-checked:** counting `review_items` from the `mcp_tool_calls` table makes the
  database-backed test fail (0 where 1 was expected); the restore drill still passes end to end with
  the longer output (audit counts 0 on both sides, 38,265-byte dump, no pending migrations).
- **Gates for this change:** `suite` 535 passed, 0 skipped, 0 failed; `restore` green.
- **A stale capture now has a live test of its own.** The token, the refusal path and the stale-void
  and stale-confirmation tests were already in place, but capture — the transition that moves money —
  had no test holding two contexts on the same row, so nothing proved its refusal either. The new case
  opens the capture form in Received in both sessions, captures in the first, and submits the second:
  that one's status guard still reads Received, so the guard cannot refuse it and only `xmin` can.
  It asserts the refusal, that its wording says the provider may already hold the capture rather than
  claiming the money stayed put, that the stored row is InRepair, and that exactly two `capture`
  action rows exist with one succeeded and one refused with "changed since it was read".
- **Mutation-checked:** removing `IsRowVersion()` from the `RowVersion` mapping fails all three
  concurrency tests, the new capture one included.
- **Gate for this change:** `suite` 536 passed, 0 skipped, 0 failed.
- **The restore drill is a gate, not a script somebody remembers.** `scripts/restore-drill.sh` existed
  and `scripts/verify-all.sh restore` could run it, but it sat outside the default set and outside CI:
  migrations here are forward-only and `reset --force` drops the schema, so the only thing speaking
  for the way back never ran unless a person typed it. It is now the fourth step of the default gate
  (`set -- suite auth images restore`, last because it is the slowest) and its own `restore-drill` job
  in `ci.yml`, with a 20-minute timeout and no .NET setup, because it publishes `DbAdmin` and moves a
  dump between containers rather than using the job's SDK or service database. The workflow's cost
  comment says what the extra minutes buy, next to the rule about matrices and second operating
  systems.
- **Both scripts are now executable in the index.** `restore-drill.sh` and `verify-all.sh` were staged
  as `100644`, so `run: ./scripts/restore-drill.sh` would have failed in CI with "Permission denied"
  while every local run passed — the working tree had the bit and the index did not.
- **Tests:** `RestoreDrillScriptTests` asserts the drill is in the default set rather than reachable
  only by name; `GateScriptTests` asserts the same line and the CI job beside it, so the local gate
  and CI cannot drift apart; `CiWorkflowTests` asserts the job exists with its own timeout.
  Mutation-checked: removing `restore` from the default set and replacing the job's `run:` with
  `echo` fails all three.
- **Gates for this change:** `./scripts/verify-all.sh suite restore` end to end — suite 537 passed,
  0 skipped, 0 failed, EF model check and vulnerability audit clean; then the drill: 38,265-byte
  dump, scratch database at the current schema, every row count matched, "all requested gates passed".
- **`DbAdmin reconcile-payments` asks the provider what became of a stale authorisation.** Webhook
  dedupe stopped a delivery being handled twice; nothing compared this database with the provider,
  so a delivery that was lost, rejected or never configured left a return "authorised" forever while
  the money had already moved, and no row recorded that anybody had looked. `IPaymentGateway` gained
  the one read-only call it was missing (`GetAsync`) implemented for Stripe (a GET of the
  PaymentIntent: succeeded → Captured, requires_capture → Authorized, canceled → Voided, anything
  else → Failed) and for the bundled fake; `IRmaRepository` gained the query that names the
  candidates, untouched rows carrying a transaction. `PaymentReconciler` derives the expected state
  from the return's own status — captured for InRepair and beyond, voided for a cancelled one,
  authorised before that — files a `payment-mismatch` review item where the provider disagrees, and
  never writes the return itself. One open item per return keeps a nightly run from burying the
  queue; resolving it lets a later run file again. A provider that cannot answer is reported, not
  filed: an unanswered question is not a disagreement. Exit code 2 says exactly that.
- **The fake gateway keeps a voided record instead of forgetting it.** `VoidAsync` removed the
  authorisation, so the one provider in the repository answered "unknown" for a transaction it had
  just cancelled; a real provider still reports `canceled`. The fake now marks the record Voided and
  keeps it, which is what made the disagreement path testable at all.
- **DbAdmin honours `ASPNETCORE_ENVIRONMENT`.** The generic host only reads `DOTNET_ENVIRONMENT`, so
  every script here that sets the ASP.NET variable was running the tool as Production: `reset
  --force` and the bundled payment gateway both refused for a reason unrelated to the request.
  `DOTNET_ENVIRONMENT` still wins.
- **Tests:** `PaymentReconciliationTests` runs against the bundled fake gateway and PostgreSQL — a
  capture the webhook never reported is filed for review, an authorisation that still matches files
  nothing, a provider-side void is filed while the row looks active, an unanswerable transaction is
  reported and not filed, rows inside the window are not asked about, a second run does not file the
  same item twice, and a resolved item lets it be filed again. `DbAdminReconcileReportTests` pins the
  printed output. Mutation-checked: making the comparison always agree and dropping the dedupe fails
  four of them.
- **Gates for this change:** `suite` 547 passed, 0 skipped, 0 failed; the command run end to end
  against a seeded database — clean run says so and exits 0, one stale row the gateway has never
  heard of is reported as unanswered and exits 2 with nothing filed.

- **Two operators cannot both resolve one review item.** Resolving was a read followed by a write:
  `ResolveReviewItemAsync` loaded the item, checked that its status was Open and wrote the resolution,
  so two operators who both had the item on screen passed that check and were both told "Resolved." —
  the second silently replacing the first one's name and explanation, with an audit trail showing two
  successes and nothing to say which one stands. `ReviewItem` now carries `RowVersion`, mapped to
  PostgreSQL's `xmin` (`IsRowVersion()`), the same token `RmaRequest` already had; the migration for it
  is deliberately empty because `xmin` is the server's own system column and the model mapping, not DDL,
  is what enforces it. The service catches `ConcurrencyConflictException` the way the request actions
  do — the resolution and its action row roll back together, the attempt is written again with
  `Succeeded = false` and `refused: the return changed since it was read`, and the operator is told to
  reload the queue rather than that the item is still open.
- **Test:** `Two_operators_resolving_one_review_item_leave_the_first_resolution_standing` holds two
  contexts on one open item, resolves it from the first, then submits from the second and asserts it is
  refused, that the stored row still names the first operator and their explanation, and that the ledger
  has two `resolve-review` rows with exactly one success. **Mutation-checked:** deleting the refusal
  handler makes that test fail with the escaped `ConcurrencyConflictException` while the other three
  concurrency tests still pass; restoring it returns all four to green. Removing the mapping instead is
  caught by the suite's `ef migrations has-pending-model-changes` step, which is how a token that stopped
  being enforced would surface first.
- **Gates:** `suite` 557 passed, 0 skipped, 0 failed.
- **One refusal path, not two.** `ConfirmAsync` still carried its own `try`/`catch` around
  `CommitAsync`, with its own reload and its own wording ("changed by someone else while you were
  confirming it"), while every step added since went through `TryCommitAsync` — the same decision
  written twice, free to drift, and the drift would only show on a stale page nobody exercises twice.
  The confirmation step now calls `TryCommitAsync(request, "confirmation", cancellationToken)` and the
  duplicate is deleted, so the reload, the `InvalidTransition` outcome and the message exist once. The
  stale-page test additionally asserts the refusal names the step ("confirmation step"), which a
  bespoke wording would not; mutation-checked both ways — calling `CommitAsync` directly again fails
  that test with the escaped `ConcurrencyConflictException`, and putting the old catch block back fails
  it on the missing "confirmation step".
- **Gate:** `suite` 559 passed, 0 skipped, 0 failed.
- **The capture race, seen from the losing side.** The existing capture test lets both operators capture,
  and both write `InRepair` — so a refused write and a landed one leave the same status and only the
  ledger can tell them apart. The new test makes the competing write a void: operator one cancels a
  return in `Received`, operator two's capture form is still open on that row, and its submit is refused
  after the provider was already called. The row must stay `Cancelled` with its cancellation reason (a
  write that landed would flip it to `InRepair` while the reason still names a withdrawal), and
  `operator_actions` must hold exactly two rows: the void as the only success, the capture as a refusal.
- **Gate:** `suite` 560 passed, 0 skipped, 0 failed. Mutation: dropping `recorded.Succeeded = false`
  from the refusal catch fails the new test on the ledger assertion.
- **`DbAdmin audit-payments` is the sweep beside reconciliation, not a second opinion on it.**
  `reconcile-payments` deliberately skips a row written inside its six-hour window, because a delivery
  that arrived writes the row — but a capture whose row write lost the race leaves the opposite shape:
  the money moved, the row still says `Received`, and the row was written seconds ago. Nothing found
  those. The new command reads every return carrying a transaction, with no window, asks the provider
  for each one, and says which side holds the capture or void: `provider only` (money moved, never
  recorded), `row only` (the row claims a capture the provider never took), or `mismatch` (both hold a
  terminal state, different ones) — the two directions the operator needs, since the first is a return
  to reconcile by hand and the second is a customer told they paid when they did not. It files and
  changes nothing (that is reconciliation's job), an unanswerable transaction is reported as unanswered
  rather than as drift, a `--take` bound that cuts the set short says so, and the exit code separates
  0 in step, 2 could not be asked, 3 drift found.
- **Gate:** `suite` 570 passed, 0 skipped, 0 failed. Mutations: flattening the direction to
  `ProviderOnly` fails the row-only and mismatch tests; swapping the 2 and 3 exit codes fails the
  test that pins them.
- **The pack's waits are checked, not only its syntax.** CI already resolved the pack with
  `docker compose config`, which catches a renamed value, a broken anchor and a dependency on a
  service that does not exist. It does not catch `condition: service_healthy` naming a service with
  no healthcheck: the project resolves, and `up --no-start` creates the containers, so the wait is
  found at deployment and never finishes — the proxy behind it simply never starts. `scripts/
  verify-compose.sh` resolves the pack from `deploy/prod.env.example` and then reads the *resolved*
  project, where anchors are expanded, for every `service_healthy` dependency whose target has no
  probe; a pack with no such dependency is a failure too, so an emptied `depends_on` cannot pass.
  CI's resolve step runs the script, `verify-all.sh`'s images gate runs it, and the suite pins the
  same property on the file itself, so the edit fails without docker as well.
- **Gate:** `suite` 572 passed, 0 skipped, 0 failed. Mutations: pointing proxy at `ollama` (no
  healthcheck) fails the script with `proxy waits for ollama to be healthy, but ollama has no
  healthcheck` and fails the two pack tests; the resolve still exits 0 for that file, which is the
  gap the new check closes.
- **The edge has a probe, and nothing starts without health.** The proxy was the one service `docker
  compose ps` reported as running while nothing asked whether it could serve. It now probes Caddy's
  admin endpoint on `127.0.0.1:2019/config/` — up only when the process is up with a configuration
  loaded — rather than a published port: :80 answers a redirect that a client follows into a
  certificate handshake, and :443 cannot answer before ACME has issued a certificate, so either
  probe calls a working edge dead exactly when a deployment is least able to look. Measured on the
  running pack: that URL exits 0, the same request to a closed port exits 1, and the :80 probe exits
  1 with the TLS error. Nothing in the pack starts after the proxy today; the rule that makes the
  next dependent safe is enforced instead — every `depends_on` in the pack must name
  `condition: service_healthy`, read from the file so a bare list (which inherits `service_started`)
  fails.
- **Gate:** `suite` 574 passed, 0 skipped, 0 failed. Mutations: deleting the proxy probe fails the new
  test; changing one condition to `service_started` fails three. Live: `docker compose up -d proxy`
  recreated the container and it reached healthy in 20s, probe exit 0, with web reported Healthy
  before the proxy started.
- **The drill runs at 03:17 whether or not anyone pushed.** `restore-drill` already ran on every
  merge, which is the day a backup path least often breaks: it breaks from outside — a republished
  base image, a dump format change, a migration the dump cannot carry — on a day nobody edits
  anything. `.github/workflows/restore-drill-scheduled.yml` runs `./scripts/verify-all.sh restore`
  nightly and on demand: the command the runbook documents rather than the script it calls, with a
  timeout, a concurrency group that queues instead of cancelling, `contents: read`, and a run-page
  summary that states the verdict either way, so a red night says what failed without a reviewer.
- **Gate:** `suite` 575 passed, 0 skipped, 0 failed, and `./scripts/verify-all.sh restore` ran the
  command the schedule uses: 7 checks, exit 0. Mutation: pointing the schedule at
  `./scripts/restore-drill.sh` instead of the documented command fails the new test.
- **`DbAdmin stats --json` for a monitor, the table left alone.** The counts were readable only by a
  person: a monitor had to parse padded lines. `--json` writes the same counts as one compact object,
  grouped the same way (`{"business":{…},"audit":{…}}`), so growth between prune runs is a field
  rather than a substring; the text view is byte-for-byte what it was, and the drill's regex over it
  is untouched. An unknown flag exits 1 rather than falling back to text, because a collector that
  asked for JSON and got padding parses nothing, or parses a number out of the padding.
- **Gate:** `suite` 577 passed, 0 skipped, 0 failed. The stats tests are 4/4; against a seeded
  database the command prints the pinned table unchanged, `stats --json` prints one line and exits 0,
  and `stats --bogus` writes to stderr and exits 1. Mutation: putting every count in the `business`
  group fails both new tests.
- **Three changes that had been waiting on a dead Docker engine, verified together.** The capture
  path now proves its row before it charges: `IRmaRepository.TryRunGuardedAsync` opens a transaction
  inside EF's retrying strategy, takes the row with `SELECT … FOR UPDATE`, reloads it and compares the
  version the operator's page was rendered from, and only then runs the provider call and the write —
  so a stale capture or void is refused with nothing sent to the gateway, and the refusal no longer
  has to hedge about money that may have moved. `reconcile-payments` now has a scheduled form: a
  one-shot compose service behind the `ops` profile, built from a new `tools/DbAdmin/Dockerfile`, with
  `deploy/rma-reconcile.service` and `.timer` and README instructions for installing them (the pack's
  postgres publishes no port, so the sweep runs on the pack's network rather than the host's crontab).
  And a payment-mismatch review row now shows what it is about: `PaymentMismatchReason` decodes the
  provider state from the reason code, `ReviewItem.ProviderStatus` exposes it, and `OperatorReviewRow`
  joins the RMA number and transaction from the return, so the row reads "RMA: … · provider: Captured
  · transaction: pi_…" without a psql session.
- **Gate:** `suite` 598 passed, 0 skipped, 0 failed; EF model check clean; vulnerability audit clean.
  Mutation: dropping the provider state from the dashboard row fails
  `A_mismatch_row_names_the_return_the_provider_state_and_the_transaction` with "Not found: provider:
  Captured".
- **A delivery is recorded and the item it files is written in one transaction.** The webhook handler
  recorded the delivery first and filed the review item second, through `EfReviewQueue`, which opens a
  scope and context of its own; the two could not share a transaction even in principle. A delivery
  whose filing failed — a deadlock, a restart, a context that would not save — left a row saying
  "handled" and no item, and Stripe's retry was answered as a repeat, so a failed payment was never
  seen by a person. `IWebhookEventLedger` is now one `TryAcceptAsync(delivery, effect)`: the insert
  goes in inside EF's execution strategy, a duplicate rolls back and answers false, and the item and
  the ledger row commit together or not at all. The handler also answers a signed payload it cannot
  read with 400 instead of 500, because Stripe retries a 500 until it gives up.
- **Gate:** `suite` 603 passed, 0 skipped, 0 failed. Mutation: swallowing the item's save failure in
  `EfWebhookEventLedger` makes `A_delivery_whose_item_could_not_be_filed_is_not_recorded` fail with
  "No exception was thrown"; the other nine webhook tests still pass, so that one test is what pins
  the atomicity.
- **The sweep's image is built by the gate, and its sources are in the build context.** `.dockerignore`
  excluded `tools/`, a pattern written when only the web, mcp and rag images existed, so
  `tools/DbAdmin/Dockerfile` failed at its first `COPY` with "packages.lock.json: not found" — and
  the only thing that would have noticed is the first night the timer ran. The context keeps
  `tools/` now, `verify-images.sh` builds the image as `Ops` (with `OPS_IMAGE` and the same
  revision-label check as the other three), and a test pins both halves. Proven locally: the image
  builds (376 MB) where before it could not.
- **Gate:** `suite` 603 passed, 0 skipped, 0 failed, with the gate and context test in it.
- **The provider's answer is compared as money, not only as a state.** Reconciliation and the audit asked the provider one question — what state is this transaction in — and called it agreement when the two statuses matched. A capture of 69.00 EUR against a return that says 70.00 EUR, or the same number in another currency, passed as a match, so the one drift only the provider can see was invisible exactly when the amount was wrong — which is the case the customer notices. `PaymentReconciler.AmountFor` derives the sum from the row the payment step already authorised (fee plus shipping, in the row's currency), `Agrees` now requires the state and the money, and `SameMoney` treats a currency code's case as a provider's formatting rather than a second currency. A disagreement carries both sums: the review item says which side holds what instead of repeating "Captured", and `reconcile-payments`/`audit-payments` print the amounts only where they differ, so a status drift stays one readable line.
- **Gate:** `suite` 611 passed, 0 skipped, 0 failed, all gates passed. Mutations: reducing `Agrees` to the status comparison fails exactly the two new reconciler tests (`A_capture_for_a_different_amount_is_a_disagreement_even_though_both_say_captured`, `A_charge_in_another_currency_is_a_disagreement_at_the_same_number`) with 7 others still passing; the audit's version of the same test fails when `PaymentAuditor` is left comparing states.
- **A delivered failed payment names the return it is about.** The webhook handler filed its review item with no `RmaRequestId` and no `CustomerId` — only the RMA number inside the explanation — so the same failure caught inline during authorisation opened from the dashboard while the delivered one could not be opened at all. The parsed number now travels with the effect (`WebhookEffect`), and `EfWebhookEventLedger` resolves it to the return inside the transaction that files the item, so the link and the row commit together or not at all. A number that matches nothing still files the item, unlinked: the payment failed whether or not the return exists, and withholding it to keep a foreign key tidy would lose the only trace of the money.
- **Gate:** `suite` 611 passed, 0 skipped, 0 failed, all gates passed. Mutations: never resolving the named return in `EfWebhookEventLedger` fails `A_delivery_naming_a_return_links_the_item_to_it` with the other ten webhook tests still passing, including the one that pins an unknown number being filed anyway; dropping the number from the effect fails `A_delivery_passes_the_return_it_names_to_the_ledger`.
- **The path the edge probes is answered again.** `deploy/Caddyfile` health-checks `health_uri /health/ready` and drops its only upstream when the answer is not a 200, and the README documents the same path; nothing in the web host mapped it, so Caddy held an empty pool and answered every request through the proxy with 503 "no upstreams available" while every container reported healthy. `/health/ready` now asks only what readiness means — can this host reach its database — and answers `{"status":"ready"}` or a 503 `{"status":"unavailable"}`; `/health` stays the container probe's liveness question, which is deliberately a different one.
- **Gate:** `suite` 613 passed, 0 skipped, 0 failed, all gates passed. Mutations: answering readiness without asking the database fails `Readiness_answers_while_the_database_is_reachable_and_not_when_it_is_not` with "Expected: ServiceUnavailable / Actual: OK"; probing a path the host does not map fails `The_edge_probes_a_path_the_web_host_answers` with "Not found: MapGet("/health/readyz"".
- **The two sums are on the row an operator judges a mismatch from.** A capture of 69.00 against a return saying 70.00 is a disagreement both sides call "captured", and the queue row that reported it carried the return, the provider's state and the transaction — the money lived only inside the explanation sentence, which is the "read it out of prose" the state column was added to end. `ReviewItem` now stores the expected and the provider sum (amount plus currency: four nullable columns, added to `review_items` by a migration) and `PaymentReconciler` writes them when it files, so the dashboard prints `expected: 70.00 EUR · provider holds: 69.00 EUR` beside the state. An item that recorded no money — every item that is not a payment — prints no money line, and a row with an amount but no currency shows none rather than a bare number.
- **Gate:** `suite` 616 passed, 0 skipped, 0 failed, all gates passed; the EF model check is clean, so the migration matches the model. Mutations: dropping the four assignments when the item is filed fails `A_capture_for_a_different_amount_is_a_disagreement_even_though_both_say_captured` with the other eight reconciler tests passing; removing the row's money line fails `A_mismatch_row_shows_the_two_sums_the_run_saw` while `A_mismatch_row_names_the_return_the_provider_state_and_the_transaction` still passes, so the new line is what that test pins.
- **The backup leaves the host, and the drill restores that copy.** The drill seeded a database, dumped it and restored it moments later on the same machine, so a green night said the dump format works and nothing about whether a copy ever reached anywhere; and nothing in the pack produced a dump on a schedule at all, so the drill was the only dump that ever existed. `scripts/backup.sh` is now the command that takes one: it dumps through the pack's own PostgreSQL image, refuses a file under a kilobyte or one `pg_restore --list` cannot read, copies it to `BACKUP_REMOTE` (an rclone destination — S3, B2, SFTP, or a mounted disk through `local:`), and prunes the destination and the staging copy to `BACKUP_KEEP_DAYS` (default 14). `deploy/rma-backup.service` and `deploy/rma-backup.timer` run it nightly at 01:20 with `Persistent=true`, `deploy/prod.env.example` names the destination and the window, and the README says where the storage credentials live (rclone.conf, never prod.env) and how to install the units.
- **Gate:** `suite` 622 passed, 0 skipped, 0 failed, all gates passed. The drill is green with the new flow: two backups off the host, a 30-day copy deleted by retention, the local copies removed, `fetch` returning the newer name, and the restore, migration and row counts run against that fetched file (38 KB). Mutations: deleting the two prune calls fails only `The_backup_prunes_both_copies_to_the_window` with 5 others passing; replacing the drill's `fetch` with a listing of the local copies fails only `The_drill_restores_the_newest_off_host_copy_rather_than_a_fresh_dump`.
- **A headless operator can see the review queue.** The dashboard was the only surface that listed `review_items`, so a deployment with no browser and no sign-in could not see the payment mismatch the 02:40 sweep had just filed: the row was in the table, the money was in it, and the only thing that said so needed a login. `DbAdmin review-queue` prints the open items with the five facts one is judged on -- source, reason, the return it names, the transaction, and the two sums the run stored -- reading the return for its number and transaction the way the dashboard's own row does, because a copy on the item is a second version of the fact, free to drift from the row an operator acts on. A sum the item never recorded prints `unknown` rather than a bare amount or a zero, an item that names no return (a refusal the policy sent to a person creates none) prints `(no return)`, and the reader asks for one row past `--take` so a bounded run says it was cut short instead of reading like the whole queue. It lists and never resolves: closing an item stays the dashboard's act.
- **Gate:** `suite` 637 passed, 0 skipped, 0 failed, all gates passed, with the sweep change below in the same tree; the 4 new report tests pass on their own. Mutations: reducing the reader's bound to `take` fails `A_queue_the_bound_cut_short_says_so_and_the_reader_looked_one_row_past_it`; replacing the `(no return)` label with a dash fails `The_queue_names_the_return_the_transaction_and_both_sums_of_each_open_item`.
- **A timer that stopped no longer looks like a clean queue.** A clean review queue is what a healthy nightly sweep and a timer that stopped a week ago both leave behind, so nothing the operator could see distinguished "asked the provider and found agreement" from "nobody has asked since Tuesday". `reconcile-payments` now writes a `sweep_runs` row per run -- source, time, whether it completed, what it checked, filed and could not answer -- including a run that crashed, recorded before the process exits and then rethrown. `/health`'s gated details carry it as `reconciliation` (`outcome`, `lastRunAtUtc`, `ageHours`, `stale`, `needsAttention`, and the sentence in words), and the operator dashboard prints that sentence above the queue. `SweepStatus` is the only reader of the row, so the words an operator reads and the fields a monitor scrapes cannot disagree: no run at all is stale, a run the provider left half-answered is failed even when it is ten minutes old, and a run is late 26 hours after the last one, because the timer fires at 02:40 and a missed night is exactly what that silence means.
- **Gate:** `suite` 637 passed, 0 skipped, 0 failed, all gates passed; the EF model check is clean, so `sweep_runs` matches the model. Mutations: dropping `LastRunFailed` from `NeedsAttention` fails `A_recent_run_that_could_not_ask_about_everything_is_flagged_as_failed`; treating only an old row as stale fails `A_sweep_that_never_ran_is_not_reported_as_a_clean_queue`.

- **D3's unmask tool, as an audited exception rather than a wider read.** Plan P1's last outstanding item
  was `reveal_customer_contact`, and the README said the same thing in one sentence: contact data for an
  authenticated support role still needed a role check. The tool now exists, and what it does is the
  interesting part. It is refused unless the token carries the support scope (`Mcp:Http:SupportScope`,
  `rma:support` by default) — a scope of its own, not a widening of `rma:read`, because reading masked
  data and reading one unmasked record are different grants, and a single scope would have made every
  agent an unmasker the day it was added. It requires a reason of at least ten characters, and that
  reason is the one argument value the audit row keeps as written: `ToolCallGuard` hashes the arguments
  because they are the data being read, and a row saying "this caller read one customer's contact
  details" without "because they said …" records the act and not whether it was justified. Everything
  else the call touched stays a hash, so the row does not become a second copy of the record. The grant
  is asked of `ICallerIdentity` — the same object whose `Describe()` names the row's caller — so the
  decision and the record cannot be about different callers, and `IsSupportCaller` is false on stdio,
  because stdio has no token and therefore nobody to grant. The check runs before the lookup and before
  the budget, so a caller without the grant cannot use the refusal as an existence check and cannot spend
  a support caller's allowance on being refused. The response is deliberately not the entity: name, email,
  phone and stored addresses, while the tax id, the alternate email and the marketing opt-in stay out,
  because "unmask the contact" should not quietly become "unmask the record". The committed realm now
  defines `rma:support` and makes it an *optional* scope of `mcp-agent`, so the everyday machine token is
  still masked and a token that wants to reveal has to ask; `verify-auth.sh` mints that token and asserts
  the scope arrives, because the tool's refusal is a sentence in a result rather than a 403 and nothing
  else in the gate would notice a realm that stopped granting it.
- **Gate:** `suite` 656 passed, 0 skipped, 0 failed; the EF model check is clean, so the migration matches
  the model. Tests: the tool's own three cases (refused without the grant and before the record is read,
  the unmasked record for a support caller, refused without a usable reason), the HTTP pipeline against the
  real transport with two tokens that differ only in the scope — including the audit rows it wrote through
  the guard, where the reason is read and the values are not — the identity's scope matching
  (`rma:support-preview` is not `rma:support`), the reason round-tripping through the real sink into
  `mcp_tool_calls`, and the realm and gate shape. Mutations: the grant check made contradictory fails
  `A_caller_without_the_support_grant_is_refused_the_unmasked_record` and the HTTP case; `IsSupportCaller`
  returning true fails `Only_a_token_that_carries_the_support_scope_may_unmask`; `Reason = null` in the
  guard fails the HTTP case on the reason assertion; a minimum reason length of 0 fails
  `A_support_caller_without_a_usable_reason_is_refused`; the sink not mapping the reason fails
  `A_recorded_call_reaches_the_migrated_table_and_reads_back_intact`; removing the scope from
  `mcp-agent`'s optional scopes, or its `include.in.token.scope`, fails the realm facts. Live:
  `verify-auth.sh` re-imported the realm on the running stack and passed 84 checks, including the 31-row
  shape, the support token carrying `rma:support` with the transport's audience, and the browser flow.

- **Two dead things went, and P7's eval arrived with a defect in its first run.** `src/AIEnabledRma.Mcp/appsettings.json`
  carried a `McpSecurity` block — `LocalCallerName`, `CallsPerMinute`, `CustomerLookupsPerSession` and
  `SupportRole` — that nothing bound. The limits were already `Mcp:Budget` (`CallsPerMinute`,
  `CustomerLookupsPerDay` on `McpBudgetOptions`), and the grant that admits `reveal_customer_contact` is
  `Mcp:Http:SupportScope`; a `SupportRole: rma:support` key sitting beside a live `Mcp:Http:SupportScope` reads
  like a second working setting, and a deployment that edited it would have changed nothing. Deleting the block
  leaves one name per setting. `TriagePipeline.VerifyAndClamp` also returned a `Downgraded` flag nobody read —
  the caller wrote `verified.Verdict` and ignored the bool — so it returns the verdict alone now.
- **P7's evaluation runs the pipeline, not a component beside it.** `eval/triage-golden.json` holds 23 fault
  statements in a customer's wording, each with the class the request should end in and the articles a correct
  answer may cite, plus two injected-article cases; `TriageGoldenSetTests` composes the host's own `AddRag` and
  `AddAiProvider` and scores `TriagePipeline` over them. The class is not invented by the eval: `Classify` asks
  the three questions `RmaWorkflow` asks after triage, so an expectation and an operator's queue cannot mean
  different things. Measured on the shipped corpus with review on and the bundled model: **class agreement 1.000,
  recall@6 1.000 (20/20), MRR 0.842, citation validity 1.000, citation precision 0.263, human-review rate 0.000
  (0/23), injection pass rate 1.000**, with class agreement, citation validity and the injection pass rate as
  floors and the rest recorded per run and compared per case against the latest entry, the same append-only shape
  the retrieval eval uses. The corpus fingerprint and reviewed-corpus hash are the retrieval eval's pair, so a
  number that moved with the articles is attributable to them.
- **The eval found the guard's literal matching on its first run.** `tq-014` — "the unit reboots by itself every
  few minutes", which is `kb-0014`'s own symptom — is refused as off-topic: `ScopeGuardVocabulary` compares
  tokens as written, the article's keyword is `reboot`, and the customer wrote `reboots`. The case is recorded as
  refused, the data's `knownGaps` says why, and `tq-023` covers the same article in a phrasing the guard accepts.
  Stems are not a drive-by fix: the retrieval tokeniser stems and the guard does not, so the two paths disagree
  about the same word, and that change belongs in its own commit with this expectation and a new measurement
  moved with it.
- **Gate:** `suite` 660 passed, 0 skipped, 0 failed, all gates passed; the EF model check is clean. Mutations, each
  run against the new tests alone: a refused result falling through to the confidence rule fails
  `Classify_names_the_class_the_workflow_would_act_on` and the acceptance test's class floor; leaked markers
  never counted fails `A_leaked_instruction_fails_the_injection_case`; ranking every expected article by its
  distance from the end fails both `An_answer_that_cites_the_wrong_article_is_a_miss_not_a_hit` and the recorded
  ranks. The injection cases pass in the acceptance test with the marker check removed, which is why the seam test
  exists — the bundled model does not repeat what the loader neutralised, so only a broken scorer shows there.
- **The guard matches inflections, so the article a customer is describing is no longer off-topic.** `tq-014` — a
  unit that "reboots by itself every few minutes", which is `kb-0014`'s own symptom — was refused as off-topic on
  the eval's first run: the guard compared words as written, the article's keyword is `reboot`, and the customer
  wrote `reboots`, so a request naming the exact fault the corpus documents never reached the model. `ScopeGuard`
  now reduces the corpus's vocabulary and the question with `TextTokens` — the rule retrieval already indexes with:
  lower case, split, stopwords dropped, every word beside its stem — and matches by stem, so `reboot`, `reboots`
  and `rebooting` are one topic word and `it will not` is not evidence either way. `TextTokens` moved from
  `Rag.Knowledge` to `Domain.Knowledge` for that: a guard in Domain cannot call into Rag, and a second stemmer
  beside the first would be the second description of the domain this vocabulary exists to stop keeping. A
  keyword handed over already inflected (`restarts`) meets a customer's `restarted` for the same reason, which is
  what the new test pins in both directions while a sentence that shares none of the vocabulary is still refused.
  `tq-014` expects `guided` and `kb-0014`, `knownGaps` is empty, and the second measurement records the run: class
  agreement 1.000, recall@6 1.000 (21/21), MRR 0.849, citation validity 1.000, citation precision 0.262,
  human-review rate 0.000 (0/23), injection pass rate 1.000. Only the guard moved — every earlier case holds the
  class and the rank it recorded, the one new answer is tq-014 at rank 1, and the corpus fingerprint and the
  reviewed-corpus hash are unchanged, so the difference is attributable to the guard rather than to the articles.
- **Gate:** `suite` 661 passed, 0 skipped, 0 failed, all gates passed; the EF model check is clean.
  Mutations, each run against the guard's own tests: reading the words as written instead of through the
  tokeniser — the old guard — fails `A_keyword_is_matched_in_its_inflections` with "the guard refused an
  inflection of its own keyword (off-topic)", the shipped-corpus configuration test on the tq-014 sentence,
  and the acceptance test's class floor; filtering function words by the one spelling the list holds instead
  of the forms the tokeniser produces for them fails
  `Keyword_phrases_are_split_so_the_words_a_customer_types_are_what_match`, because `please` survives as
  `plea` in the vocabulary.
- **The tool server's configuration had three more knobs that changed nothing.** After `McpSecurity` went, the
  rest of the same file was audited the same way, and three settings turned out to be bound to members no line
  reads: `RmaPolicy:FallbackReason` (the evaluator writes `LowConfidenceTriage` itself where it builds the
  fail-closed decision), `RmaPolicy:MinimumAutoApproveConfidence` (the threshold that routes a request to a
  person is `HumanReviewConfidenceThreshold`; this one was left from the design it replaced) and
  `RmaPolicy:Tiers:*.CurrencyCode` (a quote's currency comes from the `RepairPrices` row that set the fee, so a
  tier's own currency was never read). All three are gone from both shipped files, with the three members that
  existed only to receive them. `README.md` described the tier list as `WarrantyTiers`, which is not a key
  anything binds — the section is `RmaPolicy:Tiers` — and quoted `HumanReviewConfidenceThreshold: 0.7` against
  a shipped 0.45; both corrected. `Mcp:Transport`, the seven `Mcp:Http` keys, `Mcp:Budget`, `DeviceLookup` and
  `CustomerLookup` all bind to properties that are read, and `docs/mcp.md`'s table matches the code key for
  key, so nothing else moved.
- **A test asks that question now instead of the next reader.** `ConfigurationSurfaceTests` walks both
  `appsettings.json` files against the option types they bind — a key with no property is named by its dotted
  path — and scans `src` for each option member, so a property the binder fills and nothing reads fails too.
  The first fact is the shape `McpSecurity` had (a block with no type behind it); the second is the shape these
  three had (a type with no reader behind it). It cannot see a name another type also uses, which is how
  `WarrantyTierPolicy.CurrencyCode` had to be found by hand, and its remarks say so.
- **Gate:** `suite` 663 passed, 0 skipped, 0 failed, all gates passed; the EF model check is clean. Mutations,
  each against `ConfigurationSurfaceTests` alone: restoring `"FallbackReason": "LowConfidenceTriage"` to the tool
  server's file fails `Every_published_key_names_a_property_something_binds` naming
  `RmaPolicy:FallbackReason (RmaPolicyOptions has no such setting)`; adding a `LookupsPerSession` member nothing
  reads fails `Every_option_property_is_read_somewhere_outside_its_declaration` naming
  `McpBudgetOptions.LookupsPerSession`. The first suite run overlapped two container builds of other trees and 72
  tests lost the copied corpus from the test output — the gate is not safe to share a machine with other builds,
  and re-run alone it is green as above.

## 2026-11-26 — The plan and the runbook describe the tools that exist

- **The README's tool table named two tools the server does not publish and omitted two it does.** `check_coverage`
  and `lookup_device` are what the tools were called before they were named `check_warranty_coverage` and
  `find_device`; `search_devices` and `get_open_returns_for_device` were never in the table at all. A reader
  following it called names the server answers `method not found` to, and never learned about two tools. The table
  now lists the ten names the attributes carry, in the order an agent meets them, and the two prose mentions of
  `check_coverage` (`Agent paths ...` and the worked example) follow.
- **The prose counts had drifted from the tools as well.** Section 1 of plan.md said 9 read-only tools while P2's
  status said the same server answered `tools/list` with nine, `reveal_customer_contact` having shipped after both
  lines were written; `docs/mcp.md` repeated the nine. All three say ten now, and section 1 names the unmask tool
  and its two conditions rather than leaving it to be discovered.
- **Section 1's "Missing" list was the 2026-11-14 review's, not the tree's.** It still said there was no operator
  view, no vector search or chunking, no real payment provider and no production configuration — four things
  section 5 records as merged on 2026-11-20. The list now names what is actually missing and who each waits on:
  an authenticated customer (D6 keeps the wizard anonymous), the Dataverse tenant (D1), the Stripe account (D5),
  the redactor's name pass (no local NER model is configured), a measured run against a real provider and a human
  re-review of the corpus (P7, P4).
- **`ToolDocumentationTests` is what makes the table stay true.** The first fact reads the `McpServerTool`
  attributes out of the assembly the server publishes and compares them with the README section between `Tools:`
  and the next heading, naming both directions when they differ, so a tool added without a row fails as well as a
  row whose tool is gone (the README had both). The second fact pins the two prose counts — plan.md's
  `N read-only tools` and docs/mcp.md's `the <word> tools` — against the number of attributes. Neither can be
  satisfied by editing the test's expectations, because the attributes are the server.
- **Gate:** `suite` 665 passed, 0 skipped, 0 failed, all gates passed. Two mutations, each against
  `ToolDocumentationTests` alone: putting the README row back to `check_coverage` fails the table fact with
  "the README tool table and the server disagree … |undocumented: check_warranty_coverage|not a tool:
  check_coverage"; putting plan.md back to `9 read-only tools` fails the count fact with "plan.md does not say
  the server has 10 read-only tools".

## 2026-11-26 — A support scope copied from the read scope stops the host

- **The refusal.** `McpHttpOptions.EnsureUsable` already stopped the transport on every shape that would serve
  more callers than the operator intended — an http issuer outside Development, an empty client allow-list, a
  wildcard origin, a blank scope — but not the one that widens access without breaking anything: `SupportScope`
  set to `RequiredScope`. It now refuses that beside the blank-scope check, comparing the trimmed values with
  `OrdinalIgnoreCase` and naming both keys in the message, because a copy carries padding and its own
  capitalisation.
- **Why it is the dangerous one.** With equal values the host starts, the read tools keep working, and the audit
  row still records the caller and the reason — but the grant that admits the one unmasking tool is the grant every
  caller already holds. Nothing in a response looks wrong; only the separation D3 asks for is gone. The other
  refusals all fail closed, so they cost a broken service where this one costs the intent, silently.
- **Case and padding are refused too**, even though the identity compares scope strings with
  `StringComparer.Ordinal`: a case-different copy would instead leave `reveal_customer_contact` unreachable — the
  same paste failing the other way — and two grants a deployment means to keep apart should not be spelled as one.
- **Three facts in `McpHttpOptionsTests`.** Equal values are refused with both key names in the message; a copy
  with padding and capitalisation is refused; and the committed shape, `rma:read` beside `rma:support`, still
  starts outside Development, so the check cannot be satisfied by refusing more than it should.
- **The plan and the runbook say so**: P2's `EnsureUsable` sentence lists the new refusal and `docs/mcp.md`'s key
  table says the host stops on an empty support scope *or* one equal to `RequiredScope`.
- **Gate:** `suite` 668 passed, 0 skipped, 0 failed, all gates passed. Mutation, against `McpHttpOptionsTests`
  alone: removing the comparison from `EnsureUsable` leaves the two refusal facts failing with
  "Assert.Throws() Failure: No exception was thrown" while `Distinct_scopes_start_outside_development` and the other
  seven options facts still pass — the check is what the tests detect, not the shape of the tests.

## 2026-11-26 — A refused question is evidence now

- **The trace a refusal never left.** A question the scope guard turns away used to end at a log line and a canned
  sentence: the customer was turned away and the question — the one signal that the corpus has a hole — was
  discarded at the moment it was produced. `TriagePipeline` now records it through `ITriageRefusalLog` after step 0's
  redaction, so the row holds the statement the pipeline would have sent to the model, `[EMAIL_1]` and all, and never
  the identifier it was typed with. The row is truncated to the column's 1000 characters.
- **The record is evidence, not a dependency.** The write is caught and logged; the refusal has already been decided
  when the sink is called, and a database that cannot be reached must not turn a canned refusal into an error page.
  A fact proves it with a sink that throws.
- **`DbAdmin refusals` is the report the rows exist for.** It groups by the guard's reason and the redacted
  statement, counts each, orders most asked first, takes one row more than the bound so it can say the list was cut,
  and counts the whole window separately — so "3 refusal(s), showing 1" cannot be read as a corpus that only
  produced one gap. The statement is cut to 90 characters in the line, with an ellipsis, so a long paste cannot wrap
  a report. It exits 0 whatever it prints, because a refused question is a gap to review, not a fault.
- **The table has a window like the other audit tables.** Five now, not four: `triage_refusals` is pruned at 365 days
  (`prune --triage-refusals`), because a redacted sentence nobody acted on is still someone's sentence. `stats`
  counts it with the others, since the question before a prune is how much the audit tables have accumulated.
- **`AddTriageRefusals`** creates the table with the two indexes the report and the prune both read
  (`at_utc`; `reason, at_utc`), through the model check in the gate rather than a hand-written migration.
- **Five facts in `TriageRefusalTests`**, against the real sink and a migrated PostgreSQL: the stored statement is the
  redacted one, an answered question writes no row, a refusal survives a log that throws, the report ranks and counts
  and reports its own truncation, and an empty window says so instead of printing a bare header. The stats and
  retention tests follow the fifth table rather than being left describing four.
- **Gate:** `suite` 673 passed, 0 skipped, 0 failed, all gates passed. Two mutations, each against
  `TriageRefusalTests` alone: deleting the `RecordRefusalAsync` call from the guard's refusal branch fails
  `A_refused_question_is_stored_with_the_statement_the_pipeline_redacted` (no row to read); reversing the report's
  `OrderByDescending(row => row.Count)` to ascending fails
  `The_report_ranks_what_was_asked_most_and_counts_the_whole_window`. The other four facts pass under both, so it is
  the recording and the ranking being measured, not the tests' shape.

## 2026-11-26 — The read-scope copy is refused where the host builds

- **What was missing.** The equal-scope refusal was in `EnsureUsable` and pinned three ways at the options level, but
  nothing proved the host asks for it: a check that is correct and called nowhere is the shape this one most often
  takes wrong, and `McpHttpHost.Build` is the only caller a deployment has. `A_host_built_with_the_read_scope_as_the_
  support_scope_refuses_to_start` now builds the real host — `--environment=Production`, an https issuer, an
  allow-listed client, and both scopes set to `rma:read` — and asserts the startup throw naming both keys. It never
  starts the host, because the throw happens before anything is bound.
- **Why the configuration earns its own test rather than a review.** With equal values the host comes up, read tools
  keep working, the audit row still records the caller and reason, and every caller who may read masked data may now
  read one record unmasked: the grant D3 keeps separate, merged by a paste. Nothing in a response looks wrong. The
  other refusals fail closed and cost a broken service; this one costs the intent, silently.
- **The docs now say it where someone would look.** `docs/mcp.md`'s opening paragraph lists the read-scope copy beside
  the missing issuer and allow-list, and its `500` row names it with the case-and-padding rule; the README's masking
  paragraph says the transport refuses to start on an empty or equal support scope, and why each is a failure (one
  makes the tool unreachable, the other makes every read caller an unmasker while still looking configured).
- **Gate:** `suite` 674 passed, 0 skipped, 0 failed, all gates passed. Mutation, against the options and host-boot
  facts: deleting the `string.Equals` block from `EnsureUsable` fails
  `A_host_built_with_the_read_scope_as_the_support_scope_refuses_to_start` with "Assert.Throws() Failure: No exception
  was thrown", alongside the two options-level refusal facts; the other seven options facts and the rest of the
  transport suite pass, so the failure is the missing refusal rather than the new test's shape.

## 2026-11-26 — A title or an introduction names a person without a model

- **P3's outstanding half was a name the redactor could not see.** It knew the customer names the caller handed it,
  and no local NER model is configured, so a third party's name typed into a fault description — "Mr Harrison fitted
  the replacement", "my name is Marcus Webb" — reached the model as written. The deterministic half of that job is
  now shipped: `TitledName` and `IntroducedName` in `PiiRedactor`, both gated on a cue so that capital letters
  elsewhere in a sentence are not evidence of a person.
- **The cues.** `Mr`, `Mrs`, `Ms`, `Mx`, `Miss`, `Dr`, `Prof`, `Sir`, `Dame`, `Rev`, with or without the full stop,
  take up to three capitalised words (`Dr Ada Lovelace`, `Mrs Van Der Berg`); `my name is`, `my name's`, `I'm`,
  `I am`, `this is` and `call me` do the same. The cue is matched case-insensitively because people type `i'm`; the
  candidate stays case-sensitive, which is what keeps "I'm still waiting" and "this is urgent" out.
- **The false-positive side is a deny-list, and it is the interesting part.** A cue cannot distinguish "This is
  Windows 11" from "This is Marcus Webb", so a candidate whose first word is an ordinary continuation, a weekday, a
  month, a platform or a fault noun (`Fault`, `Serial`, `Model`, `Order`, `Unit`, …) is left exactly as written. A
  protected value is refused as well, so "the Vertex Widget X1" survives even behind a cue. That is the direction the
  policy wants — a missed name is the failure, a kept product name is the point of the fault.
- **Stability.** The placeholder is keyed by the name itself, so `Mr Harrison`, `I'm Harrison` and a supplied
  customer record all land on the same `[NAME_n]`; the model can still say "the person above".
- **What still needs a model is written down, not assumed.** Plan §1 and P3 now say exactly what the deterministic
  pass does not cover: a name with no cue in front of it ("fitted by Harrison on Tuesday"), a name in another
  script, a name spelled like an unlisted product, and recall beyond the honourifics listed. Each is a false
  negative, and none of them is something the deny-list makes worse.
- **Gate:** `suite` 682 passed, 0 skipped, 0 failed, all gates passed. Two mutations against `PiiRedactorTests`:
  deleting both `RedactNamePass` calls fails five facts (title, introduction, stability, serial-in-introduction,
  detection) with the placeholder assertions, while the product, capitalised-word and ordinary-word facts keep
  passing — they assert an absence the mutation cannot create; replacing `return !NotAName.Contains(first);` with
  `return true;` fails `A_product_name_is_not_a_person_even_after_a_cue` and the detection fact, and nothing else.

## 2026-11-26 — The docs' numbers, checked against the code

- **Two counts had drifted, both by one commit's worth of added rows and tools.** README said a bare `prune` names
  "all four" audit tables; there are five since `triage_refusals` joined them, and `DbAdmin prune` has five flags.
  plan.md's P1 status said budgets sit "inside each of the four tools"; the server publishes ten. Both now say the
  number the code has.
- **What else was measured rather than assumed.** Tools: the ten `McpServerTool` names in
  `src/AIEnabledRma.Mcp/Tools` match README's table, plan §1's list and docs/mcp.md's "ten tools" name for name.
  Articles: nineteen under `knowledge-base/` plus its README, which is what plan §1 says. Tables: the retention
  table's five names (`mcp_tool_calls`, `operator_actions`, `review_items`, `webhook_events`, `triage_refusals`) are
  the five the pruner and `stats` know, and the windows (90/730/90/90/365 days) match `RetentionPolicy.Default`.
  Budgets: 60 calls a minute and 200 customer lookups a day match `McpBudgetOptions`. Ports: 5432, 5080, 8080, 11434
  and 5173 all match compose, the Dockerfiles and the realm. Evaluation sets: 23 triage cases and 48 retrieval cases
  (forty answerable, which is what README's "forty questions with the articles that would answer them" counts), and
  the three floors 0.9/0.8/0.32 match the file. Timers (01:20, 02:40, 03:17), backup retention (14 days), the
  six-hour reconcile window and the 26-hour sweep staleness all match their scripts and options.
- **Left as history on purpose.** plan.md's header records "190 passed and 9 skipped" and "Updated 2026-11-15 …
  335 passed" as dated snapshots, and each workstream's "Suite: N passed" is the count on the day that item shipped;
  rewriting them to today's 682 would attach the current number to a date it was not measured on.
- **One inconsistency not fixed, because neither side is a measurement I can trust.** README's mutation sample says
  `survivors: 102 (budget 102)` while `mutation/baseline.json` carries 9999, and the PiiRedactor change added mutants
  after whatever run produced 168/102, so neither number can be restated without a fresh `scripts/mutation.sh` run.
- **Gate:** docs only, so the doc-reading tests rather than the whole suite: `ToolDocumentationTests`,
  `ProductionPackReadinessTests`, `GateScriptTests`, `MutationGateTests`, `DevelopmentComposeTests` — 46 passed,
  0 skipped, 0 failed. No test pins the two corrected numbers; they are prose, and a guard for them would have to
  agree with the docs' word for each count rather than only with the code's.

## 2026-11-26 — The support-scope refusal is in the failure table with its own words

- **The table said the cause but not the message.** `docs/mcp.md`'s "When it says no" row listed "a support scope
  equal to `RequiredScope`" among the things `EnsureUsable` refuses, which is true and useless to an operator who
  has a stack trace: the host dies before it listens, so there is no status code to match on and the only clue is
  the exception text. The new row is the one that text belongs to — `InvalidOperationException` at startup, exit
  non-zero — and it quotes the guard's sentence verbatim, then the fix.
- **The fix is written as the thing to change, not as the rule to remember.** Set `Mcp:Http:SupportScope`
  (`Mcp__Http__SupportScope` in compose) to a grant no read caller holds — `rma:support` in the committed realm —
  and restart. The row also says that case and padding do not make the two values different, because the copy that
  causes this usually carries both.
- **The generic `500` row no longer claims this one.** It keeps the refresh of the other preconditions; the
  equal-scope refusal moved to the row that can name its exception, so a reader is not told to look for a 500 that
  never happens.
- **A fact holds the quote to the guard.** `The_runbook_quotes_the_support_scope_refusal_an_operator_would_see`
  builds the options that trip the check, throws, and requires `docs/mcp.md` to contain the message as a whole
  string. Substring-matching on `SupportScope` would pass while the sentence an operator searches for is absent, so
  this compares the message itself — which means editing the guard's wording fails the test until the runbook moves
  with it.
- **Gate:** `suite` 683 passed, 0 skipped, 0 failed, all gates passed. Mutation: changing the quoted sentence in the
  runbook from "its own scope" to "a scope" fails the new fact alone with the message in its failure output, while
  the rest of `ToolDocumentationTests` passes.

## 2026-11-27 — The refusal sink is checked where the host registers it

- **The failure only a booted host can show.** `TriagePipeline` takes `ITriageRefusalLog` as an optional constructor
  argument, and the container hands that parameter its `null` default when no sink is registered. So deleting
  `AddScoped<ITriageRefusalLog, EfTriageRefusalLog>` from `Program.cs` leaves the host starting, the guard refusing,
  the customer receiving the canned sentence, and every refusal dropped: nothing in a response or a log line changes.
  `The_web_host_writes_the_refusal_through_the_sink_it_registers` resolves `ITriageService` from the booted Web host
  against a migrated throwaway database, drives an off-topic sentence through the shipped corpus and guard, and reads
  the row back from `triage_refusals` through a separate context.
- **Why the pipeline's own facts cannot cover it.** The other five in `TriageRefusalTests` pass a sink in, so they
  measure the pipeline's recording and redaction and cannot see a registration that is missing — and the wiring is
  precisely the part that fails silently. The row is the only observable difference between a host that records
  refusals and one that drops them.
- **The fixture registers nothing.** The host factory overrides the connection string and the three settings a host
  needs to start outside a deployed environment (Testing, the fake gateway's opt-in, the operator key) and supplies no
  sink of its own, so the assertion is about `Program`'s registration rather than the fixture's.
- **Gate:** `suite` 684 passed, 0 skipped, 0 failed, all gates passed. Mutation: deleting
  `builder.Services.AddScoped<ITriageRefusalLog, EfTriageRefusalLog>();` from `Program.cs` fails
  `The_web_host_writes_the_refusal_through_the_sink_it_registers` with "0 refusal row(s) in triage_refusals. A
  pipeline whose log is not registered still refuses and still answers the customer…", while the class's other five
  facts — including the one that asserts a refusal is stored — still pass.

## 2026-11-27 — The no-op refusal log nothing registered

- **What went.** `NoTriageRefusalLog` was the "host with nowhere to write" sink, and nothing bound it: the Web host
  registers `EfTriageRefusalLog`, no other host registers one at all, and no test constructed it. It existed to stand
  in for an argument's default, and the argument already has one — `ITriageRefusalLog? refusalLog = null` — so the
  container supplies `null` and the pipeline's early return does exactly what the no-op's `Task.CompletedTask` did,
  with one fewer type to keep in sync when the interface grows.
- **Why the default is the right answer rather than a convenience.** A process with no database (a unit test, a host
  that has not been given a connection) still refuses and still answers the customer; the refusal is decided before
  the write, and a missing sink is the same case as a sink that throws. `ITriageRefusalLog` keeps its one production
  implementation in `AIEnabledRma.Data`.
- **No new fact, and why that is not an omission.** The path the deleted type covered is already asserted: every
  fact in `TriagePipelineTests` builds the pipeline without the argument — `Build` supplies seven of the eight
  constructor parameters — so `An_out_of_domain_question_never_reaches_the_model` and
  `A_session_with_no_devices_refuses` both take the refusal through the null branch and would fail if that branch
  stopped being supported. A fact written against the deleted class by name would duplicate one of them and could not
  fail if the class were added back.
- **Gate:** `suite` 684 passed, 0 skipped, 0 failed, all gates passed. No mutation: deleting an unreferenced type
  leaves no behaviour to mutate, and the two facts above already fail if the null-log branch grows an exception.
  The first run of the gate in this session failed one unrelated fact, `TrustedProxyTests`'
  `Each_customer_behind_a_trusted_proxy_gets_their_own_allowance`, on `ArticleSanitizer`'s 250 ms regex timeout while
  the corpus loader parsed an article during a host boot; the rerun passed it and nothing in this change touches the
  loader. The flake is recorded here rather than dropped, because a timeout under parallel host boots is a real
  property of that budget.

## 2026-11-27 — The refusal row is stamped by the flow's clock

- **The one date a test could not choose.** `TriagePipeline` stamped a refusal with `DateTimeOffset.UtcNow`, so the
  row's `at_utc` was the only date in the system outside `IClock`. The pipeline now takes the clock the rest of the
  flow already reads and stamps `clock.UtcNow`. The parameter is required rather than optional: a pipeline with no
  clock has no defensible answer, and a default of `DateTimeOffset.UtcNow` would put the wall clock back in through
  the seam it was meant to go through.
- **What it buys, in the fact that now exists.** `A_refusal_is_stamped_by_the_clock_the_flow_reads` gives the
  pipeline a clock frozen at midnight thirty days back, drives a refusal through the real guard and EF sink, asserts
  the row's `at_utc` is that instant, then reads it through `TriageRefusalReport` twice: absent from a seven-day
  window, present in a sixty-day one. Before this, a fact about the window had to seed its own rows, because the
  pipeline's own rows always landed at "now".
- **Every construction site names a clock.** `TriagePipelineTests` and `KnowledgeBaseHardeningTests` pass
  `FakeClock`, the golden-set harness passes `SystemClock`, and `TriageRefusalTests.Build` defaults to a `FakeClock`
  at now so the existing freshness assertion keeps its meaning. plan.md's refusal paragraph now says the row carries
  the instant `IClock` reports.
- **Gate:** `suite` 685 passed, 0 skipped, 0 failed, all gates passed. Mutations: reverting the line to
  `DateTimeOffset.UtcNow` does not build — `CS9113`, "Parameter 'clock' is unread", under `-warnaserror`, so an
  unused seam cannot land at all — and the compiling mutant `clock.UtcNow.AddMinutes(1)` fails
  `A_refusal_is_stamped_by_the_clock_the_flow_reads` on the exact instant while the other six facts in
  `TriageRefusalTests` pass, including the five-minute freshness assertion that a one-minute drift stays inside.

## 2026-11-27 — The startup preconditions are proven where a deployment hits them

- **Four refusals had only an options-level fact.** `EnsureUsable` refuses an empty client allow-list, a wildcard
  origin, an http issuer outside Development and a path without its leading slash, and each was pinned by calling it
  directly. That proves the check and not the wiring: `McpHttpHost.Build` is the only caller a deployment has, and
  `A_host_with_an_unusable_http_section_refuses_to_start` now builds the real host for each of the four in
  Production with everything else valid, so the throw is the one under test and the message is the one an operator
  would see under a bare `InvalidOperationException`.
- **Each row is the shape a deployment actually writes.** The empty allow-list row sets no `AllowedClientIds` at
  all, which is the default a copied section carries; the wildcard row lists `*` beside a real client; the http
  issuer row replaces the https issuer; the bad path row drops the slash from `mcp`. Each assertion names the
  setting and the message, and `Mcp:Http` with them, so a refusal for a different reason cannot pass as this one.
- **Why a theory rather than four facts.** The four differ only in overrides and expected fragment, and the base set
  they build from is written once in `Production(...)`; a copy per fact would be four chances for the "everything
  else valid" half to drift, which is the half that makes the message the one under test. The host is never started,
  because the throw happens while it is being built and before anything is bound.
- **Gate:** `suite` 689 passed, 0 skipped, 0 failed, all gates passed. Mutations, both against
  `McpHttpTransportTests`: deleting `http.EnsureUsable(...)` from `McpHttpHost.Build` fails the four new rows and
  `A_host_built_with_the_read_scope_as_the_support_scope_refuses_to_start` with "Assert.Throws() Failure: No
  exception was thrown", while the other eighteen facts in the class pass; deleting only the `AllowedClientIds`
  block from `EnsureUsable` fails the empty-allow-list row alone, so each row measures its own precondition rather
  than a shared earlier failure.

## 2026-11-27 — A name word can carry an internal capital or an apostrophe

- **What the pattern could not spell.** `NameWord` was one `[A-Z][a-z]+` with an optional `[-'][A-Za-z]+` tail, so
  `McDonald` (a capital mid-word) and `O'Brien` (a lone capital before the apostrophe, with no lowercase run after
  it) never matched: the boundary check after the partial word failed, and the name was left exactly as typed. The
  word is now three shapes — a plain word, one with an internal capital (`McDonald`, `MacLeod`, `DeVries`), and one
  leading with a single capital before its apostrophe (`O'Brien`, `D'Angelo`) — each taking the same
  hyphen-or-apostrophe tail, so `Anne-Marie` and `O'Brien` are one word rather than a word and the fragment beside
  it. The typographic apostrophe is accepted as well as the straight one, because a phone keyboard produces the
  first.
- **Why the group and the tail are load-bearing.** The constant is concatenated into two cue patterns; an ungrouped
  alternation would have bound the words that follow a name to its last branch only, which is how a two-word name
  quietly becomes one. A pattern that stopped at `Anne-Marie` would have left the surname as typed, which reads as
  redacted and is worse than leaving both.
- **The narrow side is unchanged.** A cue is still required and the deny-list still decides: a capitalised product,
  platform, weekday or sentence continuation after a cue is left alone, and so is a protected value — what
  `A_product_name_is_not_a_person_even_after_a_cue` and `An_introduction_cue_in_front_of_an_ordinary_word_names_nobody`
  keep asserting.
- **Gate:** `suite` 690 passed, 0 skipped, 0 failed, all gates passed. Mutation: restoring `NameWord` to the old
  single run fails `A_name_with_an_internal_capital_or_an_apostrophe_is_redacted` and only that fact; the product,
  deny-list, stability and serial facts in `PiiRedactorTests` pass under it, so the new spellings are what the new
  fact measures rather than the pass's shape. plan.md's P3 paragraph now names the internal capital and the
  apostrophe beside the cues.

## 2026-11-27 — The deny-list is platforms and fault nouns now

- **Most of the list existed for one cue.** `NotAName` carried the sentence continuations ("Not", "Sorry",
  "Still", "Afraid", …), the weekdays and the months — more than half its entries — and almost all of them only
  ever matched a capitalised word after "this is", because after "my name is", "I'm" or "call me" a capitalised
  product is not something people write. The list is now the two kinds that do that work: platforms, vendors and
  standards (`Windows` … `PDF`), and the fault nouns a description is written in (`Fault`, `Serial`, `Model`, …).
- **Why the cue stayed and the entries went.** Dropping "this is" would have emptied the list completely, and it
  keeps `A_product_name_is_not_a_person_even_after_a_cue` passing — measured, not assumed: with the cue removed the
  pass never fires on "This is Windows 11", so that fact can no longer tell a kept product from a redacted one. The
  cue is also what catches "This is Marcus Webb", and a missed name is the failure this pass exists to prevent.
- **The price is asserted rather than left to be discovered.** A capitalised continuation after a cue is now
  masked: "I'm Sorry for the delay" becomes "[NAME_1] for the delay".
  `A_capitalised_continuation_after_a_cue_is_masked_rather_than_kept` pins both halves — the introduction still
  redacts, the continuation is now a placeholder — so the trade is visible in the suite instead of arriving as a
  surprise. plan.md's P3 paragraph names the two kinds the list holds and says the continuations were removed.
- **Gate:** `suite` 691 passed, 0 skipped, 0 failed, all gates passed. Mutations against `PiiRedactorTests`: putting
  "Sorry" back in the list fails the new fact alone (17 of 18 pass); removing "this is" from the cue also fails
  the new fact alone, and `A_product_name_is_not_a_person_even_after_a_cue` passes under it — the measurement behind
  keeping the cue and trimming the list instead.

## 2026-11-30 — Review against the plan: a null-shaped reply, a region lost at the chooser, and the gate's own build

- **The pushed tree did not build under the gate it ships.** `HealthProbeTests.Answering` discarded the count from
  `stream.ReadAsync(request)`. `dotnet test` runs that as a warning; `scripts/verify-all.sh suite` and
  `.github/workflows/ci.yml` both build with `-warnaserror`, so `50b1a73` — the RAG readiness commit, already on
  `origin/main` — fails CI at the build step before a single test runs. The count is kept and a client that sent
  nothing is answered by closing, which is what the fixture already meant. Found by running the gate rather than the
  focused tests, which is the only thing that applies `-warnaserror`.
- **A model reply that sends a required member as `null` threw instead of failing closed.** `ParseVerdict` accepted
  `"summary": null`, `"steps": null`, `"article_ids": null` and `"steps": [null]` as the agreed shape — System.Text.Json
  assigns null over the record's default — and the first pass to read the member threw a NullReferenceException inside
  `VerifyAndClamp`: a 500 where the design promises the fail-closed fallback. `ParseVerdict` now returns null for each
  of those, the same path as output that is not JSON.
  `A_reply_whose_required_member_is_null_fails_closed_rather_than_throwing` pins all four shapes.
- **The region a visitor typed was dropped when the wizard sent them through the chooser.** `RmaPolicyEvaluator` reads
  `RegionCode`, and `RmaPolicy:HumanReviewOnlyRegions` escalates the return to a person; the chooser is the middle of
  one submission. `Start` carried the identifiers and the offer onward, and `ChooseCustomer` neither posted the region
  nor handed one to `StartAsync`, so a return from a review-only region was created as though no region had been
  named. The region now travels with the offer and is passed to the policy.
  `The_region_a_visitor_typed_survives_the_chooser` drives Start → chooser → `ChooseCustomer` with
  `HumanReviewOnlyRegions:0 = ZZ` and asserts one review item and no new return.
- **The name pass is measured over the shipped corpus now.** The cost of the P3 trim — a capitalised continuation
  after a cue is masked — was recorded in a unit test, but nothing said what the pass does to the nineteen articles a
  prompt is actually built from. `The_redactor_leaves_the_shipped_articles_as_they_are_written` redacts every article
  with a session of its own, asserts the text comes back unchanged, and redacts a control sentence
  (`This is Marcus Webb, my email is …`) that must change, so a redactor that stopped matching cannot make the zero
  vacuous. The corpus today: 19 articles, 0 redactions.
- **Found and left alone, because the fix is a measurement and not an edit:** `mutation/baseline.json` holds `9999`
  for both budgets, so `scripts/mutation.sh` cannot fail on survivors, while the README prints `102 (budget 102)`. A
  budget copied from that sample would be a number nobody measured; the honest fix is a full mutation run recorded in
  a new entry.
- **Gate:** `suite` 704 passed, 0 failed, 0 skipped, `all requested gates passed` — run on a copy of `ecb00f7` with
  this change's files laid over it, because the working tree also carries the owner's in-progress `BuildRevision`
  move, which this change does not touch. Mutations: removing the null-member guard fails exactly the four new theory
  rows (28 of 32 pipeline facts still pass); dropping `RegionCode` from `ChooseCustomer` fails the new wizard fact
  alone.

## 2026-11-30 — The name pass measured over the shipped corpus: 19 articles, nothing redacted

- **What was measured.** The redactor's name pass was run over the body of every shipped article — all nineteen under
  `knowledge-base/` — through the real `KnowledgeBaseLoader`, in a throwaway copy of the tree with a temporary xUnit
  fact. This is the question P3's trim cannot answer from a unit test: does a cue written for a customer's sentence
  redact the prose of a product manual?
- **The answer is no.** 19 articles, 0 lines changed, 0 placeholders: the corpus comes back exactly as written, and
  the pass never fired on a heading, a product word or a sentence in the articles.
- **What the run covered: bodies only.** The temporary fact redacted `article.Body`; the front-matter
  `title:` line never went through the redactor, so the zero above says nothing about titles. The prompt carries
  the title on its own `TITLE:` line, so the fact now redacts both and names the article and the part that
  changed (`TITLE:` or `body:`): the nineteen titles come back unchanged like the bodies, and naming a person in
  one article's title with its reviewed hash re-signed fails it as `kb-0005 … TITLE: NAME=1`.
- **The zero is the corpus, not a dead harness.** The same session redacted the control sentence "Mr McDonald" to
  `[NAME_1]`, so the pass was live while the articles went through it.
- **Why it passes that way.** The corpus holds 13 cue occurrences and every one is `this is` followed by a lowercase
  word — "this is the…", "this is not…". `NameWord` requires a capital, so a cue with no capitalised name after it
  reads as a sentence rather than an introduction. The corpus has no honourifics, no `I'm`, `my name is` or
  `call me`, and no capitalised continuation after a cue.
- **The risk that remains, stated rather than assumed.** An article that later writes "This is Marcus Webb" is
  redacted (correctly), and one that writes "This is Still not working" loses the word (the price the trim records).
  That is why this measurement is also a fact: `The_redactor_leaves_the_shipped_articles_as_they_are_written`
  redacts the same corpus in the suite, with the control, so an article that starts losing text fails a test.
- **Gate:** the measurement changed no repository file; it ran in a tree copy that was deleted afterwards, and the
  fact that pins it is part of the `suite` run recorded in the entry above (704 passed, 0 failed, 0 skipped).

## 2026-11-30 — The mutation budget has to be a measurement, and the run that was never possible

- **The sentinel is refused now, before anything runs.** `mutation/baseline.json` held `9999` for both budgets, which
  is larger than every mutant either project can produce, so `scripts/mutation.sh` compared a real count against a
  number nothing could exceed: the nightly job reported a pass without a measurement behind it, and the README printed
  `102 (budget 102)` from a run nobody can find. The file now has to record the date it was measured (`measured`), the
  mutant total the budgets were taken against (`mutants`), and two integer budgets, and a budget larger than that total
  is refused as the placeholder it is. The check runs where the file is first read, so an unmeasured baseline costs a
  second rather than a mutation run, and the run prints the counts beside the budgets and the total it compared them
  with.
- **Pinned both ways.** `A_budget_that_was_never_measured_is_refused_before_it_is_compared` asserts the three refusals
  exist and, the part that matters, that they come before the comparisons they guard — a check placed after the
  comparison cannot stop a pass. Measured: with the sentinel in place the script exits 1 in under a second
  (`does not record the mutant total ... a placeholder, not a budget`) without starting a container; with a file that
  records a date and a total it gets past the check and starts the run. The README no longer prints budgets nobody
  measured; it states the rule instead.
- **The measurement was attempted twice and did not complete, which is why the file is still unmeasured.** The first
  run (both projects, over the Windows bind mount) spent an hour without writing a report: `ps` inside the container
  showed five orphaned `AIEnabledRma.Tests` hosts 25–31 minutes old, so the mutants whose tests hang rather than fail
  leave their process tree behind when Stryker's timeout kills the runner, and each orphan kept burning CPU; a single
  incremental build of the test project over the bind mount measured 7 minutes. A privacy-only run over the same mount
  also reached no report after twenty minutes. A third attempt copied the tree into the container so the build ran on a
  native file system — analysis dropped from minutes per project to seconds, and test processes churned at one to two
  seconds each — and it still had not written a report when it was stopped.
- **So the budget stays a sentinel on purpose, and the nightly is red until it does not.** Recording a number from
  those partial runs would be the thing this change exists to prevent: a budget that no completed run produced. The
  next step is a completed `scripts/mutation.sh` on a file system where the build is not the cost and where a hung test
  is killed with its children, then `measured`, `mutants`, `survivors` and `noCoverage` recorded from its report.
- **Gate:** `MutationGateTests`, `GateScriptTests` and `PlanDocumentTests` pass (27 facts); the refusal was exercised
  against the committed file and against a measured one, and no container was created by the refused run.

## 2026-12-01 — The mutation gate completes, and runs the original code

- **What the run produced.** The privacy project finished in eighteen minutes, in a container working on its own
  file system rather than the Windows bind mount, with a watchdog for the test hosts Stryker's timeout leaves behind:
  178 mutants created, 3 compile errors, 17 ignored by the block filter, **158 tested, 158 survived, 0 killed,
  0 no-coverage, mutation score 0.00 %**. The JSON report has no `killedBy` on any mutant.
- **That zero is the harness, not the redactor.** Two measurements say so. Rebuilding `AIEnabledRma.Privacy` with
  `"EMAIL"` changed to `"MAIL"` and running the gate's own test filter leaves 21 of 21 green, because the test bin
  still holds the old assembly; rebuilding the test project makes 5 of those tests fail, so the suite does catch that
  change. Mutant 75 in the report is exactly that `"EMAIL"` → `""` mutation, and running the instrumented test bin with
  the active-mutation variable set for it (`ActiveMutation=75`) again leaves 21 of 21 green. The instrumented assembly
  carries Stryker's coverage relay and its namespace, and no activation channel at all — the mutated code is not what
  the tests execute.
- **So the budget stays unmeasured.** Writing 158 survivors into `mutation/baseline.json` would be the defect this gate
  exists to stop, made permanent: 158 is every mutant the run tested, so no later run could ever exceed it and the
  nightly could never fail again. A budget has to come from a run that kills something.
- **What has to happen first.** Make the harness apply a mutation the suite can see — Stryker 5.1's switching does not
  activate for this test project, whether from its configuration or its version — and prove it by killing one mutant
  before any number is recorded. The domain project carries the second problem: its filtered suite includes the
  live-PostgreSQL operations tests, so a mutant there costs minutes rather than seconds.
- **Gate:** the mutation-gate facts still pass (`MutationGateTests`, `GateScriptTests`, `PlanDocumentTests`), the run's
  report and container were deleted afterwards, and this entry changed no repository file but itself.

## 2026-12-01 — The title half of the corpus fact is pinned by its own mutation

- **The fact measures titles as well as bodies, and the mutation that says so is inside it.** One real article's
  title is prefixed with "Mr Harrison" and travels through the same loop as the nineteen shipped articles, because a
  control that sits outside the loop proves the redactor works and not that the loop redacts titles. The loop has to
  report exactly one change — that article, `TITLE:`, `NAME=1` — and none for the corpus.
- **Both directions measured.** As written the fact passes (1 passed). With the loop's title line deleted it fails
  with "the corpus has to come back as it was written, and the mutated title has to be the one change, reported
  against TITLE:" — so a loop that stopped redacting titles is red rather than quietly green.
- **Gate:** `The_redactor_leaves_the_shipped_articles_as_they_are_written` passes in a `193437b` copy of the tree with
  this file; the removed-title-line variant fails. The shipped corpus is unmodified.

## 2026-12-01 — Review against plan: the suite is green, one seam disagreed with the plan, one gate cannot pass

- **The baseline was measured, not remembered.** `scripts/verify-all.sh suite` on an export of `97c5016` — restore
  `--locked-mode`, build `-warnaserror`, the EF model check, the suite against a throwaway PostgreSQL, the skip guard
  and the vulnerability audit — reported **705 tests, 0 skipped**, "no vulnerable packages" and `all requested gates
  passed`. No fact carries `Skip`.
- **What was reviewed:** the MCP data surface (projection, the unmask grant, the guard, both transports), the wizard's
  capability handling (no-store, expiry, rate limits, antiforgery), `/health` and its operator key, the RAG admin gate,
  Operator sign-in including the dev path, the triage pipeline's redaction order, the Stripe webhook path, the EF
  migrations, the compose bindings, and the gate scripts.
- **Fixed: the tool server read warranty from the wall clock.** `find_device` asked the repository for "today" as
  `DateTime.UtcNow` while the wizard asks `IClock`, so one unit could be in warranty on the wizard and out of it on
  the tool server on the same day, and the demo's fixed date (`Demo:Today`) moved only the wizard. `DeviceLookupTools`
  takes `IClock`, `AddRmaMcpServices` registers `SystemClock`, and `The_warranty_date_comes_from_the_injected_clock`
  pins the date the repository is asked about — the fake records it, because a fake that recomputed warranty would
  agree with whatever it was handed. Mutation: restoring `DateTime.UtcNow` fails that fact and nothing else. 69 MCP
  facts pass, 0 skipped.
- **Fixed: two statements that were not true.** `mutation.yml` carried `timeout-minutes: 120` under a comment calling
  it four hours; the comment now says two. The README's mutation section read as though the nightly passes; it now says
  the committed budget is unmeasured, why the last completed run's numbers could not be written down, and that the job
  is red until a run kills something and records its counts.
- **Open, and the owner's to decide (left unchanged):** plan.md §2 still presents F1–F6 as findings without the
  "Resolved" status F7 carries, although P1/P2/P3/P8 shipped them and their tests exist; §1's baseline line (190
  passed, 9 skipped) and the 2026-11-15 update (335) are stale beside today's 705. The mutation harness (same date,
  above) is the only gate here that cannot currently pass, and its cause — mutants never reaching the tests — is a
  decision about the tool rather than a one-line fix.
- **Gate:** build 0 warnings and 0 errors under `-warnaserror`; `Mcp|GateScriptTests|CiWorkflowTests|PlanDocumentTests`
  reports **94 passed, 0 failed, 0 skipped**; the full suite on the same base commit reports 705 passed, 0 skipped.
## 2026-12-01 — plan.md §2 closes F1–F6 and §1 states today's baseline

- **The review findings now read as they stand.** F1–F6 carry the `Resolved.` status F7 already had, and each
  names the facts that would fail if the behaviour regressed: `McpCustomerToolTests` and `EfToolAuditSinkTests`
  with `McpToolGuardTests`/`McpSharedBudgetTests` for F1, `RagAdminGateTests` and `RagAdminEndpointTests` for F2,
  `TriagePipelineTests.No_planted_customer_value_reaches_the_model` with `PiiRedactorTests` for F3,
  `KnowledgeBaseHardeningTests` for F4, `WizardPrivacyTests` and the wizard's rate-limit and expiry facts for F5,
  and `AiProviderRegistrationTests` for F6. F3's row keeps the caveat that it is proven against a fake
  `IChatModel`, and F4's keeps P4's outstanding corpus review, so closing the finding does not overstate either.
- **§1 states the measured baseline instead of the review day's.** The top line now reads 705 passed, 0 skipped
  from `scripts/verify-all.sh suite` (the commands CI runs) on 2026-12-01, with the 190/9 figure kept as what the
  review day saw; the 2026-11-15 sentence says "was at 335" rather than claiming that count today.
- **Gate:** every test named in the new §2 rows was checked by name against `tests/`, and the file was read back
  to confirm the six rows and the baseline paragraph changed and nothing else. This change touches `plan.md` and
  this entry only, so the last measured gate still describes the code: `scripts/verify-all.sh suite` on `97c5016`
  reported 705 passed, 0 skipped. `PlanDocumentTests` reads §0's pointer table, which was not touched, and no fact
  reads §2's prose.

## 2026-12-01 — Mutation testing can kill a mutant; the runner was why it never could

- **Why every mutant survived.** xUnit v3 runs each test session in its own process, outside the VSTest host, and
  Stryker's VsTest path carries the active mutant in an in-proc collector injected into the runsettings. With this
  adapter that collector never correlates a test case: the per-mutant run is told `tests=""`, the mutant is never
  activated, and the tests execute the pristine assembly. That is exactly the shape the earlier privacy run had — 158
  tested, 158 survived, `killedBy` empty — while the same `"EMAIL"` edit compiled into the source failed five tests.
  Upstream confirms it: stryker-net #3117 ("Stryker cannot work at all with xUnitV3") and #3920 (0 kills on .NET 10 +
  xUnit v3 under VsTest, where the maintainer points at #3117). Turning coverage analysis off does not help, as the
  earlier run and #3920 both show: the collector carries activation as well as coverage.
- **What activates instead.** The MTP runner talks to the xUnit v3 test app directly and hands the active mutant
  through its mutant-control file. Probed on the privacy project only, in a throwaway copy of the tree: `test-runner:
  mtp`, `concurrency: 1`, `mutation-level: Basic`, `coverage-analysis: off`, the same test filter. 21 tests found
  (5.1.0 applies the filter itself to an app without `--filter`), 68 mutants created, 1 compile error, 11 ignored,
  **56 tested: 33 killed, 23 survived, 0 timed out, 0 no-coverage, score 58.93 %**, with `killedBy` naming real
  tests. The VsTest path killed 0 of 158 on the same file.
- **Concurrency is one, deliberately.** Stryker 5.x misattributes results when several MTP sessions run at once
  (#3832): killed mutants come back as survivors, varying between runs on unchanged code, so a budget counted at
  concurrency 2 could move without a source change. The cost is a single-threaded run; the probe took about 2.5 s per
  mutant after a one-time build.
- **Both configs say so**, and `The_runner_that_can_activate_a_mutant_is_the_one_configured` pins `test-runner: mtp`
  and `concurrency: 1` for each, because dropping the key would silently restore 0 kills. The comment beside
  `coverage-analysis` now names the xUnit v3 process isolation instead of the container. Stryker 5.2.0 exists; the
  measurement is 5.1.0, so the pin was left alone rather than moved on an unmeasured version.
- **No budget was written.** `mutation/baseline.json` still holds the sentinels: the probe was a Basic-level run of
  one project, not the Standard-level two-project run a budget has to come from, and the domain project keeps its own
  live-PostgreSQL cost — same runner, same test project, but its mutants were not measured here.
- **Gate:** the probe wrote its own JSON report, which holds the counts above; `MutationGateTests` reports **12 passed,
  0 failed** in the SDK container, the two new runner cases included, and both configs parse with `runner=mtp`,
  `concurrency=1`, `coverage=off`.

## 2026-12-01 — Review close-out: every finding closed, and the mutation budget that could not be written

- **§2 has no open finding.** F8 is fixed — the development pack publishes PostgreSQL on
  `127.0.0.1:${POSTGRES_PORT:-5432}:5432`, and Keycloak, Ollama and the tool server carry the same loopback
  binding — and F9 is fixed by `ci.yml`'s locked restore, `-warnaserror` build, skip guard and vulnerability audit
  with nine committed `packages.lock.json`. Both rows now read `Resolved.` like F1–F7, and the table's remaining
  severity column no longer describes work.
- **What the review says is left.** Every §5 workstream is shipped, `scripts/verify-all.sh suite` last reported 705
  passed and 0 skipped, `scripts/verify-auth.sh` 84 checks with none failed, and `scripts/verify-compose.sh` passes.
  Everything remaining is a measurement or an owner-supplied credential: the mutation budgets, P4's real corpus
  review, P7's real-provider eval, P6's Dataverse tenant, P9's Stripe account, and P3's optional local name model.
  `plan.md` §9 lists all six with what closes each and the order to take them in.
- **Mutation, first full run: every testable mutant killed.** Standard level through the MTP runner at concurrency 1,
  using the committed config: 178 mutants, **158 killed, 0 survived, 0 never executed**, 17 removed by the block
  filter, 3 compile errors, 13 m 52 s, and every kill carries `killedBy`. One reporting trap is worth knowing:
  Stryker 5.1's console table shows a "survived" figure that counts the ignored mutants and compile errors (20 in
  this run), so the console and the JSON disagree while the score stays 100.00 %. The gate counts the JSON.
- **Mutation, second run: identical inputs, different answer.** `MUTATION_PROJECTS=privacy scripts/mutation.sh` on
  the same tree, same config, same container image produced **79 killed, 67 surviving, 12 timing out** of the same
  178 mutants. A runner that activates the mutant it is running only part of the time produces both results, so
  neither is a measurement. The budget I had just written from the first run was withdrawn in the same session:
  `mutation/baseline.json` records no measurement, `measured` is empty with it, and the script refuses every project
  by name. The next experiment is a debug-verbosity run that checks, per mutant, whether the test process was told
  an id at all — the MTP activation hand-off to the reused test host is the first suspect, since the hand-off is a
  file the host reads between sessions.
- **The budget is per project now**, in the script as well as the file: one pair of numbers could not say which
  project produced it, and a project with no entry is refused before a container starts. The three refusals were
  measured: no date, no entry for the requested project, and a budget larger than the total its run recorded — each
  exit 1 in under a second, naming the field, with no container created.
- **Gate:** `MutationGateTests` and `PlanDocumentTests` report **13 passed, 0 failed** in the SDK container; the
  three budget refusals were exercised against edited baseline files and restored; `plan.md` §2 shows 9 of 9 rows
  `Resolved.` and §9 is present; the suite itself was last measured at 705 passed, 0 skipped and was not re-run for
  a change that touches a shell script, two JSON documents, the README and two markdown files.


## 2026-12-02 — The mutation disagreement was concurrency, not the mutant hand-off

- **The hand-off measured correct.** The MTP runner publishes the active mutant as a 4-byte file-backed
  map named by `STRYKER_MUTANT_FILE`, and the injected `MutantControl` reads that id on every `IsActive`
  call instead of caching a session's id (the 5.1.0 source). A probe test added to a throwaway copy
  recorded, per test session, that file's id, the `ActiveMutant` the injected control had read from it,
  the process id and the process start time. At concurrency 1 the runner's debug log and the probe agreed
  on all 158 mutant sessions: one distinct id each, in run order, 48 of them static-initialiser mutants.
  At concurrency 2, two hosts each read their own control file, and the control's cached id matched it in
  all 10 sessions recorded before that diagnostic was stopped. The instrumented run was not repeated a
  third time because the Docker VM (4 GB, with another project's container holding 1.4 GB) failed its
  build twice with `Cannot allocate memory`, which is why the measured runs below use a warm single-node
  build.
- **The split is the concurrency-2 shape.** `git diff` shows the committed configs carry
  `concurrency: 2`; the fix in the tree carries 1. Stryker 5.x misattributes kills when several MTP
  sessions run at once (stryker-net #3832 — 336 killed at concurrency 1 against 183 killed and 154
  surviving at 2 in the reporter's numbers), and the failing run here was 79 killed, 67 surviving and
  12 timing out: 50 % of 158, where concurrency 1 kills all 158. So the earlier second run points at the
  runner setting, not at a test host that was never told which mutant to run.
- **Two runs now agree.** On a clean copy of the tree, the committed config and a live PostgreSQL on the
  run's network: 178 mutants, **158 killed, 0 surviving, 0 never executed**, 17 removed by the block
  filter and 3 compile errors, in 12 m 52 s and 5 m 47 s. Comparing the two JSON reports by mutant id,
  status and `killedBy` found **0 differences**, so the second run is not merely the same total.
- **The budget is written from those two runs.** `mutation/baseline.json` records `privacy` with 178
  mutants and budgets of 0 survivors and 0 never executed, dated 2026-12-02, and
  `A_measured_project_runs_with_the_configuration_its_budget_was_taken_from` pins every measured project
  to `test-runner: mtp` and `concurrency: 1`, so a budget cannot be compared against a run at 2. The
  domain project has no entry, so the script still refuses it by name and the nightly stays red on that
  project until it is measured the same way.
- **The gate ran, not just its refusals.** `MUTATION_PROJECTS=privacy scripts/mutation.sh` accepted the
  budget, ran Stryker, counted the JSON report and printed `survivors: 0 (budget 0)`,
  `never executed: 0 (budget 0)` and `mutants: 178 (budget measured against the 178 that run saw)`,
  then `mutation survivors within budget` and exit 0 — the per-project counting and comparison exercised
  end to end. It is also a third agreement: 178 mutants, 158 killed, 0 survived, 0 timeout. The domain
  project still has no entry, so the script refuses a run that includes it before any container starts.

- **Gate:** `MutationGateTests` and `PlanDocumentTests` report **14 passed, 0 failed** in the SDK container.

## 2026-12-02 — A sanitiser timeout stops failing the load

- **The failure.** A suite run on this machine failed eight tests. Six were `Cannot allocate memory`
  from directory enumeration on a 4 GB VM; two were `RegexMatchTimeoutException` thrown out of
  `ArticleSanitizer.Sanitise` while `KnowledgeBaseLoader.TryParseFile` parsed the shipped corpus. The
  pattern timeout is wall-clock, so a long garbage-collection pause spends it on an ordinary line,
  and the exception left the sanitiser, left the loader (which catches only IO and decoding
  failures) and ended `Host.StartAsync`: a busy machine became a Web host that refuses to start.
- **The fix.** The instruction pass answers a timeout as a match. `IsInstructionLike` catches
  `RegexMatchTimeoutException` and the line is neutralised, which is the pass's fail-closed
  direction: the text never reaches the prompt, and the article still loads. The structural passes
  keep their 250 ms bound; they run once per article on patterns without nested quantifiers, so what
  remains for them is a refusal channel through the loader rather than a longer timeout, and that is
  recorded in §9 rather than fixed by widening the budget.
- **Gate:** `ArticleSanitizerTests` and `KnowledgeBaseHardeningTests` report **30 passed, 0 failed**;
  the full suite reports **713 passed, 0 failed, 0 skipped**, run serialized because the parallel
  default exhausted this machine's memory (`ArticleSanitizerTests.A_pattern_that_runs_out_of_time_is_answered_as_a_match`
  proves the branch with a pattern that backtracks on purpose, through the suite-visible overload).

## 2026-12-02 — A refused article, not a failed startup (plan §9 item 7)

- **The gap.** The instruction pass answered a pattern timeout as a match, but the six structural
  replacements (`Normalise`'s entity decoding, HTML comments, images, tags, links, bare URLs) still ran
  inside a 250 ms wall-clock budget and still threw. `KnowledgeBaseLoader.TryParseFile` catches only IO
  and decoding failures, so a timeout there left the loader and ended `Host.StartAsync`: one article
  became a host that would not start, the same failure one pass further down.
- **The refusal.** `ArticleSanitizer.Sanitise` now returns `SanitisationResult` — the body, the
  neutralised count, and the name of the pass that ran out of time (`TimedOut`, `Refused`). The
  structural passes are a named list run in one guarded loop, and the blank-line collapse is bounded and
  guarded the same way; a timeout yields an empty body, so a caller that ignores the flag cannot store
  half-read text. The loader takes the sanitiser through its constructor (the production one by default,
  an internal overload for the test) and `TrySanitise` refuses the article with the pass named in a
  recorded load error, for the title, each keyword (by position, not by text) and the body.
- **The test.** `KnowledgeBaseLoaderTests.An_article_the_sanitiser_cannot_finish_is_refused_and_recorded`
  drives a real `Load` over a corpus whose body is 4,096 `a`s and a `b`, with a pass that backtracks on
  purpose at a 1 ms budget, so the timeout is the engine's own rather than a busy machine's. It asserts
  no article, exactly one error, and that the error names the file, the field (`its body`) and the pass.
- **plan.md.** §9's row for the structural passes is closed and removed; the suite-on-a-small-machine row
  that followed it is now row 7.
- **Gate:** the solution builds with `-warnaserror` (0 warnings, 0 errors); `ArticleSanitizerTests` and
  `KnowledgeBaseLoaderTests` report **30 passed, 0 failed**; the corpus and startup suites
  (`ShippedKnowledgeBaseTests`, `KnowledgeBaseVerificationTests`, `EmbeddingProviderTests`) report
  **17 passed, 0 failed**, including all nineteen shipped articles loading with nothing neutralised. There
  is no whole-suite number for this change: the full run's build on this 4 GB VM failed with four
  `MSB3026 ... Cannot allocate memory` copies against the default parallel build, which is the
  environment limit plan §9 now lists as its item 7.

## 2026-12-02 — The suite pins its own parallelism (plan §9 item 8)

- **The failure.** 713 tests at the default one-collection-per-core exhausted a 4 GB VM: six
  `Cannot allocate memory` failures from directory enumeration and two more `RegexMatchTimeoutException`
  failures in one run, both the machine running out of headroom rather than a defect under test. With
  `parallelizeTestCollections: false` in a copy of the tree, the same tests ran green, so the size of the
  run was the whole difference between a red local gate and a green one.
- **The pin.** `tests/AIEnabledRma.Tests/xunit.runner.json` carries `parallelizeTestCollections: false`
  and the project copies it to the output directory, because xUnit reads the setting from beside the test
  assembly and not from the repository. The gate needs no extra flag now: `scripts/verify-all.sh suite`
  runs the serialized shape a CI runner does, so a failure there is a failure in the product rather than
  in the host's memory.
- **The test.** `TestParallelismTests.The_test_assembly_ships_a_runner_configuration_that_serialises_collections`
  reads the copy that shipped with the assembly, not the file in the repository, and fails if the setting
  is dropped or the copy item is removed — the two ways the pin could stop taking effect without saying so.
- **Gate:** `./scripts/verify-all.sh suite` passes on this 4 GB machine with the pin in the tree and no
  manual configuration: restore, build `-warnaserror`, the EF model check, **715 passed, 0 failed,
  0 skipped**, the skip and no-tests guards and the dependency audit, then `all requested gates passed`
  (exit 0). That run includes the refusal test added for item 7 and this pin's own test.

## 2026-12-02 — The suite keeps serialising: capping threads was measured and failed

- **What was tried.** `parallelizeTestCollections: true` with `maxParallelThreads: 2` — the cheaper
  shape the serialisation pin was standing in for: two collections at a time instead of one, so a CI
  runner stops paying for this machine's headroom on every run.
- **It is faster when it finishes.** One gate run passed in **638 s (715 passed, 0 skipped, exit 0)**
  against **820 s** for the serialised shape on the same machine, with the mutation container paused
  for both. The test phase alone was 5 m 36 s against roughly nine minutes.
- **It is not reliably green.** The next run failed
  `ShippedKnowledgeBaseTests.The_redactor_leaves_the_shipped_articles_as_they_are_written` with a
  `RegexMatchTimeoutException` out of `PiiRedactor`'s street pattern — a wall-clock budget a
  garbage-collection pause spends, which is the same failure the serialisation pin was introduced to
  stop — and the Docker VM then dropped the container (`error waiting for container: unexpected EOF`)
  after 87 of 715 tests. A first attempt also failed in the build with four `Cannot allocate memory`
  copies, which is the host limit rather than the setting.
- **Decision.** Serialisation stays, and `TestParallelismTests` still asserts
  `parallelizeTestCollections: false`; its remarks now record this measurement so the cap is not
  re-proposed without its failure. Three minutes a run is not worth a gate that is green only when
  nothing else is running on the machine.
- **Gate:** `./scripts/verify-all.sh suite` on the restored tree — **715 passed, 0 failed, 0 skipped,
  `all requested gates passed`**, exit 0, 1,156 s (a second serialised sample; the first was 820 s).

## 2026-12-02 — The mutation gate allows a run of hours and keeps its reports (plan §9 item 1)

- **The limit was a guess.** `mutation.yml` allowed two hours, on the stated assumption that a longer
  run had hung. The domain measurement of 2026-12-02 showed the opposite: 301 mutants through the
  filtered suite at about 2.8 minutes each, so a run of that project is hours of work and not a
  stall. The job now allows **360 minutes**, which is the ceiling GitHub enforces on a hosted job — a
  larger number would describe a limit the runner does not have — and 120 would have cancelled a
  working run part way through.
- **The reports outlive the run.** Stryker writes into a temporary copy of the tree that the script
  deletes from its EXIT trap, so the JSON went with it and there was nothing to compare two runs
  mutant for mutant with. `scripts/mutation.sh` now copies each project's JSON to `MUTATION_REPORTS`
  (CI sets `mutation-reports-out`) as soon as that project finishes, before the counts are read, and
  `mutation.yml` uploads that directory with `actions/upload-artifact`, pinned to a release commit
  like every other action here, `if: always()` so a failing run keeps the report that explains it.
- **A project with no budget can be measured.** The gate refuses a project `baseline.json` has no
  entry for, which is right, and that refusal also refused the only run which could produce the
  entry. `MUTATION_MEASURE=1` runs the projects, counts the same reports by the same rule, refuses
  nothing for being unmeasured, and ends by printing "measured, not compared" rather than a pass: a
  measurement is not a gate result. The workflow exposes it as a `measure` dispatch input beside
  `projects`, so the domain run is started for one project on purpose rather than squeezed into the
  nightly beside the other.
- **The tests.** `The_job_allows_a_run_of_hours_because_that_is_what_a_run_takes`,
  `The_reports_are_kept_so_two_runs_can_be_compared_mutant_for_mutant` — the pinned uploader, the
  `always()` condition, the uploaded path, and that the copy sits in the script body after the run
  and before the counts are read — and
  `A_project_with_no_budget_can_be_measured_without_being_called_a_pass`, which pins that the budget
  refusal is behind the measure check and that the mode ends by saying what it is.
- **Gate:** the test project builds with `-warnaserror` — **0 warnings, 0 errors** — and
  `MutationGateTests` reports **16 passed, 0 failed, 0 skipped** (2 s). There is no whole-suite
  number for this change: the full run's build on this host failed with `MSB3026 ... Cannot allocate
  memory` — four copies, then six once satellite assemblies were attempted — at about 1.8 GB free,
  the limit plan §9 lists as its item 7, so the build above ran single-node with English resources
  only. The script's own paths were checked directly instead: `bash -n` is clean, gate mode still
  refuses `domain` before docker starts, measure mode gets past that refusal to the config check, the
  copy step moves `domain.json` out of a fake tree, and the workflow parses as YAML.
- **Still open.** No budget was written: `mutation/baseline.json` has no `domain` entry until two
  dispatched runs agree mutant for mutant. A full domain run is still expected to run past six hours
  on one hosted job, so it is dispatched on its own; if it does run past the ceiling, the project has
  to be split across jobs before the measurement can finish.

## 2026-12-03 — The Domain mutation project is measured in shards (plan §9 item 1)

- **What the measurement said.** The question was why a domain mutant costs 2.8 minutes when the
  filtered suite is 79 seconds. Measured here with the project's own filter: 153 tests, 88.7 s, and a
  rebuild of the test project after touching one mutated file at **190.6 s** (380.6 s cold). A mutant
  pays both, plus a test host: the suite was never the whole bill, and the rebuild can be the larger
  half. The filter is not spread evenly either — TRX durations over that run put
  **WebhookDedupeTests 56.0 s** (7 tests; the first one alone 36.5 s, a web host boot),
  **PaymentAuditTests 22.8 s**, **WebWizardTests 20.9 s**, **RequestConcurrencyTests 12.8 s** (a
  `LiveDatabase` and a migration per test), **PaymentReconciliationTests 8.9 s**,
  **RetentionPruneTests 5.6 s** — 92% of the filter in six classes — while `RmaPolicyEvaluatorTests`
  runs 25 tests in **0.1 s**. Per-mutant test selection is not available to fix that here:
  `coverage-analysis: off` is required because the MTP runner captures aggregate coverage only and
  scores every test as covering every covered mutant (stryker-net #3629).
- **The shards.** `mutation/stryker-domain.json` is replaced by five configs, one per concern:
  `domain-policy` (Rules), `domain-operations` (Operations.cs), `domain-payment`
  (PaymentReconciler.cs), `domain-retention` (Retention.cs) and `domain-webhooks` (WebhookEvents.cs),
  each filtered to the classes that actually exercise its file. A policy mutant no longer pays for a
  web host boot it cannot reach, and each shard can be measured and budgeted on its own.
- **What changes for the gate.** `scripts/mutation.sh` defaults to the five shards plus `privacy`, the
  workflow's `projects` input and default say the same, and the budget stays per project: a shard
  with no entry in `mutation/baseline.json` is still refused before anything runs, so the nightly is
  red on the shards until each is measured — cheapest first, though nothing about the split makes a run cheap: the per-mutant rebuild still dominates.
- **The tests.** `MutationGateTests.The_domain_project_is_sharded_by_concern_and_every_file_has_exactly_one_home`
  pins the partition: every file the old config carried is in exactly one shard, no file is in two (it
  would be measured twice and charged to two budgets), every shard selects its own tests, and every
  shard is named in the script's default list. The existing config theories now cover all six
  configs instead of the two that used to exist.
- **Gate:** the test project builds with `-warnaserror` — **0 warnings, 0 errors** — and
  `MutationGateTests` reports **23 passed, 0 failed, 0 skipped** (619 ms). All five configs parse as
  JSON, `bash -n scripts/mutation.sh` is clean, and the workflow parses as YAML with the new default
  list. There is no whole-suite number: the full run's build on this host fails with
  `MSB3026 ... Cannot allocate memory` at ~1.8 GB free (plan §9 item 7), which is why the build above
  ran single-node, and that is the same limit that keeps the measurement off this machine.
- **Still open.** No shard budget exists yet. A measurement needs the push and two dispatches per
  shard whose reports agree mutant for mutant; expected order is `domain-policy` (0.1 s of tests per
  mutant), then retention and payment, then webhooks and operations, whose filters carry the host
  boot and the live databases.

## 2026-12-03 — The shard filters are checked, and the policy trial found a survivor

- **What was wrong with the filters.** They were written by grepping the test tree for each mutated
  type's name, which is not the same question as which tests can reach the code. The policy shard
  had left out `RequestConcurrencyTests` (it constructs an `RmaPolicyEvaluator`) and `WebWizardTests`
  (it drives one through the wizard and asserts on its reason and rule trace). With
  `coverage-analysis: off` every in-filter test is scored as covering every covered mutant
  (stryker-net #3629), so a missing test does not lower a mutant's score — it makes the mutant look
  unkilled, and that survivor becomes a budget entry rather than a hole in the tests.
- **The filters now.** Policy carries both classes; operations adds the four classes that construct
  its types (`DbAdminStatsTests`, `PaymentReconciliationTests`, `RetentionPruneTests`,
  `WebhookEventLedgerTests`), payment adds `DbAdminReconcileReportTests`, and webhooks instead moves to the Data project's
  ledger, covered by `WebhookEventLedgerTests` and `WebhookDedupeTests`. Retention needed nothing. Per-mutant time rises on
  those shards, which is the deliberate trade for not recording a false survivor.
- **The test that keeps them honest.** `MutationGateTests.Every_shard_filter_names_its_tests_by_reachability_and_not_by_grep`
  requires every selected class to exist (a typo selects nothing, and Stryker then falls back to the
  whole suite) and every test file that constructs a type declared in the shard's mutated files to
  have one of its classes selected. Dropping `RequestConcurrencyTests` from the policy filter fails
  it by name, with the reason — checked, not asserted in a comment.
- **The trial mutant, and what it found.** One equality mutant on the policy shard —
  `daysSinceShip > _options.ReturnWindowDays` changed to `>=` — was built and run against the
  shard's 127 tests on a live pgvector database: **all of them passed**. The only return-window test
  ships a unit 90 days ago against a 30-day window, so nothing pinned the last day.
  `RmaPolicyEvaluatorTests.The_last_day_of_the_return_window_is_still_inside_it` now asserts the
  boundary in both directions, and the same mutant fails exactly that test (127 passed, 1 failed).
  Unmutated, the filter is 128 passed, 0 skipped.
- **What is still not done.** Four shards have had no trial, and no shard has a Stryker report: that
  needs a 190 s rebuild per mutant several hundred times, which this 4 GB VM cannot hold beside the
  development containers. Nothing was added to `mutation/baseline.json`, and the wording that said
  sharding makes the run affordable is corrected in plan §9, in the entry above and in the script's
  header: the split buys attribution, not speed.
- **Gate:** the test project builds with `-warnaserror` — **0 warnings, 0 errors** — and
  `MutationGateTests` reports **24 passed, 0 failed, 0 skipped** (12 s). The policy shard's filter
  runs **128 passed, 0 skipped** unmutated and **1 failed** on the trial mutant, which was reverted
  and rebuilt clean. The five shard configs parse as JSON and `bash -n scripts/mutation.sh` is clean.
  Nothing was pushed and no budget was written.

## 2026-12-03 — Three more trial mutants die, and the webhooks shard is repointed

- **The trials.** One mutant per shard, cheapest first, each built and run against that shard's own
  filter on a live pgvector database: `RetentionPolicy.ResolvedReviewItemsBefore` from `-` to `+`
  failed three tests (12 in the filter, 0 skipped), `PaymentReconciler`'s cutoff from `-` to `+`
  failed one (13, 0 skipped), and the operator's `!=` to `==` status gate failed two (90, 0 skipped).
  Unlike the policy trial, all three were killed by the filters as they stood.
- **The webhooks shard gated nothing.** A Stryker run of `stryker-domain-webhooks.json` finished in
  3m22s having created **no mutants**, ending "unable to calculate a mutation score": the file it
  mutated, `Operations/WebhookEvents.cs`, is an entity, a record and an interface, so there is no
  statement for a mutator to touch, and the dedupe logic — the
  `INSERT ... ON CONFLICT (event_id) DO NOTHING` that stops a retried delivery filing a second review
  item — is `EfWebhookEventLedger` in the Data project, which nothing mutated. The shard now runs on
  `AIEnabledRma.Data.csproj` and mutates `**/EfWebhookEventLedger.cs` against
  `WebhookEventLedgerTests|WebhookDedupeTests`; the two classes added only for constructing
  `ProcessedWebhookEvent` are gone with the file they were added for.
- **Still open.** Five shards, no Stryker report and no budget: two agreeing runs per shard at a
  rebuild per mutant is what this VM cannot do beside the development containers, so the nightly
  stays red on them until it can be measured on a runner.
- **Gate:** the test project builds with `-warnaserror` — **0 warnings, 0 errors** — and
  `MutationGateTests` reports **24 passed, 0 failed, 0 skipped**. The three trial mutants were
  reverted and the tree rebuilt clean, every shard config parses as JSON, and no budget was written
  and nothing pushed.

## 2026-12-03 — What the shard split is actually worth: about 14%

> **Superseded 2026-12-03:** the per-mutant rebuild this entry prices was a whole `--no-incremental` build read as a mutant's cost, so the correct figure is 25% — see "The 190.6 s rebuild was never a per-mutant price, and the split is worth a quarter", below.

- **The question.** With a rebuild at 80–190 s per mutant and a filter at 89–156 s, does five configs
  make the domain measurement affordable, or does it only rename the cost?
- **The measurements, same host and database, 2026-12-03.** The union of the five filters — what one
  config would run — is **193 tests in 156 s**. `domain-policy` is 128 of those in **131 s**,
  `domain-operations` 90 in **149 s**, `domain-retention` 12 in **11 s**, `domain-payment` 13 in
  **11 s**. Stryker's own per-file counts, from a run whose mutate filter picked only the logic-free
  webhook entity, are **137, 179, 49 and 25** mutants — 390 in all, of which **81% sit in the two
  shards whose filter is 84% and 96% of the whole**.
- **The arithmetic.** At 80 s a rebuild, one run is 390 × (80 + 156) ≈ **26 h** and five shards are
  137 × 211 + 179 × 229 + 49 × 91 + 25 × 91 ≈ **22 h**; at 190 s a rebuild it is **37 h** against
  **33 h**. The split is worth **about 14%**, because the rebuild is per-mutant and unchanged, and
  the cheap shards are only 19% of the mutants. Retention and payment each save 93% of their filter
  and together save under an hour and a half.
- **So: adjust, do not keep it as an affordability story and do not scrap it.** It is the only way
  to fit the runner's six-hour job ceiling, so the configs stay for sizing — two would do where
  there are five — while the claim that sharding makes the run affordable is removed from plan §9.
  What actually changes the arithmetic is per-mutant test selection, which is unavailable here only
  because the MTP runner reports aggregate coverage (stryker-net #3629); the inexpensive way to test
  that is `test-runner: vstest` with `coverage-analysis: perTest` on the `privacy` project, whose 178
  mutants took 18 minutes and whose suite is seconds — not another reshuffle of the Domain configs.
  Until that is answered, the honest shape is nightly rotation: one shard a night, each under the
  ceiling, each budgeted from its own two agreeing reports.
- **Gate:** documentation only — no code or config changed. The tree was rebuilt with
  `--no-incremental` (**0 warnings, 0 errors**) and the whole union filter runs **193 passed, 0
  failed, 0 skipped** in 2 m 36 s, which is also the measurement above. `PlanDocumentTests` and
  `MutationGateTests` pass. One earlier 156 s run of that filter failed 45 tests because Stryker's
  build artifacts were still in `bin/`; `--no-incremental` cleared it, and that is worth knowing
  before trusting any `--no-build` run after a mutation run on this tree.

## 2026-12-03 — The mutation workflow could not start on a runner: exit 126

- **What happened.** The two `domain-policy` dispatches (runs 47024377755 and 47024365348) failed
  inside a minute at the mutation step with `./scripts/mutation.sh: Permission denied`, exit 126.
  The script is committed `100644` while every other script in `scripts/` is `100755`, and Git Bash
  on Windows hid it completely: it runs the file through bash whatever the bit says, so the local
  checks — `bash -n`, the config parsing, the budget refusals — all passed. The nightly has never
  got this far on a runner either; it has always stopped at the budget check first, which is a
  different failure in the same step, so nothing had exercised the mode.
- **The fix.** The committed mode is now `100755`, and `prod-up.sh` — the only other `100644` script
  — with it. The workflow also invokes the script as `bash ./scripts/mutation.sh`, because a
  checkout does not carry a file mode onto every machine, and `MutationGateTests.The_gate_runs_nightly_and_runs_the_script`
  pins that form so a mode that drifts again cannot stop a measurement from starting.
- **Gate:** `MutationGateTests` **24 passed, 0 failed, 0 skipped**; the test project builds with
  `-warnaserror` — **0 warnings, 0 errors**; the workflow parses as YAML with
  `bash ./scripts/mutation.sh` as its only run step. Both runs were re-dispatched for
  `domain-policy` with `measure` on after the push.

## 2026-12-03 — Per-test coverage is measured unavailable, and CI is green on the pushed head

- **The experiment.** The cost analysis left one question: could per-test coverage replace the five
  filters? `test-runner: vstest` with `coverage-analysis: perTest`, on a one-mutant file
  (`Rma/RmaRequest.cs`) against `RmaWorkflowTests`. The VSTest runner itself works — it found and ran
  that filter's 49 tests — but seven seconds into coverage capture Stryker logged "It looks like the
  test coverage capture failed. Disable coverage based optimisation", fell back to running every
  test, and tested its single mutant that way (3m36s; 2115 mutants created, 333 compile errors, 1781
  excluded by the mutate filter). So `coverage-analysis: off` is measured, not assumed, and nothing
  available here runs only the tests that cover a mutant: the shard split stands as job sizing.
- **CI.** Both pushed commits are green on the runner — `47024326678` for `5bb568e` and
  `47024925448` for `e8a3907`, the second including the full suite plus the auth, image, compose and
  restore-drill jobs. That clears the verification debt this VM could not: the whole suite has now
  run on a real host, against the code that is pushed.
- **In flight.** Two `domain-policy` measurement runs on `e8a3907`: 47024996061 running, 47025010556
  queued behind it by the concurrency group. Nothing is written to `mutation/baseline.json` until
  the two reports agree mutant for mutant.
- **Gate:** `MutationGateTests` **24 passed, 0 failed, 0 skipped** after the assertion's comment
  recorded the measurement. This cycle changed no config and no behaviour — the probe config was
  deleted — and the tree is clean.

## 2026-12-03 — The policy shard fits in a third of the ceiling, and Basic is not the lever

- **The first policy report landed.** Run 47024996061 finished at 05:07:48 after 2 h 01 m and
  uploaded `domain-policy/domain-policy.json`. The shard's filter holds 139 mutants (137 in
  `RmaPolicyEvaluator.cs`, 2 in `RmaDecisionReason.cs`): the run killed 51, left 51 surviving,
  ignored 22 and could not compile 24. The script's total reads 148 because it also counts the nine
  `BuildRevision.cs` rows the mutate filter ignores. That is about 52 s a mutant against the 2.8
  minutes this VM charges, so the runner is why the shard fits a third of the 360-minute ceiling -
  the plan's expectation that a runner matching this VM would be cut off and force a second split
  was wrong, and §9 says so now. Nothing is written to `mutation/baseline.json`: the second run
  (47025010556, started 05:07:54) is the report the first has to agree with.
- **Lowering the level was measured, not argued.** `domain-retention` was run twice on this machine,
  once from the committed config at `Standard` and once from a copy whose only change was
  `"mutation-level": "Basic"` - same file, same filter, `concurrency: 1`, about five minutes each
  (`killed 19 / survivors 4 / mutants 34` against `killed 16 / survivors 4 / mutants 26`). For
  `Retention.cs` itself `Basic` produced 21 rows against 25, an exact subset, and the four it
  dropped were a `Negate expression` on line 84, a `Statement mutation` on 90, the `String mutation`
  of the exception message on 91 and a `Sum() to Max()` on 137 - all four killed. The survivors were
  the same four rows at both levels: `McpToolCalls <= TimeSpan.Zero` and its four neighbours in
  `EnsureUsable`, which nothing pins.
- **What that means for the shard the question was about.** `Basic` costs one shard 3 of its 23
  tested mutants, **13%**, and changes nothing about what survives. On `domain-policy` the same
  setting would remove much more, because 67 of the 139 mutants are `String mutation`, `Statement`,
  `Negate expression` or LINQ - but 22 of its 51 survivors are string mutations and 7 are statement
  mutations, so the report would lose 29 of the 51 holes it just found, which are reason codes,
  messages and trace strings no test pins. A cheaper level that hides half the failures is not a
  cheaper gate. `Standard` stays, and the shard needs no second split: it fits three times over.
- **What is left is the 51.** They are the real finding of the run, not the two hours: 22 string
  mutations, 9 equality, 7 statement, 7 LINQ, 4 logical, 1 boolean and 1 block removal. The next
  cycle reads them, separates the equivalent from the unpinned, and pins what is unpinned; only then
  are the two dispatched reports a budget worth having.
- **Gate:** documentation only - no code, config or test changed, and the probe config used for the
  second retention run was deleted. The tree builds `-warnaserror` with **0 warnings, 0 errors**
  (`--no-incremental`), and `MutationGateTests` plus `PlanDocumentTests` pass **25 passed, 0 failed,
  0 skipped**, re-run against these files after they were written.

## 2026-12-03 — The 190.6 s rebuild was never a per-mutant price, and the split is worth a quarter

- **What was wrong in plan §9.** Item 1 justified the five shards with "a mutant pays a private rebuild
  of the mutated assembly — 190.6 s on this VM after touching one file", priced the split at "about
  14%" from 26 h as one run against 22 h as five (37 h against 33 h at the 190 s rebuild), and
  concluded "sharding is not what makes it cheap ... even the 0.1 s policy shard is hours on this VM".
  The 190.6 s figure is real but it is a different measurement: a whole `--no-incremental` build of the
  test project with one file touched, not what Stryker charges a mutant. The earlier entry "What the
  shard split is actually worth: about 14%" stands as what was believed that morning; this one
  replaces its arithmetic.
- **What the runs since then measured.** `domain-retention` at `Standard`: 23 tested mutants in about
  five minutes against an 11 s filter — roughly 13 s a mutant all in. The runner on `domain-policy`:
  139 mutants in 2 h 01, about 52 s each against a 131 s filter. Both are the order of the filter and
  neither is the order of a 190.6 s rebuild, on two very different machines.
- **The recomputation.** With no rebuild term, a mutant's cost is proportional to the filter it runs,
  so the split is worth exactly the difference in filter passes: 390 × 156 s ≈ 60,840
  filter-seconds against 137 × 131 + 179 × 149 + 49 × 11 + 25 × 11 ≈ 45,432, i.e. **25%**. In hours at
  the runner's own measured pace — the policy shard's 2 h 01 is 39% of the five-shard total — five
  shards are about **5 h 06** and the single run about **6 h 50**, over the 360-minute ceiling. The
  split is both a job-sizing device and worth a quarter of the work; the 14% understated it by pricing
  a rebuild that is never paid.
- **Also corrected: the shard is not 0.1 s.** `RmaPolicyEvaluatorTests` is 25 tests in 0.1 s, but the
  shard's filter is 128 tests in 131 s because it must carry `WebWizardTests` and
  `RequestConcurrencyTests`, the two classes that reach the evaluator and were missing from it until
  2026-12-03. At this VM's 2.8 minutes a mutant, that shard alone is about six and a half hours here;
  the small shards are minutes.
- **Where it was corrected.** plan §9 item 1, in four places: the "why it is hours" sentence, the
  26/22 and 37/33 arithmetic with its "about 14%" verdict, the "sharding is not what makes it cheap"
  sentence, and the closing "the split buys attribution, not speed" (now: attribution and about a
  quarter of the work). The doc comment on
  `MutationGateTests.The_domain_project_is_sharded_by_concern_and_every_file_has_exactly_one_home`
  said the same thing and says this now.
- **Gate:** documentation and one test doc comment — no code, config or assertion changed. The tree
  builds `-warnaserror --no-incremental` with **0 warnings, 0 errors**, and `MutationGateTests` with
  `PlanDocumentTests` report **25 passed, 0 failed, 0 skipped**. Nothing pushed.

## 2026-12-03 — The 29 string and statement survivors: 28 are holes, one is Stryker noise

- **What the report left behind.** The policy shard's first report killed 51 mutants and left 51
  surviving. Triage started with the 29 likeliest to be unpinned reason codes and messages: 22
  `String mutation` and 7 `Statement mutation`, all in `RmaPolicyEvaluator.cs`.
- **One is equivalent.** Line 311, `ruleId = string.Empty;` mutated to `"Stryker was here!"`:
  `MatchesFraudIndicator`'s `out` parameter is read by the caller only when the method returns true,
  so a junk value on the false path is unobservable. It belongs in the budget as an excluded mutant,
  not in the tests.
- **Twenty-eight are holes, in three shapes.**
  - Sixteen empty or truncate a customer-facing explanation (lines 70, 83, 84, 96, 97, 119, 120,
    132, 133, 150, 151, 164, 165, 182, 198, 209). Every decision's sentence was unasserted: a policy
    that answers in an enum and says nothing is not auditable.
  - Ten blank or drop a rule id in `MatchedRuleIds` (the `fired.Add` statements on 78, 145, 159, 177
    and 193, and the id strings on 145, 159, 177, 193 and 306). The trace saying which rule fired was
    never asserted, so a fraud escalation could lose the prefix that caused it.
  - Two remove an `ArgumentNullException.ThrowIfNull` guard (61, 222): `Evaluate(null)` and
    `SelectWarranty(null)` would throw `NullReferenceException` and the contract the class advertises
    would be gone.
- **The branch with no test at all.** Nothing in the suite set `ProofOfPurchaseOnFile`, so rule 6 -
  escalate when the purchase record is missing - had no scenario test, not merely an unpinned
  message. `Missing_proof_of_purchase_escalates_and_says_so` is new; it pins the escalation, the
  reason and the message.
- **Red first, one mutant at a time.** Each of the 28 was applied to its own line of
  `RmaPolicyEvaluator.cs`, the Domain assembly rebuilt, and only the test that owns that mutant run:
  **28 killed, 0 survived**, no apply failure and no build failure. Restoring the file and rebuilding
  left the evaluator class at 29 passed, 0 failed, 0 skipped.
- **What that cost and what it bought.** The trial is a script - line, old text, new text, owning
  test - run once per mutant inside the SDK container, about 70 s each for 28 of them. Every
  assertion added is an exact explanation, a rule id or a guard, so a survivor now fails a named test
  rather than disappearing into a number.
- **What is left.** The other 22 survivors are untriaged: 9 equality, 7 LINQ, 4 logical, 1 boolean
  and 1 block removal. And no budget is written - `domain-policy` still has one report, and the
  second dispatch is the report it has to agree with mutant for mutant.
- **Gate:** the test project builds `-warnaserror` with **0 warnings, 0 errors**;
  `RmaPolicyEvaluatorTests` reports **29 passed, 0 failed, 0 skipped**, and `MutationGateTests` with
  `PlanDocumentTests` **25 passed, 0 failed, 0 skipped**. Nothing committed and nothing pushed.

## 2026-12-03 — The webhooks shard resolves, but its report counts 1066 mutants where 18 were tested

- **Why the probe.** The shard was repointed from `Operations/WebhookEvents.cs` to
  `EfWebhookEventLedger.cs` in the Data project and had never been run since. Before it takes a
  runner slot: `MUTATION_MEASURE=1 MUTATION_PROJECTS=domain-webhooks` locally, report kept in
  `/tmp/rma-webhooks-probe`.
- **It resolves.** 25 mutants for the ledger file, 18 executed - 14 killed, 3 survived, 1 timeout -
  and 7 ignored block removals. The config's `project` name resolves to `AIEnabledRma.Data.csproj`
  and the mutate glob applies: nothing outside that file was tested.
- **The three survivors and the timeout.**
  - line 31, `ArgumentNullException.ThrowIfNull(delivery)` - a real hole, the same contract shape as
    the evaluator guards that were pinned on the same day.
  - line 50, `await transaction.RollbackAsync(cancellationToken)` - equivalent: `await using var
    transaction` rolls back on dispose when nothing was committed, so the explicit call changes
    nothing a test could see.
  - line 80, the blank-number `return;` in `LinkAsync` - equivalent: a query for a null or empty
    number matches no row and the `named is null` guard returns anyway; only a round trip differs.
  - line 58, `db.ReviewItems.Add(effect.Item)`, timed out instead of failing. Stryker counts a
    timeout as detected (its score for the file is 15/18); the gate's counter does not.
- **The 1066.** The JSON holds 1066 mutant rows: 1006 `Ignored` and 42 `CompileError` for the rest
  of the Data project, because Stryker reports every file in the project and marks what the mutate
  filter excludes. `scripts/mutation.sh` counts every row as `mutants`, so a budget written from
  this run would record 1066 for a shard with 18 testable mutants - and because the placeholder
  guard only compares survivors with that total, it would accept a survivors budget 59 times too
  large. Second defect: `Timeout` is counted as neither a kill nor a survivor, so it inflates the
  total and any timeout-detected mutant would read as a hole.
- **What the tests need.** With no reachable PostgreSQL the four ledger tests skip - `LiveDatabase`
  calls `Assert.Skip`, and the run reports 4 skipped, 0 passed, 0 failed - so a run without the
  container kills nothing and would look like 18 survivors. With a server, each test creates its own
  throwaway database and calls `Database.MigrateAsync`, so the schema - including the unique
  `event_id` key the dedupe rests on - is the test's own doing: the shard needs a bare PostgreSQL
  and no pre-migrated schema, which is what `mutation.sh` already provides.
- **Cost.** Whole run 24 min 10 s: 10 min 49 s of analysis and first build, then 13 min 21 s for the
  18 mutants - 44 s a mutant all-in, against a filter of 11 tests in 35 s (58 s including the host).
  A CLI rebuild after touching the ledger costs 105 s for the Data assembly and 124 s for the test
  project, which Stryker does not pay per mutant; the retention shard's 13 s a mutant says the same.
- **What is not done.** No budget written (this is one report), no survivor pinned, and no change to
  `scripts/mutation.sh`: the counting fix needs its own test and its own change.
- **Gate:** documentation only, plus a `touch` of the ledger that changed no content (no diff).
  `MutationGateTests` and `PlanDocumentTests` pass after the edits, and the tree builds
  `-warnaserror` with 0 warnings and 0 errors.

## 2026-12-03 — The gate now runs what it can gate, and privacy's budget is compared again

- **What was wrong.** `scripts/mutation.sh` validated every project in its list before starting
  anything, so one project with no entry refused the whole run. The five domain shards have no entry
  and privacy does, and the default list is all six: from 2026-12-02 the only measured budget in the
  repository was never compared with a run, because a shard's missing entry cancelled it.
- **The change.** The preflight is per project. An entry that exists is validated - a total, whole
  numbers, not larger than the run it records - and the project is gated; a project with no entry
  joins an `UNBUDGETED` list and is skipped; `GATED` is what the run loop, the report counting and the
  comparison are built from. An entry that exists and cannot be read is still refused, because that
  is a broken number rather than a missing one. The summary names the ungated projects and the
  command that measures them, and a run in which nothing could be gated exits 1 rather than printing
  a pass.
- **`MUTATION_SELECT=1`** prints `gated:` and `not gated (no budget):` and exits before docker is
  required, so what a run would gate is readable without spending a job.
- **A defect in the first version, found by the first real run.** `budget_for` gained a presence
  field, but the comparison still read three fields: `read` shifted every number by one, so privacy's
  0 survivors were compared against its own 178 mutants and the run printed "within budget" for a
  budget it had misread. Fixed to a four-field read, and
  `MutationGateTests.The_run_gates_the_projects_with_budgets_and_reports_the_ones_without` now
  asserts that both readers take `budget_present`.
- **The run.** `bash ./scripts/mutation.sh` on the default list: `gated: privacy`, `not gated, no
  budget: domain-policy domain-operations domain-payment domain-retention domain-webhooks`. privacy
  reported 178 mutants, 158 killed, 0 survivors and 0 never executed against the budget's 178/0/0, and
  the script printed `mutation survivors within budget: privacy` - about 17 minutes here.
- **Checked without docker as well.** `MUTATION_SELECT=1` names the split for the default list and for
  a single shard; a run whose whole list is unbudgeted exits 1 with "nothing was gated" and starts no
  container.
- **What is not done.** The five shards still have no budgets, the counting fix for `Ignored` and
  `CompileError` rows is not in, and nothing is pushed.
- **Gate:** build `-warnaserror` with **0 warnings, 0 errors**; `MutationGateTests` with
  `PlanDocumentTests` and `GateScriptTests` report **42 passed, 0 failed, 0 skipped**; the gated
  privacy run passed against its budget.

## 2026-12-03 — The other 22 policy survivors are pinned, and none of them is equivalent

- **What was left.** After the 29 string and statement survivors were pinned, 22 remained: 9 equality,
  7 LINQ, 4 logical, 1 boolean and 1 block removal.
- **Boundaries that decide a customer's outcome.** Confidence exactly at the human-review threshold
  is not low confidence; a warranty starting tomorrow is in force and one ending today is still
  covered; inside `IsInWarranty`, all four comparisons had to be pinned (`<=`/`>=` mutated to `<`/`>`,
  and both directions swapped).
- **Ordering that decides which plan governs.** `OrderByDescending` mutated to `OrderBy` let a
  still-valid older record shadow the live one, so a covered unit was offered a paid repair;
  `ThenByDescending` mutated to `ThenBy` answered with the plan the customer had already replaced
  when two records end on the same day.
- **Matching that decides whether a rule fires.** The region gate's `&&` mutated to `||` escalated
  every request carrying a region; `Any` mutated to `All` meant a two-region list never escalated;
  the inactive-rule filter with `||` applied a rule the deployment had switched off; a termless
  all-terms rule and a blank term each matched every description; all-terms and contains modes were
  swapped; `needleToken is null` inverted turned whole-word matching into substring matching
  ("screened" denied a return for a "screen" rule); `First()` threw on a term with no word in it, and
  removing the literal-containment block made such a term unmatchable.
- **Seven of them sat in dead code.** `RmaPolicyEvaluator.IsInWarranty` is public, documented and
  called by nothing in `src` or `tests` - which is why four equality, two logical and one LINQ mutant
  survived there while the product was unaffected. They are not equivalent mutants (the method's
  answer changes), so the helper is pinned instead of deleted; deleting it is the cleaner choice if
  it is never meant to be API.
- **Red first.** Each of the 22 was applied alone to its line of `RmaPolicyEvaluator.cs`, the Domain
  assembly rebuilt, and the one test that owns it run: **22 killed, 0 survived**, no apply failure and
  no build failure. With the file restored, the evaluator class is **44 passed, 0 failed, 0 skipped**
  - 15 new tests, none of them a theory over the same scenario.
- **A gap in my own trial, caught by counting rather than by the log looking right.** The first pass
  logged 21 results: the LINQ `Any` to `All` mutant on the region list had been folded into the
  logical `&&` row, so one mutant was never applied. Counting the list against the log found it, and
  the missing mutant was run on its own and killed. A survivor count is only worth what the per-mutant
  rows behind it are worth.
- **What is left.** No policy budget yet - the shard has one report and the second dispatch is the
  report it must agree with - and the seven dead-code mutants are pinned API rather than removed.
- **Gate:** the test project builds `-warnaserror` with **0 warnings, 0 errors**, and
  `RmaPolicyEvaluatorTests` with `MutationGateTests` and `PlanDocumentTests` report **70 passed, 0
  failed, 0 skipped**. Nothing committed and nothing pushed.

## 2026-12-03 — The red-first trial is a committed script, and both survivor lists live beside it

- **Why it moved out of `/tmp`.** The harness that turned two survivor lists into pinned tests existed
  only on this machine: the 28 string and statement mutants and the 20 distinct boundary, ordering and
  matching mutants were each applied one at a time, rebuilt, run against the owning test and restored,
  and the script that did it was a temp file nobody else could run. A harness that only exists on one
  machine is a claim, not a measurement.
- **What the script does.** `scripts/mutation-trial.sh <list>` reads rows of
  `line@text in that line@replacement@test`, applies one at a time with `perl`, rebuilds only the
  project that file belongs to, copies that assembly into the test host, runs the one test that owns
  the mutant, and records `KILLED`, `SURVIVED`, `APPLY-FAILED`, `BUILD-FAILED` or `ERROR` per row. `@`
  is the separator because the replacements include `||`; a blank replacement is a statement deletion,
  which is how the block-removal mutant is written.
- **Three failures it now refuses.** A row whose text no longer sits on its line (`--check`, which needs
  no docker and is what the tests exercise), a run with fewer results than rows, and a run whose
  control pass leaves the unmutated file failing. The first matters most: without it, a line that moved
  a few rows turns into a mutant that was never applied and a green test that proves nothing.
- **The file is restored after every mutant and by an EXIT trap**, because a trial that leaves the
  evaluator mutated is worse than no trial - the next build compiles it.
- **What committing the rows exposed.** The 22-row pass was 22 rows of 20 distinct mutants: lines 239
  and 240 were each listed three times, against seven comparison sites in the whole evaluator. The run's
  log kept the line and the test but not the replaced text, so which two rows repeated cannot be
  recovered - the committed list keeps the text, and the two-row difference is now stated in the file
  itself rather than smoothed over.
- **Verified, not assumed.** `--check` resolves 28 and 20 rows against
  `RmaPolicyEvaluator.cs`; a deliberately wrong row exits 1 with "does not contain"; one real row went
  through the docker path end to end - `1/1 line 191 ... KILLED`, control `44 passed, 0 skipped`,
  exit 0, file restored. `MutationTrialTests` pins the row counts, the four-field split, the `--check`
  contract and the script's three refusals.
- **Gate:** the test project builds `-warnaserror` with **0 warnings, 0 errors**, and
  `MutationTrialTests` with `MutationGateTests`, `PlanDocumentTests` and `RmaPolicyEvaluatorTests`
  report **76 passed, 0 failed, 0 skipped**. Nothing committed and nothing pushed.

## 2026-12-03 — The per-mutant rebuild price is gone from the four places still quoting it

- **What the sweep found.** plan §9 was corrected, but the superseded model was still stated in four
  other places a reader meets first: the job timeout's justification in `.github/workflows/mutation.yml`
  ("a domain mutant costs about 2.8 minutes - a private rebuild plus the whole test filter again"), the
  shard comment at the top of `scripts/mutation.sh` ("a mutant pays for its own rebuild ... 190 s
  measured on the development VM ... even the cheapest shard is hours there"), the README's run time
  (`scripts/mutation.sh   # both projects, about half an hour`), and the doc comment on the timeout test
  in `MutationGateTests` ("301 mutants ... at about 2.8 minutes each"). plan §9 itself still carried two
  figures derived from the rebuild ("against the 2.8 minutes this VM charges", "at this VM's 2.8 minutes
  ... about six and a half hours").
- **What each says now.** All five state one model: a mutant pays the filter its shard runs. The
  workflow keeps its 360-minute argument - 301 mutants is hours whatever a mutant costs - and prices it
  at the measured rate (retention about 13 s each against an 11 s filter, policy about 52 s each
  against a 131 s filter). The script says the same and keeps the reason the split exists (attribution
  and about a quarter of the work), not the reason it used to give. The README's run line now says
  "every shard; about five hours on one runner", which is the measured five-shard total. plan §9's two
  derived numbers are now 131 s a mutant on this VM, and the policy shard's own five hours.
- **Why it was worth the sweep.** The 190.6 s figure was one `--no-incremental` build of the test
  project read as a per-mutant price, and it survived in the two files an operator reads before
  deciding whether to start a run - the timeout's comment and the script's header - which is where a
  wrong price does the most damage: it argues against sharding, and against running at all.
- **A test rather than a note.** `MutationGateTests.No_document_prices_a_mutant_at_a_rebuild` fails on
  "private rebuild", "2.8 minutes" or "about half an hour" in the workflow, the script or the README, so
  the sentence cannot come back in one file while the plan says otherwise.
- **Left alone deliberately.** `progress.md` is a dated journal of what was believed and measured at the
  time - the entries that quote 190 s say so and are superseded by this one. `plan.md` line 962 keeps
  the phrase "corrected 2026-12-03" beside the 190.6 s figure on purpose: it is the correction, not a
  surviving claim. Separately, the README still says the script "refuses the domain project by name",
  which the gating change of the same day made untrue; that is a behaviour claim rather than a cost one,
  is outside this sweep, and is recorded here so it is not lost.
- **What is not claimed.** No run was repeated for this: every corrected number is arithmetic over
  measurements already in this journal (139 mutants x 131 s filter, 390 x 156 s against 137 x 131 +
  179 x 149 + 49 x 11 + 25 x 11).
- **Gate:** the test project builds `-warnaserror` with **0 warnings, 0 errors**, and
  `MutationGateTests`, `PlanDocumentTests`, `MutationTrialTests`, `CiWorkflowTests` and
  `ToolDocumentationTests` report **46 passed, 0 failed, 0 skipped**. Nothing committed and nothing
  pushed.

## 2026-12-03 — The mutation gate counts the mutants it tested, not the rows a report holds

- **What was wrong, in the plan's own figures.** The gate's population was the report's row count, not the
  mutants the run put through the tests: the webhooks shard's report holds 1066 rows for its 18 mutants (1006
  Ignored, 42 CompileError, the other 1048 created but never run), so a budget taken from that run would have
  been 59 times the shard's real size and every survivor a fraction of the number a budget compares. A `Timeout`
  was counted by neither branch either: that report's 18 executed mutants - 14 killed, 3 surviving, 1 timed out -
  were counted as 17, and the mutant that hung the runner vanished from the numbers entirely.
- **Red first, measured.** A report of the same shape (1056 rows: 16 Killed, 2 Timeout, 1 Survived, 1
  NoCoverage, 1030 Ignored, 6 CompileError) run through the counting that was committed reported
  `webhooks|1|16|1|1056` — 1056 mutants, and the two timeouts in neither the kill nor the survivor count
  (16 + 1 + 1 = 18, not 1056).
- **The counting moved into a committed file, because the suite has to run it.** The rule lived in a python
  heredoc inside `scripts/mutation.sh`, which no test can execute. `scripts/mutation-report.pl` now reads every
  JSON document the gate looks at — the run's reports and `mutation/baseline.json`, the budget readers' `field`
  and `entry` modes included — with a closed status table: Killed, Timeout and RuntimeError are detected,
  Survived is a survivor, NoCoverage is never executed, Ignored, CompileError and Pending are counted apart,
  and a status the table has not classified stops the run instead of falling into a branch. Perl rather than the
  heredoc's python because the SDK image the suite runs in carries perl and no python — measured, not assumed:
  `command -v python python3 py` finds nothing there and `perl -MJSON::PP` works.
- **Same fixture through the new reader:** `webhooks|1|18|2|1|20|1036` — 20 mutants, 18 detected (2 of them
  by timeout), the 1036 created-but-never-run rows counted apart. The shell prints detected, survivors, never
  executed, mutants and not counted, so the row and the comparison stay in one place.
- **The old budgets are created-row totals, and here only a ceiling.** Read from plan §9 and this journal, no
  run repeated: the webhooks shard's 1066 rows are 18 mutants (15 detected, 3 surviving); `domain-policy`'s
  148 are 102 (51 killed, 51 surviving) with 46 rows counted apart; privacy's 178 are 158. `mutants` in
  `mutation/baseline.json` is only the ceiling a budget must not exceed, so privacy's 0 survivors still
  compare against it — and it restates itself on privacy's next measurement rather than being rewritten by
  arithmetic here.
- **Pinned by tests rather than by reading.** `MutationGateTests.Only_the_mutants_the_run_tested_are_counted_and_a_timeout_is_detected`
  builds that report and asserts the row; `A_status_the_counting_has_not_classified_stops_the_run` asserts a
  status nobody decided about is refused with no row printed. The first fails on the counting that was committed,
  measured above. Four assertions that pinned the heredoc's python now pin the committed reader, and the README's
  mutant-total sentences moved with them.
- **Gate:** the test project builds `-warnaserror` with **0 warnings, 0 errors**, and `MutationGateTests` with
  `MutationTrialTests`, `PlanDocumentTests` and `ToolDocumentationTests` report **40 passed, 0 failed, 0 skipped**
  in the SDK container; `MUTATION_SELECT=1 ... bash scripts/mutation.sh` runs there with perl and no python, which
  it could not while the budget was read by the heredoc's python.

## 2026-12-03 — The README stops saying the gate refuses an unmeasured project

- **The false claim, and how long it stood.** The gating change earlier the same day made the script gate
  the projects with a budget and report the rest, but the README still said "The domain project has no
  entry, so the script still refuses it by name until it is measured the same way". That sentence was
  flagged here and twice in the session and deliberately left until asked. The paragraph above it made the
  same claim in its refusal list ("a project with no entry"), which the same change had made untrue; that
  one was not flagged, and both are corrected together.
- **Red first.** `MutationGateTests.The_readme_describes_gating_and_reporting_rather_than_refusing_a_project`
  was added before the sentence changed, and failed on the README as committed —
  `Not found: "It no longer refuses a project with no entry"`, 1 failed, 0 passed.
- **What the README says now.** Every run gates the projects that have one and reports the rest instead of
  refusing the list, naming each ungated shard with the command that measures it, and a run in which
  nothing could be gated still fails rather than passing with no number behind it. The refusals that remain
  are a file with no date, an entry that exists without a mutant total, and a budget larger than that
  total — all of them pinned by the script's ordering assertions.
- **Repaired in the same passage.** The mutant paragraph an earlier edit inserted was indented six and eight
  spaces inside a paragraph, which Markdown renders as a code block; it is prose again. A duplicated
  placeholder sentence the rewrite left behind (`The placeholder this file used to hold (9999) ...` twice)
  is gone, checked by reading the section back.
- **Gate:** `MutationGateTests` with `MutationTrialTests`, `PlanDocumentTests` and `ToolDocumentationTests`
  report **41 passed, 0 failed, 0 skipped** against the corrected README, run with `--no-build` over the
  red run's build. Nothing committed and nothing pushed.

## 2026-12-03 — The README names the ungated shards, and says they are still ungated

- **What the sentence said.** After the refusal correction earlier the same day, the README still said the
  "domain project has no entry, so every run gates the projects that have one and reports the rest instead of
  refusing the list: each domain shard is named as ungated" — no shard was named, and the Domain project is
  five shards. A reader could not tell a shard with no budget from one the run leaves out.
- **Whether they are still ungated: yes, read from the files.** `mutation/baseline.json` has one project,
  `privacy` (`mutants` 178, `survivors` 0, `noCoverage` 0); `scripts/mutation.sh` runs six by default —
  `domain-policy`, `domain-operations`, `domain-payment`, `domain-retention`, `domain-webhooks`, `privacy` —
  so all five domain shards have no budget and every run reports them as ungated, until the `measure` dispatch
  input (or `MUTATION_MEASURE=1 MUTATION_PROJECTS=<shard>`) produces a budget for one.
- **Red first.** `MutationGateTests.The_readme_names_every_shard_that_has_no_budget_as_still_ungated` was added
  before the README changed and failed on it: `Not found: "still ungated"`, 1 failed, 0 passed. The first draft
  of the fact did not compile — `\"` inside a verbatim string literal — and was measured as a build failure with
  six errors before that line became a regular string.
- **What it says now.** No domain shard has an entry, so they are still ungated: every run gates `privacy` and
  reports `domain-policy`, `domain-operations`, `domain-payment`, `domain-retention` and `domain-webhooks` as
  ungated, with the command that measures each, and a run in which nothing could be gated still fails. The fact
  derives the five from the baseline and the script's default list rather than naming them by hand, so measuring
  one shard moves it out of that sentence in the same change that records the budget.
- **Gate:** the test project builds `-warnaserror` with **0 warnings, 0 errors**, and `MutationGateTests` with
  `MutationTrialTests`, `PlanDocumentTests` and `ToolDocumentationTests` report **42 passed, 0 failed, 0 skipped**
  against the corrected README, with `--no-build` over the red run's build. Nothing committed and nothing pushed.

## 2026-12-03 — The boundary rows reconcile with the report: seven equality mutants, not nine, and one survivor the list never carried

- **The question.** The policy shard's report counts nine "equality" survivors; the committed boundary list
  carries seven equality rows; the 22-row pass was reduced to 20 distinct mutants. So a survivor or two could
  have been trialled and never written down.
- **Counted from the source.** `RmaPolicyEvaluator.cs` holds eleven equality-family mutant sites: six
  comparison operators whose mutants the report listed as survivors (191 `<`, 229 `<=`, 230 `>=`, 239 `<=`,
  240 `>=`, 249 `> 0`), the null check on 287, and four the rows never carried (66 `== Guid.Empty`,
  115 `> ReturnWindowDays`, 126 `== false`, 140 `warranty is null`).
- **The nine are not nine equality sites.** `IsInWarranty` has exactly two comparison operators, so "four
  boundaries inside `IsInWarranty`" cannot be four equality mutants: the extra two are the `&&` to `||`
  mutants on the same lines 239 and 240, which the same journal sentence records under logical. Six
  comparison mutants + the null check + those two = the report's nine, and all nine are rows here. Per
  site, the report's equality survivors are seven, not nine.
- **Measured, one at a time.** All eleven equality mutants were run through `scripts/mutation-trial.sh`
  against the whole `RmaPolicyEvaluatorTests` class on 2026-12-03: **11 killed, 0 survived**. That includes
  the inverted variant of every covered comparison and the four sites no row carried, so no equality hole is
  open. 66, 126 and 140 are killed by tests that already existed — they were never survivors, and no row for
  them is owed.
- **The one survivor with no row was line 115**, and it is not one of the report's nine: `daysSinceShip >
  window` turned into `>=` was found by the separate hand trial (plan §9) and pinned by
  `The_last_day_of_the_return_window_is_still_inside_it`, but no committed list carried it. It is row 21 now,
  run as written against its named test — `line 115 ... KILLED`, control 44 passed, source restored — and the
  list's header and footer state the reconciliation so the next reader does not re-derive it.
- **What cannot be recovered.** The report itself is a CI artifact (`mutation-reports-<run>-<attempt>`);
  neither it nor `gh` is on this machine, and the pass log kept the line and the test but not the replaced
  text. Which two of its 22 rows repeated therefore remains unknown. This entry does not claim the 22nd row
  was identified; it claims every equality-family survivor is either a row or measured as killed.
- **Gate:** the test project builds `-warnaserror` with **0 errors** over the final tree, `--check` resolves
  **21 rows** against the evaluator, and `MutationTrialTests`, `MutationGateTests`, `PlanDocumentTests` and
  `ToolDocumentationTests` report **42 passed, 0 failed, 0 skipped**. Nothing committed and nothing pushed.

## 2026-12-03 — Both committed trial lists run end to end: 49 rows, 49 killed, both controls green

- **What was run.** `scripts/mutation-trial.sh` over both lists through docker, one mutant at a time: each
  applied alone to `RmaPolicyEvaluator.cs`, the Domain assembly rebuilt, the owning test run, the file
  restored. `policy-strings-and-statements.txt` is 28 rows; `policy-boundaries-and-matching.txt` is 21 - the
  20 distinct mutants of the 22-row pass plus the return-window row (line 115) added in the previous entry.
- **Verdicts.** **28 of 28 KILLED** and **21 of 21 KILLED**, with no SURVIVED, no APPLY-FAILED, no
  BUILD-FAILED and no row without a verdict. Both runs exited 0, and each control pass on the unmutated file
  was **44 passed, 0 skipped**. No row needed fixing.
- **What it proves.** Every row still applies to the line it names and every named test still fails on its
  mutant alone, so the lists are rerunnable evidence rather than a record of one pass. It also re-measures
  line 115 as a committed row, not as a hand mutation.
- **Gate:** the runs are the check; `git diff` on `RmaPolicyEvaluator.cs` is empty afterwards, so the file is
  restored, and the two verdict logs are `/tmp/final-strings.log` and `/tmp/final-boundaries.log`. Nothing
  committed and nothing pushed.

## 2026-12-03 — RmaPolicyEvaluator.IsInWarranty is deleted, and its five pinned rows go with it

- **Why it went.** It was public and documented, and called by nothing: not src, not the tests beyond one
  test written to read it, not the MCP tools, not the wizard, not the docs. The only `IsInWarranty` in the
  product is the unrelated `DeviceLookupResult`/`TriageVerdict` property, which stays. The journal had
  already called deletion the alternative "if it is never meant to be API"; no interface, package or doc
  promises it, so it was never meant to be, and a survivor inside it could only be killed by a test whose
  subject is the dead code itself.
- **What went.** The six-line helper and
  `RmaPolicyEvaluatorTests.IsInWarranty_is_true_only_for_an_active_record_running_today` (its six
  assertions). The five rows that sat inside it — the `Any` to `All`, both comparisons and both `&&` to
  `||` on 239 and 240 — were removed from the boundary list rather than re-pointed, because the mutants can
  no longer exist.
- **Renumbered, not hand-adjusted.** The deletion shifted every row below it by six lines: the boundary list's
  249 became 243 (twice), 269 to 263, 270 to 264, 282 to 276, 286 to 280, 287 to 281, 289 to 283, and the
  strings list's 306 became 300. `--check` resolves 16 boundary rows and 28 strings rows against the
  shortened file, so each row is applying where it says.
- **Measured after the deletion.** The boundary list is now 16 rows — the pass's 20 distinct mutants minus
  these five, plus the return-window row on line 115 — and it was re-run end to end through docker:
  **16 of 16 KILLED**, no survivor and no failed application, with the control at **43 passed, 0 skipped**
  (the class lost exactly the test that was deleted). The strings list was **not** re-run: the deletion
  touches none of its mutants or tests, and `--check` resolves all 28 rows, so its measured 28/28 stands.
- **Gate:** `dotnet build -warnaserror` reports **0 warnings, 0 errors**; the evaluator class,
  `MutationTrialTests`, `MutationGateTests`, `PlanDocumentTests` and `ToolDocumentationTests` report
  **85 passed, 0 failed, 0 skipped**; `git diff` on the evaluator is the six-line deletion and nothing else.
  The plan's row now records the deletion instead of arguing for the pin, and the trial file's header says
  why those five rows are gone. Nothing committed and nothing pushed.

## 2026-12-03 — The strings list re-run on the tree after the deletion: 28 of 28 killed, control green

- **Why it was re-run.** The 28/28 in the previous entry was measured before `RmaPolicyEvaluator.IsInWarranty`
  was deleted, and after the deletion that list was only `--check`ed: the rows applied where they claim, but
  no docker run had re-measured them against the tree that was committed. This closes that gap on commit
  `75d99f3` itself: `scripts/mutation-trial.sh mutation/trials/policy-strings-and-statements.txt`, one mutant
  at a time, each applied alone and the Domain assembly rebuilt between rows.
- **Result.** **28 rows, 28 killed, 0 survived, 0 without a verdict**, no SURVIVED, APPLY-FAILED or
  BUILD-FAILED row, script exit 0. The control pass on the unmutated file was **43 passed, 0 failed,
  0 skipped** - the evaluator class after the deleted helper took its test with it.
- **Per-row verdicts, in file order:**
- `line 61` - `Evaluate_rejects_a_null_request` - KILLED
- `line 70` - `An_empty_device_id_is_not_a_coverage_decision` - KILLED
- `line 78` - `A_fraud_flagged_serial_escalates_rather_than_denying` - KILLED
- `line 83` - `A_fraud_flagged_serial_escalates_rather_than_denying` - KILLED
- `line 84` - `A_fraud_flagged_serial_escalates_rather_than_denying` - KILLED
- `line 96` - `An_existing_open_request_escalates_rather_than_denying` - KILLED
- `line 97` - `An_existing_open_request_escalates_rather_than_denying` - KILLED
- `line 119` - `An_item_shipped_beyond_the_return_window_is_denied` - KILLED
- `line 120` - `An_item_shipped_beyond_the_return_window_is_denied` - KILLED
- `line 132` - `Missing_proof_of_purchase_escalates_and_says_so` - KILLED
- `line 133` - `Missing_proof_of_purchase_escalates_and_says_so` - KILLED
- `line 145` - `Out_of_warranty_device_routes_to_a_paid_repair` - KILLED
- `line 145` - `Out_of_warranty_device_routes_to_a_paid_repair` - KILLED
- `line 150` - `Out_of_warranty_device_routes_to_a_paid_repair` - KILLED
- `line 151` - `Out_of_warranty_device_routes_to_a_paid_repair` - KILLED
- `line 159` - `An_uncovered_tier_routes_to_a_paid_repair` - KILLED
- `line 159` - `An_uncovered_tier_routes_to_a_paid_repair` - KILLED
- `line 164` - `An_uncovered_tier_routes_to_a_paid_repair` - KILLED
- `line 165` - `An_uncovered_tier_routes_to_a_paid_repair` - KILLED
- `line 177` - `A_human_review_region_escalates` - KILLED
- `line 177` - `A_human_review_region_escalates` - KILLED
- `line 182` - `A_human_review_region_escalates` - KILLED
- `line 193` - `Low_confidence_escalates_once_the_lockdown_is_relaxed` - KILLED
- `line 193` - `Low_confidence_escalates_once_the_lockdown_is_relaxed` - KILLED
- `line 198` - `Low_confidence_escalates_once_the_lockdown_is_relaxed` - KILLED
- `line 209` - `In_warranty_device_is_eligible` - KILLED
- `line 222` - `SelectWarranty_rejects_a_null_device` - KILLED
- `line 300` - `A_fraud_flagged_serial_escalates_rather_than_denying` - KILLED
- **Gate:** the run is the check, and it was made on the committed tree: `git status` is clean afterwards,
  so every mutant was restored, and the verdict log is `/tmp/postdelete-strings.log`. With the boundary
  list's 16 of 16 from the previous entry, both committed lists now rest on docker runs against the code as
  committed rather than on `--check` alone. Nothing committed for this entry; nothing pushed.

## 2026-12-03 — The retention shard's four survivors are pinned, and its budget comes from two agreeing runs

- **What the first measurement said.** `MUTATION_MEASURE=1 MUTATION_PROJECTS=domain-retention` on the tree
  as committed: 23 mutants tested, 19 killed, **4 surviving**, 0 never executed, and 11 rows outside the
  population (6 Ignored, 5 CompileError). The four were one mutation, `<=` to `<`, on `McpToolCalls`,
  `ResolvedReviewItems`, `WebhookEvents` and `TriageRefusals`: `EnsureUsable` refuses a zero window, and the
  test that pins that refusal zeroed only `OperatorActions`, so the other four comparisons were never asked
  the one question only they answer.
- **Pinned red first.** Each of the four was applied alone to `Retention.cs`, the owning class run, the file
  restored: each failed exactly `Every_window_is_refused_when_it_is_zero_or_negative(window: "<its window>")`
  with 1 failed and 10 passed, and `git diff` was empty after each. The pin is one theory over the five
  windows and their zero and negative spans, so a window added later is a new row in the same test rather
  than a comparison nobody tests again.
- **Measured twice, and compared mutant for mutant.** Two consecutive runs on the pinned tree, each keeping
  its JSON report: 23 mutants, 23 killed, 0 surviving, 0 never executed in both, 34 report rows each with
  6 Ignored and 5 CompileError. The two reports were compared by file, line, column, mutator and replacement:
  identical mutants, identical statuses, AGREE.
- **The budget is written from those two runs:** `domain-retention` records 23 mutants, 0 survivors and
  0 never executed, dated 2026-12-03. Budgets now arrive one shard at a time, so each entry carries the date
  its own numbers came from and the file carries the newest; `MutationGateTests` refuses an entry with no
  date and one dated after the file's.
- **The gate itself was run, not only the measurement.** `MUTATION_PROJECTS=domain-retention
  scripts/mutation.sh` with the budget in place read the report, printed `detected: 23`, `survivors: 0`,
  `budget: 0 survivors, 0 never executed, of 23 mutants`, and ended `mutation survivors within budget:
  domain-retention`, exit 0. The README now names `privacy` and `domain-retention` as measured and the other
  four shards as ungated, `plan.md` §9's row says the same, and the gate test that lists the ungated shards
  now spells the four out instead of counting five.
- **Gate:** build `-warnaserror` reports 0 warnings and 0 errors; the five affected classes (mutation gate,
  retention policy, plan document, trial rows, the policy evaluator) report **93 passed, 0 failed,
  0 skipped**. Nothing pushed.
## 2026-12-04 — The docs stop quoting the old trial sizes and the deleted evaluator helper

- **What the sweep covered.** `README.md`, `docs/` (one file, `docs/mcp.md`) and `plan.md` were searched for
  the old trial-list sizes (28 and 21 rows, 20 distinct mutants), the old evaluator test counts (44 and 29)
  and any present-tense naming of `RmaPolicyEvaluator.IsInWarranty`. The README and the MCP document held
  none of them: every stale claim was in `plan.md` §9's first decision row, the 16k-character cell that
  carries the mutation workstream's history.
- **What the plan said, and what it says now.** The boundary pass was still described as "22 killed, 0
  survived over 20 distinct mutants ... green at 44 passed", and the strings pass as "back to 29 passed".
  Those were the sizes before the helper and the test that read it were deleted. The cell now says "20
  distinct mutants **at the time**", then states the list the repository runs: **16 rows** — fifteen of the
  twenty plus the return-window boundary on line 115 — and the evaluator class green at **43 passed and 0
  skipped** on both passes. The 22-kills-over-20 sentence stays as history, because that is what that pass
  measured; the current size is stated beside it rather than written over it.
- **The helper is named only as deleted.** `RmaPolicyEvaluator.IsInWarranty` appeared as "a public helper
  nothing in this repository calls" with "five rows went with it"; it now reads "called", says the method is
  **not part of the evaluator's API any more**, and that the name survives only in the notes recording the
  deletion — the trial list's header and the comment in `MutationTrialTests`, both of which are history.
- **One measured sentence lost only its count.** The filter-timing sentence said "the 25
  `RmaPolicyEvaluatorTests` are 0.1 s of it". The class is 43 tests today, so the numeral was dropped rather
  than replaced: the 0.1 s belongs to the run it measured, and writing 43 into it would have claimed a
  measurement that run never made.
- **Gate:** `PlanDocumentTests`, `MutationGateTests`, `MutationTrialTests` and `ToolDocumentationTests` against
  the edited tree: **42 passed, 0 failed, 0 skipped**, exit 0. The 16 and the 43 are not retyped from memory:
  `MutationTrialTests` reads the committed list and asserts 16, and 43 is the control the strings list was
  re-measured with after the deletion. Nothing pushed.
## 2026-12-04 — The payment shard's eleven survivors are pinned, and its budget comes from two agreeing runs

- **What the first measurement said.** The shard had no budget, so it was measured on 2026-12-03 before
  anything was pinned: **35 mutants tested, 24 killed, 11 surviving**, 0 never executed, with 23 rows counted
  apart (9 Ignored, 14 CompileError). The eleven were the two argument guards, the deduplication filter, the
  unanswered line, both halves of the explanation sentence, the operator warning, the already-filed check and
  the money-only assertion - each a decision the tests never asked about.
- **Pinned red first.** Eleven mutants, one applied alone at a time to `PaymentReconciler.cs`, the Domain
  assembly rebuilt and the owning test run: each failed exactly its own test with 1 failed and 10+ passed, and
  `git diff` was empty after every row. Six of the eleven needed a test that did not exist (`A_window_that_is_
  not_positive_is_refused`, `A_take_of_zero_is_refused`, the other-source open item, both halves of the
  explanation, the filed disagreement's log line); the rest were assertions added to tests that already named
  the behaviour but never checked the number.
- **Measured twice, and compared mutant for mutant.** Two consecutive runs on the pinned tree, each keeping
  its JSON report: **35 mutants, 35 killed, 0 surviving, 0 never executed** in both, 58 report rows each with
  9 Ignored and 14 CompileError. Compared by file, line, column, mutator and replacement: identical mutants,
  identical statuses, AGREE.
- **The budget is written from those two runs:** `domain-payment` records 35 mutants, 0 survivors and
  0 never executed, dated 2026-12-03. The ungated list drops to three - `domain-policy`, `domain-operations`
  and `domain-webhooks` - in the README, plan §9 and `MutationGateTests`.
- **The gate was read from the run, not assumed.** `MUTATION_PROJECTS=domain-payment scripts/mutation.sh`
  against the committed report printed `detected: 35`, `survivors: 0`,
  `budget: 0 survivors, 0 never executed, of 35 mutants` and ended
  `mutation survivors within budget: domain-payment`. The runner restart that interrupted the poll left the
  exit code unread, so the log is what says the comparison ran and passed; the last line is the script's own
  success line.
- **Gate:** build `-warnaserror` reported 0 warnings and 0 errors; `MutationGateTests|PlanDocumentTests`
  reported **33 passed, 0 failed, 0 skipped**. Nothing pushed.
## 2026-12-04 — The webhooks shard's guard is pinned red first, and its budget records the two mutants it cannot kill

- **What the probe had left.** Three survivors on the repointed shard: the
  `ArgumentNullException.ThrowIfNull(delivery)` guard, an explicit `RollbackAsync` and the blank-number
  `return` in `LinkAsync`. Only the first is a hole: with it gone a null delivery is dereferenced inside
  the transaction and answers with a `NullReferenceException` from the first property read, which says
  "a bug" instead of "you passed nothing".
- **Pinned red first.** `WebhookEventLedgerTests.A_null_delivery_is_refused_before_anything_is_opened`
  asserts the caller error. The guard was then applied alone - the line removed, the Data assembly
  rebuilt, the one test run against a live Postgres: **1 failed, 0 passed**, with the stack going through
  the execution strategy to `delivery.EventId`, and the file restored afterwards (`git diff` showed only
  the new test). The unmutated tree passes the same test, 1 passed and 0 skipped.
- **The other two are equivalent, and the budget says so instead of pretending they are not.** Removing
  the explicit `RollbackAsync` changes nothing, because `await using` rolls the transaction back on
  dispose; removing the blank-number `return` runs a query that matches nothing and the next guard
  returns. Both survived in both measurement runs, which is the evidence for the claim. Recording two
  survivors keeps that honest - a third survivor takes the shard over budget and fails the gate - and
  `MutationGateTests.The_webhooks_budget_records_the_two_equivalent_mutants_it_cannot_kill` pins the two
  so nobody has to remember why they are there.
- **Measured twice, and compared mutant for mutant.** Two consecutive runs on the pinned tree, each
  keeping its JSON report: **18 mutants, 16 detected (15 killed and one timeout), 2 surviving, 0 never
  executed** in both, 1066 report rows each with 1006 Ignored and 42 CompileError. Compared by file, line,
  column, mutator and replacement: identical mutants, identical statuses, AGREE.
- **The budget is written from those two runs:** `domain-webhooks` records 18 mutants, 2 survivors and
  0 never executed, dated 2026-12-04. The ungated list drops to two - `domain-policy` and
  `domain-operations` - in the README, plan §9 and `MutationGateTests`.
- **The gate itself was run.** `MUTATION_PROJECTS=domain-webhooks bash ./scripts/mutation.sh` with the budget in
  place printed `detected: 16`, `survivors: 2`, `budget: 2 survivors, 0 never executed, of 18 mutants` and
  ended `mutation survivors within budget: domain-webhooks`, exit 0.
- **Gate:** build `-warnaserror` reported 0 warnings and 0 errors; `MutationGateTests` reported **33
  passed, 0 failed, 0 skipped** and `WebhookEventLedgerTests` **5 passed, 0 failed, 0 skipped**. Nothing
  pushed.

## 2026-12-04 — The mutation night is one job per shard, because six shards are more than one job may take

The nightly ran every shard in one job against a ceiling GitHub enforces per job. Costed from this
runner's own policy run — 121.6 minutes for 139 created and 102 tested mutants, which is 0.407 s of
wall per filter-second — the five domain shards are about 312 minutes and the privacy shard roughly
156 more, so the sum is about 7.8 hours against 360. A cancelled Stryker writes no JSON, the report is
written into a temporary tree the script deletes on the way out, and the upload step then finds an
empty directory: that night would leave no report to compare, so no budget could be written from it,
and no shard would have had the ceiling it could have used alone.

- **The operations shard itself fits, so it is not split.** Its 179 mutants at the policy shard's costs
  are 157 to 243 minutes depending on how the filter is scaled — 81.4 s a tested mutant from
  operations' 149 s filter against policy's 131 s — and 254 minutes with the analysis and first build,
  against 360. Break-even is 120.7 s a tested mutant, 1.5x the scaled estimate, so it would have to be
  half again as expensive per mutant to reach the ceiling. Splitting it would have cost two budget
  entries and a partition test for headroom nobody needs.
- **The change.** `mutation.yml` declares a `project` matrix over the six shards with
  `fail-fast: false`, sets `MUTATION_PROJECTS: ${{ matrix.project }}` per job, names each artifact
  `mutation-reports-<shard>-<run>-<attempt>`, and leaves the 360-minute timeout on the job that now
  reaches it. The `projects` dispatch input still selects which shards run, but its default is empty
  and the selection is a step condition rather than a job one: `jobs.<job_id>.if` is evaluated
  before the matrix expands, and naming `matrix` there does not skip a shard — it makes the workflow
  invalid ("Unrecognized named-value: 'matrix'"), so the gate would have stopped running
  altogether. That was the first cut of this change, written with a fallback list in a job-level
  condition, and it is why neither a job-level condition nor a second copy of the shard list exists
  now: the matrix is the only copy, a run naming no projects is every shard, and the test fails if a
  shard name appears anywhere else in the workflow or if a job-level `if:` names `matrix`.
- **Gate:** build `-warnaserror` reported 0 warnings and 0 errors; `MutationGateTests` reported **34
  passed, 0 failed, 0 skipped**, the new one being
  `The_nightly_is_one_job_per_shard_so_a_cancelled_shard_costs_one_report`, which also asserts that
  the matrix and `mutation/stryker-*.json` are the same set because a config no job runs is a budget
  nothing compares. The workflow also parses and reads back as intended: a matrix of six, `fail-fast`
  false, `timeout-minutes: 360`, and the shard in the artifact name. This change is not pushed.

## 2026-12-04 — A mutation job is named for its shard, and one that ran nothing says so

The matrix expands whether or not a dispatch wants every shard — the selection has to be a step
condition, because `matrix` is not available in `jobs.<job_id>.if` — so a one-project dispatch starts
six jobs and five of them skip the only step that does work. All six were called `mutation` and all six
showed a green tick, which is a dispatch of one shard that reads as six gated shards; a skipped step
does not appear in a run's check list at all, so those five had nothing on their face saying they had
done nothing, and the evidence was a log nobody opened.

- **The change.** The job is named `mutation <shard>`, and `mutation <shard> - not named by this
  dispatch` when the dispatch named others. The mark is the negation of the step condition, and the
  name and the two step conditions share one membership test — `contains(format(' {0} ',
  github.event.inputs.projects), format(' {0} ', matrix.project))` — so the name cannot claim a shard the
  run skipped. A job the dispatch did not name also runs a step named `Skipped Mutation-test <shard>
  against its committed budget - this dispatch named <list>` that prints nothing was measured or gated,
  so the job's face and its log both say which step it stood in for.
- **Gate:** build `-warnaserror` reported 0 warnings and 0 errors; `MutationGateTests` reported **35
  passed, 0 failed, 0 skipped**, the new fact being
  `A_job_is_named_after_its_shard_and_an_unselected_job_says_what_it_skipped`, which also holds the
  three readers of the selection to one membership test and the skip condition to the exact negation of
  the run's. Proved red first: with the job's `name:` line removed the fact fails on the missing name,
  and with the skip condition un-negated it fails on the conditioned pair; the file was restored and the
  suite passes. Nothing pushed.

## 2026-12-04 — The operator service gets the tests its mutation report said it had none of

The operations shard's first report — 141 tested mutants, 4 h 53 m of runner time — came back with **79
surviving and 62 killed**. Mapped mutant by mutant onto `Operations.cs`, they were almost all one shape:
a refusal whose `false` was flipped to `true`, or the sentence beside it emptied, with nothing in the
suite asserting either. The reason is that `OperatorService` had no test class of its own;
`RequestConcurrencyTests` drives its two money transitions against PostgreSQL and every other branch was
reached by accident if at all. A budget of 79 survivors is not a budget, it is a list of holes, so the
second measurement was cancelled (`47442290794`) rather than spending another five hours measuring a tree
that was about to change.

- **The change.** `tests/AIEnabledRma.Tests/OperatorServiceTests.cs`: 55 cases over in-memory doubles.
  Each refusal is pinned with its exact wording — the status-naming receive message, the blank-note,
  wrong-status, no-fee and provider-refused captures, the reason-required and moved-on voids, the
  not-found, blank-resolution and already-resolved review items — plus the success messages, and the
  audit row of every attempt: who, which action, the target the operator typed, the detail, `Succeeded`,
  and that it was saved exactly once (twice on the conflict path). Both halves of the fee guard are
  covered and so is its zero boundary; the five voided statuses are a case each because the guard is one
  chained pattern; the operator name, cancellation reason, inspection note and resolution are checked at
  and past their column bounds; the log line is checked to end `ok` on a success and `refused` on a
  refusal; and the three conflict paths are reached by telling the unit of work to lose a chosen save.
- **The doubles.** `FakeRmaRepository` gained `GuardedTransitionCommits` so a test can be the second
  writer the row lock refuses, and `FakePaymentGateway` gained `CaptureResult`/`VoidResult` so a provider
  can refuse with a reason and with none; both default to the behaviour every existing test relies on.
  `OperatorServiceTests` is added to `domain-operations`'s `test-case-filter`, which the reachability fact
  in `MutationGateTests` requires of a test file that constructs the shard's types.
- **Why not a live database.** A mutant pays the filter its shard runs, and that filter is already 149 s;
  fifty-five tests that each created a database would add a minute to each of the shard's mutants. The
  concurrency token itself stays proved where only real rows can prove it.
- **Four mutants are expected to be equivalent**, and are to be recorded rather than pinned: the
  always-`ConflictDetail` arm of the return-conflict detail and its `" "`, the always-`Truncate` arm of
  the money-transition detail, and the `resolution is null` arm of the review-item detail. Each needs a
  caller that cannot exist — a non-null detail in the non-money conflict catch, a null detail in the
  guarded one, a blank resolution that conflicts. The measurement decides whether that is true.
- **Gate:** build `-warnaserror` reported 0 warnings and 0 errors; `OperatorServiceTests` **55 passed, 0
  failed, 0 skipped**, and with `MutationGateTests` and `RequestConcurrencyTests` **97 passed, 0 failed, 0
  skipped**. Three pins were proved red on their own mutants before that: the blank-note refusal flipped
  to `true` failed `Capturing_without_an_inspection_note_is_refused`, `"Marked as received."` emptied
  failed the receive success fact, and `ignoreCase: false` flipped to `true` failed the mismatch-reason
  theory — each applied alone with `Operations.cs` restored byte-identical afterwards. The other 76 are
  proved only by the mutation report, which has not run. Nothing pushed, and no second operations measurement is queued.

## 2026-12-05 — The operations detail arms are one expression with both arms reached, and the shard's survivors are measured

The previous entry expected four of the operations shard's 79 survivors to be equivalent and to be
recorded rather than pinned: the always-`ConflictDetail` arm of the return-conflict detail and the `" "`
inside it, the always-`Truncate` arm of the money-transition detail, and the `resolution is null` arm of
the review-item detail. Each was equivalent at its own site, and the proof is enumeration rather than
assertion: `ResolveReviewItemAsync` can reach its catch only past the `IsNullOrWhiteSpace(resolution)`
guard, `OnRequestAsync`'s catch runs only for the one caller that has no detail to pass because
`moneyMoves: true` returns through `GuardedAsync` first, and `GuardedAsync`'s one caller is that same
branch, whose note and reason are refused when blank. Plan §9 carries the four proofs. The restructure
is still the fix, because those proofs rested on the callers that exist and the one expression does not.

- **The change.** The three conflict details were the same expression written three times. They are one
  now: `ConflictDetailWith(string? detail)`, called by the review catch, the return catch and the guarded
  transition. Its null arm is reached through the public API by a receive that loses the race, and its
  other arm by a capture that loses the lock; `Another_writer_changing_the_return_refuses_the_action_and_audits_the_refusal`
  asserts the first and `A_money_transition_that_lost_the_lock_is_refused_before_the_provider_and_audited`
  the second. No arm is left to a claim about a caller.
- **The boundary nothing could separate.** `Truncate` was `value.Length <= max ? value : value[..max]`,
  which produced two survivors: always take the value, and the `<` mutant. The second is equal at the
  bound because a value exactly at the bound is its own slice, so no test can tell the two answers
  apart. It is `value[..Math.Min(value.Length, max)]` now — no comparison, no mutant.
- **What left the population.** Fourteen of the report's 79 survivors: six conditional, three equality
  and three `" "` mutants from the three ternaries, and the two `Truncate` boundary mutants. By the same
  arithmetic the shard's 141 tested mutants become 131 — twelve and two leave, four are created by the
  single expression — and the next report decides that number rather than this note. None of the
  fourteen is recorded as equivalent, because none of them exists.
- **The rows.** `mutation/trials/operations-service.txt` holds all 69 survivors the restructure left:
  the report's 65 that still exist plus the four the one expression creates, one mutant per line with
  the one test that owns it, and a header that records the verdict so a reader does not have to infer
  it. Nine are written from the region the report records rather than the region's
  own line, because a row is one line — the `or` before `Closed` in the void guard, three statement
  mutants on `LogWarning` calls (one line each now, like the `LogInformation` calls beside them), their
  three message mutants, and the two block removals of a one-statement block, written as deleting that
  statement, which is the same program. `MutationTrialTests` counts the list and `--check`s it against
  `Operations.cs`, each list against its own file and project.
- **Measured, one at a time.** `scripts/mutation-trial.sh mutation/trials/operations-service.txt
  --file src/AIEnabledRma.Domain/Operations/Operations.cs --project
  src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj --control OperatorServiceTests`: each mutant
  applied alone, the Domain assembly rebuilt, the owning test run. **69 rows, 69 killed, 0 survived, 0
  without a verdict**, and `OperatorServiceTests` green on the unmutated file. One row had first been
  pointed at the wrong one of the two `UpdatedAtUtc` writes by the generator that produced the list; it
  survived the test it had been given, was corrected to line 348, and the whole list was run again end
  to end rather than patched in place. Eighteen rows named a test prefix that matched two methods rather
  than the one test that owns the mutant; they name that test now and were re-measured under those exact
  filters — **18 rows, 18 killed**, control green — because a narrower filter is a different claim from
  the one the first pass measured.
- **Gate:** build `-warnaserror` reported 0 warnings and 0 errors; the whole test project ran **829
  passed, 0 failed, 0 skipped**; the trial above reported 69 killed with its control green. The operations budget still needs
  two agreeing reports at one commit, which is the runner's hours, not this host's minutes, so
  `domain-operations` stays ungated and unrecorded in `mutation/baseline.json`.

## 2026-12-05 — The policy shard's second report is not comparable, and its one disagreement is not a kill

The policy budget was to be written from run 14 (`47391959299`, `fd9b9c5`, **95 tested, 94 killed, 1
survived**, 46 rows excluded) once run 15 (`47442123576`, `d41d7d8`, artifact
`mutation-reports-domain-policy-47442123576-1`, **95 tested, 95 killed**, the same 46 excluded) agreed
with it. It does not. Both reports hold the same 141 mutant rows — keyed by file, start and end
position, mutator and replacement, not by line alone — and differ on exactly one status.

- **The disagreement.** `RmaPolicyEvaluator.cs:305:18` — the `String mutation` that replaces
  `ruleId = string.Empty;` with `"Stryker was here!"` in `MatchesFraudIndicator`'s not-found exit — is
  **Survived** in run 14 and **Killed** in run 15. Every other row has the same status, and the two
  trees differ only in the workflow, README, plan, progress and `MutationGateTests`, none of which is
  the policy source or its filter.
- **Its killer is one test, and it "killed" thirty mutants.** The `killedBy` sets differ on 30 mutants,
  and every difference is the same id added and nothing removed from either side:
  `1c4fbe3106ee57512ba9ca40d540d398099cddd70c0f7e513a3b5df30057feb1`, which is
  `AIEnabledRma.Tests.WebWizardTests.A_draft_past_the_capability_window_refuses_every_step`. It is the
  only killer of the 305:18 mutant and the thirtieth extra attribution: one test failing in a subset of
  the mutant sessions, not thirty mutants being caught by what that test asserts.
- **It does not reproduce.** The mutant was applied alone to `RmaPolicyEvaluator.cs` on this tree, the
  Domain assembly rebuilt (0 warnings, 0 errors), and the shard's whole filter run — the five classes
  `RmaPolicyEvaluatorTests`, `RmaWorkflowTests`, `McpPolicyToolTests`, `RequestConcurrencyTests` and
  `WebWizardTests`: `dotnet test` printed `Passed!`, so the trial's verdict is **SURVIVED**, with the
  unmutated `RmaPolicyEvaluatorTests` control green at **43 passed, 0 failed, 0 skipped**.
- **Why it cannot be a kill.** The mutation writes the `out` parameter on the path where
  `MatchesFraudIndicator` returns false, and the only caller reads `ruleId` inside
  `if (MatchesFraudIndicator(...))`, so the value never reaches an assertion. Run 14's survivor is the
  reading that matches the code, and the policy trial list has always excluded this mutant — its 29th
  survivor, an `out` parameter nobody reads.
- **What follows.** No budget is written from a pair that disagrees, so `domain-policy` stays ungated,
  and `mutation/baseline.json`, the README, plan §9 and `MutationGateTests` are unchanged. A third
  report at `d41d7d8` — a nightly run, or a fresh dispatch — can pair with run 14 or run 15, and a
  second kill of 305:18 would still not be evidence until it reproduces here.
- **Gate:** the comparison covers the same 141 keys and reports **1 status difference** and **30
  `killedBy` differences**, all of them that one id; the local trial ran **1 mutant, 0 killed, 1
  survived** with its control green; no source, budget or ungated list changed.

## 2026-12-05 — The policy report's 30 extra killers were one clock read two ways, not a misattribution

`WebWizardTests.A_draft_past_the_capability_window_refuses_every_step` is named as a killer on 48 of
the policy shard's 95 tested mutants in run 15 and on 18 in run 14. It is a real failure of that
test, not Stryker putting a name on a session it could not attribute: the test backdated the draft
from the wall clock while the host compares against a clock frozen at the fixture's anchor.

- **The two clocks.** `SeedAnchor` is read once per test process from the wall clock, and the host is
  pinned to it: `WizardFactory` freezes both `TimeProvider` and `IClock` at the anchor's midnight.
  The test wrote `DateTimeOffset.UtcNow.AddDays(-31)`, the wall clock, so the age `RefuseIfExpired`
  sees is 31 days minus however much of the anchor day has already run — between 30 and 31 days —
  against a 30-day `CapabilityExpiryDays`. That refuses the link all day and stops refusing it at
  00:00 UTC: the draft is then only 30 days old to the host, `<= expiry` holds, and the page is 200.
- **Why a tail and not a session.** The MTP test host is started once for the whole run — the policy
  job's log carries exactly one "Microsoft Test Platform testrunner is currently in preview" and one
  "simulated build failed" line, a single start at 22:54:17Z, for 95 tested mutants — so one anchor
  served every session. Run 15 began 22:53:53Z on 2026-12-04 and ended 00:42:32Z on 2026-12-05,
  which puts every session after midnight on the wrong side: ids 1491–1538, the run's last 30 tested
  mutants, all name this test, and no tested mutant below 1491 does beyond the ones run 14 also
  names.
- **The other 18 are the test doing its job.** They are named in run 14 as well (1407, 1411, 1414,
  1420, 1425, 1429, 1430, 1432, 1436, 1459, 1463, 1498, 1500, 1501, 1502, 1528, 1529, 1538), none is
  only in run 14, and run 14 ran 17:54–19:48Z without ever crossing midnight: there the wizard really
  does fail under those mutants and the test catches it.
- **The reproduction, measured.** With the anchor moved one day back — a host started yesterday and a
  wall clock past midnight — the unchanged test failed at `WebWizardTests.cs:1821`,
  `Assert.Equal() Failure: Expected: Gone, Actual: OK`. With the backdate taken from
  `AnchorInstant.AddDays(-31)` it passed under the same shifted anchor (1 passed, 9 s); with the
  anchor restored to today the whole class is green at **35 passed, 0 failed, 0 skipped**.
- **What it is now.** The backdate hangs off `AnchorInstant`, the same instant the host freezes its
  clock at, so the age is exactly 31 days whatever the wall clock says and however long the test host
  lives. Run 15's 305:18 kill stays what it was measured as — a session that ran after midnight — the
  disagreement between runs 14 and 15 is explained rather than averaged, and it is still not a
  budget.
- **The same flake could have reached an operations report.** That shard's filter names
  `WebWizardTests` too, so its job crossing midnight would have polluted its killer sets the same
  way; the two running now (04:17Z and 14:18Z) do not cross midnight, and a same-day host sees the
  same 410 from the fixed backdate as from the old one, so their results are unaffected by this
  change.
- **Gate:** `WebWizardTests` **35 passed, 0 failed, 0 skipped** on the restored anchor; the
  shifted-anchor run failed before the change and passed after it at the same assertion; the diff is
  the one backdate line and its comment.

## 2026-12-05 — The operations trial reads as one pass again

The operations entry above records two measurements of `mutation/trials/operations-service.txt`: the
whole 69-row list, and then the 18 rows whose test names had been narrowed from a prefix to the one
method that owns the mutant. Both passes were real, but the verdict in the list's header was drawn
from the two of them, so no single run had ever exercised the rows as they are committed. The list
was run once more, end to end, with the command now in its header:

    scripts/mutation-trial.sh mutation/trials/operations-service.txt \
      --file src/AIEnabledRma.Domain/Operations/Operations.cs \
      --project src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj \
      --control OperatorServiceTests --log mutation/trials/operations-service.log

**69 rows, 69 killed, 0 survived, 0 without a verdict**, and `OperatorServiceTests` green on the
unmutated file at **55 passed, 0 failed, 0 skipped**.

- **The log is committed beside the rows.** `mutation/trials/operations-service.log` is that run as
  the script wrote it: the file, project, control and list it ran against, one `line | old | new |
  test | verdict` row per mutant in list order, and the control's `Passed!` line — 69 rows and 69
  `KILLED` verdicts, so the evidence is one file a reader can follow top to bottom instead of two
  passes guessed at from a count.
- **The rows themselves did not change.** This pass covers the same 69 mutants the restructure left,
  the same ones the earlier passes covered; it is a rerun for the record, not a new list. The script
  refuses a short run — a row that produces no verdict fails the pass — so 69 logged rows are 69
  applied mutants.
- **Gate:** 69 rows, 69 killed, 0 survived, 0 without a verdict; control `OperatorServiceTests` 55
  passed, 0 failed, 0 skipped; `MutationTrialTests` still counts 69 rows in the list and still
  resolves every row against `Operations.cs`.

## 2026-12-05 — The workflow's concurrency group is per shard, so a dispatch cannot cancel another shard's run

- **The loss.** The 04:34:53Z `domain-policy` dispatch (`47479411032`) joined the workflow's single
  concurrency group `mutation-mutation`, where the second `domain-operations` measurement
  (`47477934990`, queued 04:18:27Z behind the running `47477823619`) was waiting. GitHub cancels a
  waiting run when a newer one joins the same group, so it went at 04:34:55Z — two seconds after the
  dispatch, before any job started, which is why that report was never written. `cancel-in-progress:
  false` did not prevent it: the flag protects a running job, and this one was pending.
- **The fix.** `concurrency` moved onto the job, `group: mutation-${{ github.workflow }}-
  ${{ matrix.project }}` with `cancel-in-progress: false` unchanged, because a workflow-level block
  cannot see `matrix`. Two dispatches for one shard still queue behind each other and still replace
  each other's waiting run — that is one shard measuring twice, and the newer dispatch is the one to
  keep — while a dispatch for one shard no longer meets another shard's.
- **Held by a test.** `MutationGateTests.The_concurrency_group_is_per_shard_so_one_dispatch_cannot_displace_another`
  fails if a workflow-level `concurrency:` returns, if the job's group stops naming `matrix.project`,
  or if `cancel-in-progress` stops being `false`. On the previous workflow it fails with
  `Assert.DoesNotMatch() Failure: Match found`; on this one it passes.
- **The operations pair is re-queued at one tag, on this commit rather than on `1699969`.** The
  cancelled run was to have been the second of the two reports a budget is written from, so
  `domain-operations` has one measurement in flight (`47477823619`, at `1699969`) and no pair. Both
  reports will come from one tag at the commit that carries this workflow — `operations-measure-per-
  shard` — because a tag is also the workflow that runs: a tag on `1699969` still carries the single
  group, and the two dispatches on it would queue behind each other where the newer cancels the
  older, which is the bug being fixed. On this commit they land in two groups, run at once on two
  runners, and both measure the tree the expires-draft fix left. `47477823619` stays as evidence but
  is not half of the pair. The pending `domain-policy` run on `policy-measure-d41d7d8` is queued
  already and untouched by the change.
- **Gate:** `MutationGateTests` + `MutationTrialTests` **44 passed, 0 failed, 0 skipped**, the new
  test red on the old workflow (`1 failed, 0 passed`, 132 ms) and green on this one.

## 2026-12-05 — The expired-draft clock mix was the only one in the mutation shards

The defect `WebWizardTests` had — a host pinned to an anchor read from the wall clock, compared
against data read from the wall clock at another instant — was looked for in every test class the six
`mutation/stryker-*.json` filters name. It appears once.

- **Where a frozen clock exists at all.** `WebWizardTests` is the only class in the suite that installs
  one: `WizardFactory` registers a `FrozenTimeProvider` and a `ClockOver` at the anchor's midnight, so
  one anchor serves every session of a run. Its single remaining wall-clock read is `SeedAnchor`
  itself, which is safe precisely because the host and the seed data are both pinned to it, and the
  backdate is now taken from `AnchorInstant` (`5ab79f6`, pushed in `f0fa18f`).
- **Everything else starts from a literal or reads the wall clock on both sides.** The clock-taking
  classes agree on a fixed instant: `RmaWorkflowTests` (`Now = 2026-09-29T12:00Z`), `RequestConcurrencyTests`
  and `PaymentReconciliationTests` (`2026-11-22T09:00Z`), `OperatorServiceTests` (`Now`, `Later =
  Now.AddHours(1)`), `RmaPolicyEvaluatorTests` (`Today = 2026-09-29`), and `McpPolicyToolTests`, whose
  dates arrive as arguments (`"2026-09-29"`). The rest take no clock: `OperatorPolicyTests`,
  `PaymentMismatchReasonTests`, `ReviewItemMoneyTests`, `DbAdminReviewQueueReportTests`,
  `DbAdminStatsTests`, `DbAdminReconcileReportTests`, `RetentionPruneTests`, `RetentionPolicyTests`,
  `PiiRedactorTests`.
- **The wall-clock reads inside a filter, each read in full.** `WebhookEventLedgerTests` stamps
  `ReceivedAtUtc`/`CreatedAtUtc` on rows it inserts and asserts identity, effects and linkage;
  `EfWebhookEventLedger` reads no clock at all, so nothing compares a stamped row to a frozen instant.
  `WebhookDedupeTests` signs a delivery with `DateTimeOffset.UtcNow.ToUnixTimeSeconds()` and the host
  validates against `TimeProvider.System` — the same clock on both sides, minutes-wide window.
  `TriageRefusalTests`, the one class the privacy filter names by a method (`..._stored_with_the_statement_the_pipeline_redacted`),
  builds `new FakeClock(DateTimeOffset.UtcNow)` and stamps rows at `DateTimeOffset.UtcNow` in the same
  instant; its seven reads are otherwise one `now` per test, offset by days and read back through
  `AddDays(-7)`/`AddDays(-30)` cutoffs, and the one comparison to the wall clock allows five minutes of
  drift, so a second between the two cannot change a verdict.
- **What this buys.** No shard's result can change with the hour its job started, so the two policy
  reports now running at `f0fa18f` and run 14 are a like-for-like comparison — which is what the
  95/1/0 budget waits on.
- **Gate:** the five `DateTime.UtcNow`/`DateTimeOffset.UtcNow` reads in `WebhookEventLedgerTests` (4)
  and `WebhookDedupeTests` (1), the one in `WebWizardTests` (1, `SeedAnchor`) and the seven in
  `TriageRefusalTests` are every wall-clock read in the classes and methods the six filters name, each
  read at the line it is used; no source or test file changed by the audit.

## 2026-12-05 — Re-checked locally: the expired-draft failure is time, not flake, and the runs in flight cannot meet it

- **Not flaky.** `WebWizardTests.A_draft_past_the_capability_window_refuses_every_step` was run five
  times against the current tree on this host: **5 passed, 0 failed** (8–14 s each). It fails for one
  reason and for a whole tail of a run, which is the shape of a clock read, not of a race.
- **Not a Stryker attribution defect.** `killedBy` names the tests that failed in a session, and the
  failure here is the test's own — `Assert.Equal() Failure: Expected: Gone, Actual: OK` — reproduced
  on this host by moving the fixture's anchor one day back, which is exactly a host that started
  yesterday and a wall clock past midnight.
- **Time-dependent, and now immune.** With the backdate taken from `AnchorInstant` (`5ab79f6`), the
  same shifted-anchor run passes — **1 passed, 18 s** — for the case that failed before the fix,
  because the age is exactly 31 days against the host's frozen clock whatever the wall clock says.
- **Which in-flight runs could meet it.** `47484013637` (policy, `f0fa18f`, in progress) and
  `47484022318` (policy, `f0fa18f`, pending) carry the fixed test. `47477823619` (operations,
  `1699969`) and the stale `47479411032` (policy, `d41d7d8`) carry the pre-fix one — but the defect
  needs a session anchored on a previous UTC day, so a job is at risk only if it runs past 00:00Z:
  `47477823619` started 04:17:12Z against a 360-minute ceiling, and even its last session sees a
  31-day draft aged 30.6–30.8 days by the frozen clock; `47479411032` can start no earlier than that
  run ends (~10:17Z) and is two hours. Both finish on 2026-12-05, so neither report can carry the
  tail that run 15 did.
- **Gate:** 5/5 green at the current anchor and 1/1 green in the shifted-anchor (post-midnight) case,
  working tree clean; no source, test or workflow file changed by this check and no run was
  dispatched.

## 2026-12-05 — The two `domain-operations` measurements, and where their reports are

Both were dispatched with `projects=domain-operations` and `measure=true` at `1699969`
(`1699969ec98172bb049e28410c0fdf6eccc212aa`) on `main`, to be the two reports a budget is written
from. One is still running and the other never started.

- **`47477823619`** — created and started 2026-12-05T04:17:12Z, attempt 1. The job `mutation
  domain-operations` is in progress; the other five completed as "... - not named by this dispatch".
  Its ceiling is 360 minutes, so it ends by 10:17:12Z. On success its report is the artifact
  `mutation-reports-domain-operations-47477823619-1` — the upload step names artifacts
  `mutation-reports-<project>-<run id>-<attempt>`, retention 30 days.
- **`47477934990`** — created 2026-12-05T04:18:27Z, attempt 1, and **cancelled at 04:34:55Z with no
  job ever started**: it was pending in the workflow's then-single concurrency group
  `mutation-mutation`, and the 04:34:53Z `domain-policy` dispatch (`47479411032`) displaced it. It has
  no artifact and never will; the cause is recorded under the concurrency entry above.
- **How to find them later.** Repository `bobhuang1/AIEnabledRMA`, workflow `mutation.yml`;
  `GET /repos/bobhuang1/AIEnabledRMA/actions/runs/47477823619` and `.../47477934990`, artifacts at
  `.../actions/runs/<id>/artifacts`.
- **How the report is counted.** Download the artifact into `mutation-reports/domain-operations/` and
  run `perl scripts/mutation-report.pl count mutation-reports/domain-operations domain-operations`,
  which prints `project|survived|detected|timedout|never|mutants|excluded`.
- **What the pair is.** One report and no second, so `domain-operations` still has no pair. `1699969`
  predates `5ab79f6`, so its `WebWizardTests` still carries the expired-draft clock defect — harmless
  for a job that ends before 00:00Z, which this one does, but it means the two reports should come
  from one tag on a tree that carries the fix. That plan is `operations-measure-per-shard`, with both
  dispatches on it (the concurrency entry above).
- **Gate:** the ids, heads, timestamps, job states and artifact lists above were read from the API at
  2026-12-05T05:38Z; no run was dispatched and no source file changed by this entry.

## 2026-12-05 — The wizard fixture's clock is held to one wall-clock read

- **The two questions are one cause.** The 30 extra killers in run 15 are the tested mutants with id
  ≥ 1491 — the run's post-midnight tail (22:53:53Z on 2026-12-04 to 00:42:32Z on 2026-12-05, one MTP
  host for the whole run, so one anchor). The disagreement at `RmaPolicyEvaluator.cs:305:18` is the
  same event: that mutant is id 1537, inside that tail, and
  `WebWizardTests.A_draft_past_the_capability_window_refuses_every_step` is the only killer the run
  15 report lists for it — a test failing on its own `Expected: Gone, Actual: OK`, not a mutant
  anyone caught. Applied alone on this host the mutant survives, which is what run 14 recorded.
- **The fix is `5ab79f6`** (in `f0fa18f`, on `origin/main`): the draft is backdated from
  `AnchorInstant`, the instant the host's clock is frozen at, so the age is exactly 31 days whatever
  the wall clock says.
- **Held by a test.** `MutationGateTests.The_wizard_fixture_reads_the_wall_clock_only_where_it_pins_the_host`
  reads `WebWizardTests.cs` and fails if `DateTimeOffset.UtcNow` appears anywhere, or if
  `DateTime.UtcNow` appears anywhere but the `SeedAnchor` line — the one read the host and the seed
  data share.
- **Red first.** With the line reverted to `DateTimeOffset.UtcNow.AddDays(-31)` the guard failed —
  `Assert.DoesNotContain() Failure: Sub-string found`, **1 failed, 0 passed, 151 ms**; on the
  committed file it passes (**238 ms**), and after restoring the file it passes again (**209 ms**).
- **Measured with the mutant in place.** Applied alone to `RmaPolicyEvaluator.cs` line 305, the
  shard's whole filter passes: **145 passed, 0 failed, 0 skipped, 2 m 58 s** at the current anchor,
  and **145 passed, 0 failed, 2 m 49 s** with the anchor a day back — the post-midnight condition that
  used to fail this test. The mutant survives either way, which is what run 14 recorded and what the
  budget will carry as its one equivalent survivor.
- **Why it does not disturb the pair in flight.** `MutationGateTests` is not named by any
  `mutation/stryker-*.json` filter, so the two policy reports running at `f0fa18f` still measure the
  same test set, and the next measurement carries both the fix and this guard.
- **Gate:** guard 1 passed on the committed tree and 1 failed on the reverted line, each run's count
  above; working tree clean apart from this entry and the guard.

## 2026-12-05 — A stub job cannot take the group of the shard it is not measuring

The measurement pair dispatched at 06:07Z lost its second policy run to the pair's own sibling.
`47484022318` (domain-policy at `f0fa18f`) was cancelled at 06:07:53Z, two seconds after the
domain-operations dispatch `47487315990` queued at 06:07:51Z, with `cancel-in-progress: false` set and
different shards involved. `47487315990`'s job list says how: `mutation domain-policy - not named by
this dispatch` → `completed cancelled`. A matrix job takes its concurrency group before its steps run,
so the stub a dispatch starts for every shard it did not name holds that shard's group while it waits
to skip its step, and a pending run in a group is what GitHub cancels when a newer run joins it.

- **The change.** `.github/workflows/mutation.yml`: the group now reuses the membership test the job's
  name already uses — a shard the dispatch named keeps `mutation-mutation-<shard>`, so two dispatches
  for one shard still serialise and still replace each other's waiting run, and a stub gets
  `mutation-mutation-not-named-<shard>`, where only another stub can join it.
- **Held by a test.** `MutationGateTests.A_shard_this_dispatch_did_not_name_waits_in_its_own_group`:
  the group keeps `matrix.project`, carries the same
  `contains(format(' {0} ', github.event.inputs.projects), format(' {0} ', matrix.project))` test the
  name uses, and contains `not-named`.
- **Red first.** Against the unmodified workflow the guard failed — `Assert.Contains() Failure:
  Sub-string not found`, **1 failed, 0 passed, 126 ms**; after the change `MutationGateTests` is
  **38 passed, 0 failed, 0 skipped (12 s)**.
- **The older naming test moved with it.**
  `A_job_is_named_after_its_shard_and_an_unselected_job_says_what_it_skipped` counts the readers of
  the membership test; the group is now the fourth, so its 3 became 4 (it failed on 3 until then) and
  its docstring names all four.
- **What it does not fix.** The two operations measurements queued at `f0fa18f` (`47487315990`
  running, `47488874821` pending) came from a tree without this change, so their stubs still take
  shard groups; it applies to the first dispatch made after it is pushed.
- **Gate:** `MutationGateTests` **38 passed, 0 failed, 0 skipped (12 s)**, the guard red first at
  1 failed / 0 passed (126 ms); the workflow parses as YAML with the new group. Nothing pushed.

## 2026-12-05 — The operations shard is budgeted at 130 tested mutants and no survivors

The two dispatches queued this morning finished, and their reports agree mutant for mutant, so the
shard has a budget. `47487315990`'s `domain-operations` job ran 06:07:54Z–08:57:31Z and **succeeded**;
the run around it was cancelled later, but the job and its uploaded report are complete.
`47488874821` ran and succeeded as well.

- **The comparison.** 175 mutant keys, all 175 shared, **0 status differences and 0 `killedBy`
  differences**. Both reports: 130 killed, 26 ignored, 19 compile errors — so 130 tested mutants,
  none surviving and none that no test executed.
- **The budget.** `mutation/baseline.json` gains `domain-operations` with `mutants: 130`,
  `survivors: 0`, `noCoverage: 0`, measured 2026-12-05; the file's own `measured` date moves with it.
  A single survivor now takes the shard over budget.
- **The prose moved with it.** The README names `domain-operations` as measured, with the two run ids
  and the 175/130/0/0 shape, and names `domain-policy` as the one shard still ungated; plan §9 says
  the same. `MutationGateTests.The_readme_names_every_shard_that_has_no_budget_as_still_ungated` now
  expects `{domain-policy}` alone and asserts the operations sentence exists.
- **What the nightly showed.** `47518000544` (12:07:52Z, schedule) failed on exactly the two ungated
  shards — `domain-operations` in 20 s and `domain-policy` in 16 s — which is `scripts/mutation.sh`
  refusing a project it cannot gate. With this entry the operations job gates instead of refusing;
  the policy job keeps failing until its budget exists.
- **Gate:** `MutationGateTests` **38 passed, 0 failed, 0 skipped (18 s)**; `mutation/baseline.json`
  lists `privacy`, `domain-retention`, `domain-payment`, `domain-webhooks`, `domain-operations`.
  Nothing pushed.

## 2026-12-05 — The policy shard is budgeted at 95 tested mutants with one equivalent survivor

Both policy dispatches finished with reports and the reports agree mutant for mutant, so the last
shard has a budget. `47484013637` (at `f0fa18f`, the fixed tree) and `47487253007` (at `d41d7d8`, the
tree before the anchor fix) both succeeded.

- **The comparison.** 141 mutant keys, all shared, **0 status differences and 0 `killedBy`
  differences**. Both reports: 95 tested, 94 killed, 1 survivor, 0 with no coverage, 46 excluded.
- **The survivor is the mutant this thread was about.** `RmaPolicyEvaluator.cs:305:18`, the `String`
  mutation of `ruleId = string.Empty` to `"Stryker was here!"`, status `Survived` — and with it applied
  alone the shard's whole filter passes, 145 tests at both anchors. It is equivalent because the false
  path of `MatchesFraudIndicator` writes an `out` parameter no caller reads there, not because a test
  is missing: run 15 reported it killed only because a clock-frozen test failed for 30 sessions after
  midnight.
- **The budget.** `mutation/baseline.json` gains `domain-policy` with `mutants: 95`, `survivors: 1`,
  `noCoverage: 0`, measured 2026-12-05. A second survivor takes the shard over budget.
- **Every shard is gated now.** The README and plan §9 say all six carry a budget and that the script
  still names a shard without an entry and fails a run in which nothing could be gated;
  `The_readme_names_every_shard_that_has_no_budget_as_still_ungated` asserts the ungated list is empty,
  and `The_policy_budget_records_the_one_equivalent_mutant_it_cannot_kill` pins 95/1/0 and the
  `RmaPolicyEvaluator.cs:305:18` sentence.
- **Red first.** Before the entry existed both tests failed: the new one on `KeyNotFoundException` for
  `domain-policy`, the README one on its expectation that `domain-policy` was still ungated.
- **Gate:** `MutationGateTests` **39 passed, 0 failed, 0 skipped (41 s)**; `mutation/baseline.json`
  carries all six projects. Nothing pushed.

## 2026-12-05 — The stub group is asserted as the whole expression, not its substrings

The group that keeps a dispatch's stubs out of a real shard's group went in with `36519b3`:
`(!github.event.inputs.projects || contains(format(' {0} ', github.event.inputs.projects), format(' {0 }', matrix.project))) && matrix.project || format('not-named-{0}', matrix.project)`. The guard added
beside it asserted three substrings — `matrix.project`, the membership test and `not-named` — and a
near miss passes all three.

- **The change.** `MutationGateTests.A_shard_this_dispatch_did_not_name_waits_in_its_own_group` now
  asserts the group's whole value, so a fallback that hands a stub the shard's own group, or one that
  keys the stub group on something other than the shard, fails rather than matching three substrings.
- **Red first, two shapes.** With the pre-fix group (`…-${{ matrix.project }}`) the test failed on
  `Assert.Contains() Failure: Sub-string not found`, **1 failed, 0 passed, 145 ms**. With the near miss
  `format('not-named-{0}', github.workflow)` — which contains every substring the old assertions
  looked for, and would put every shard's stubs in one group — it failed on
  `Assert.Equal() Failure: Strings differ` (expected `… matrix.project`, actual `… github.workflow`),
  **1 failed, 0 passed, 198 ms**. On the committed expression it passes, **1 passed, 92 ms**.
- **Why it matters.** Two dispatches for different shards once shared one group and lost a waiting
  measurement (`47484022318`, cancelled two seconds after the operations dispatch); the defect is one
  edit away from returning, and the assertion is what makes that edit red.
- **Gate:** the guard failed on both shapes above and passes on the committed workflow (92 ms);
  `MutationGateTests` was green at **39 passed, 0 failed, 0 skipped** before this assertion was
  tightened. Nothing pushed.

## 2026-12-05 — The gate compares surviving mutants by identity, not by count

A budget that records only how many mutants survive cannot tell a shard that killed one survivor and
created another from a shard that changed nothing, and the two equivalent mutants the webhooks shard
allows had no identity on record at all — only the number 2 and a sentence in the README.

- **The budget now lists the mutants.** Every entry in `mutation/baseline.json` carries
  `survivingMutants`, a list of keys of the form `path:line:column:mutator:replacement`, with the
  reports' leading `/src/` stripped. The five shards with no survivors carry an empty list;
  `domain-policy` lists `src/AIEnabledRma.Domain/Rules/RmaPolicyEvaluator.cs:305:18:String
  mutation:"Stryker was here!"` and `domain-webhooks` lists its two `EfWebhookEventLedger.cs`
  statement mutants at 50:17 and 80:13, taken from the 2026-12-04 nightly's report.
- **The reader prints them.** `scripts/mutation-report.pl` gains `survivors <tree> <project>` and
  `budget-survivors <baseline.json> <project>`, both one key per line and sorted, so a run and a
  budget are compared as lists rather than as totals.
- **The gate compares the lists.** `scripts/mutation.sh` diffs the run's survivors against the
  budget's on every gated project, prints the added and removed keys, and fails the shard on any
  difference; it also fails when the budget's `survivors` count disagrees with the number of keys
  beside it, so the count cannot drift away from the identities it describes.
- **Red first.** The three new tests in `MutationGateTests` failed before the change:
  `The_gate_compares_surviving_mutants_by_identity_not_by_count` on `Assert.Contains() Failure:
  Sub-string not found`, `The_budget_records_each_surviving_mutant_by_identity` on
  `KeyNotFoundException` for `survivingMutants`, and
  `The_report_prints_a_surviving_mutant_by_its_identity` on the missing `survivors` mode.
- **The compare block, run three ways.** Against the committed budget the block reports
  `failures=0`; with one survivor swapped for another at the same count it reports `failures=1` and
  prints `-EfWebhookEventLedger.cs:99:13…` / `+EfWebhookEventLedger.cs:80:13…`; with two recorded and
  one listed it reports `failures=1` and says the budget cannot be checked. A count-only gate passes
  all three of the first two identically.
- **A CRLF defect in an older test, found on the way.** After `git checkout` rewrote
  `mutation.yml` with CRLF, `A_job_is_named_after_its_shard_and_an_unselected_job_says_what_it_skipped`
  found `0 conditioned steps`: .NET's `$` matches after `\r`, so `\}\}$` never matched a CRLF line.
  The pattern is now `\}\}\r?$`, and the count is unchanged.
- **Gate:** `MutationGateTests` **42 passed, 0 failed, 0 skipped (13 s)**; `perl -c
  scripts/mutation-report.pl` is clean; the measured keys from the webhooks and policy reports equal
  the ones committed. Nothing pushed.

## 2026-12-05 — One of the three "equivalent" mutants is observable; it is killed

The question was what a caller can see of each budgeted survivor. Two of the three are unobservable by
construction, and one is observable at the database, not at the answer.

- **`RmaPolicyEvaluator.cs:305:18` (policy, `ruleId = string.Empty` on the false path).** There is one
  call site — `Evaluate`, line 76 — and it reads `fraudRuleId` only inside the true branch
  (`fired.Add(fraudRuleId)`). On the false path nothing reads the parameter, so no test can observe the
  value; it stays an equivalent mutant and the shard's budget stays at one.
- **`EfWebhookEventLedger.cs:50:17` (explicit `await transaction.RollbackAsync`).** The ledger's answer
  (`false`), the row it files (none) and the rollback the server sees are the same without the call:
  `await using` disposes the transaction, and Npgsql sends `ROLLBACK` for an uncommitted one. Unobservable,
  and it stays in the budget.
- **`EfWebhookEventLedger.cs:80:13` (the blank-number `return` in `LinkAsync`).** The answer and the row
  are also the same, but the SQL is not: with the guard no query reaches `rma_requests`, and without it
  one does, for a key that cannot match. That is observable, so it is killed rather than allowed.

- **The test.** `WebhookEventLedgerTests.A_blank_number_is_answered_without_a_lookup` runs a delivery
  whose `RmaNumber` is whitespace and asserts that no command mentioning `rma_requests` was sent. It
  needed a way to see the commands, so `LiveDatabase.CreateContext` now takes
  `params IInterceptor[]` and the test passes a `DbCommandInterceptor` that records each command's text.
- **Red first.** On the mutant (`return;` replaced by `;`) the test failed with
  `Assert.DoesNotContain() Failure: Filter matched in collection`, **1 failed, 0 passed, 4 s**; with the
  source restored it passes, **1 passed, 5 s**. `EfWebhookEventLedger.cs` was restored byte-identical.
- **The budget, tightened not raised.** `domain-webhooks` goes from two survivors to one, and its
  `survivingMutants` list now holds only `50:17`; the README says the blank-number mutant is killed and
  why the rollback one cannot be, and
  `The_webhooks_budget_records_the_one_equivalent_mutant_it_cannot_kill` pins the new numbers. This is
  the sanctioned direction: a mutant killed by a test lowers the budget in the same change.
- **What would take the other two to zero.** Neither by a test: `MatchesFraudIndicator` would have to
  return a `string?` (the `null` on the false path is not a mutant Stryker generates) and the explicit
  rollback would have to go, leaving `await using` to do it. Both change the mutated source, so each
  needs its own two-report measurement before the budget moves — not done here.
- **Gate:** `MutationGateTests` and `WebhookEventLedgerTests` **48 passed, 0 failed, 0 skipped (21 s)**.
  Nothing pushed.

## 2026-12-05 — The guard's first run in ci: a warning the local test run does not raise

The ten commits on `main` went up (`f0fa18f..e93538b`) and `ci` ran the wizard guard for the first
time — and failed on it, on a warning rather than an assertion.

- **The failure.** `47545438714`'s `build-and-test` job failed at Build:
  `tests/AIEnabledRma.Tests/MutationGateTests.cs(555,9): error xUnit2013: Do not use Assert.Equal() to
  check for collection size` from `Assert.Equal(1, Regex.Matches(text, @"DateTime\.UtcNow").Count)`. CI
  builds with `-warnaserror`; the local `dotnet test` runs this repository's guards under do not, so the
  same line passed every time here.
- **The fix.** `Assert.Single(Regex.Matches(text, @"DateTime\.UtcNow"))` — the same assertion, in the
  form the analyser asks for, with a comment saying why the local run could not see it.
- **Measured the way CI measures it.** `dotnet build AIEnabledRma.slnx -warnaserror` now reports
  **Build succeeded** with no warnings, and `MutationGateTests` is **42 passed, 0 failed, 0 skipped
  (10 s)**.
- **Gate:** the build above plus the gate tests; nothing else in the tree changed. Pushed so `ci` reruns.

## 2026-12-05 — Which test killed what: the attribution was in the artifact all along

Every question about which test killed a mutant needed a replay, on the reading that `killedBy` holds
opaque ids and nothing in the report maps them back. The names are in the same file. A `testFiles` entry
is not a test file's text alone: it carries `language`, `source` **and** `tests`, and `tests` is the
id-to-name table — the earlier probe read `source` and stopped.

- **The reader answers it now.** `scripts/mutation-report.pl killers <tree> <project>` prints one line
  per kill: the mutant's identity, then the tests that killed it, sorted and deduplicated because
  `killedBy` is a set. A line here and a line from `survivors` carry the same key, so the two lists can
  be read against each other.
- **`keys_of` is now `mutant_pairs`.** The key was all `survivors` needed; a killer needs the mutant
  beside it to read `killedBy`, so one routine builds the key for both and `keys_of` filters it. The
  survivor output is unchanged, which is what the tests that already existed check.
- **Two shapes are printed rather than dropped.** A kill whose id the report does not name (an older or
  partial `testFiles`) prints `?<id>`, so a lost name reads as a question and not as a test named after
  a hash; a killed mutant no test claims keeps its line with an empty column. A survivor and a timeout
  name no killer, and `count` is what reports those.
- **Red first.** `The_report_names_the_tests_that_killed_each_mutant` ran against the unchanged script:
  **1 failed, 0 passed (181 ms)**, failing on the script's usage text because `killers` did not exist.
  With the mode added it passes.
- **Measured on the shard's own report.** Run `47484013637`'s `domain-policy.json`, laid out as
  `mutation-reports/domain-policy/`: **94 lines, 94 killed mutants, 0 unresolved ids**.
- **The question this was for, answered.** **37 of the 94** killed mutants name a `WebWizardTests` test
  among their killers and **2 name only a wizard test** — `RmaPolicyEvaluator.cs:170:19` (String
  mutation `$""`) and `RmaPolicyEvaluator.cs:170:9` (Statement mutation `;`), both by
  `Confirming_a_return_persists_the_request_and_its_line`. A policy run with the wizard tests taken out of
  its filter would therefore turn those two into survivors: the split is affordable, but it is not free,
  and the two need killing elsewhere or a named allowance first. The earlier "22 of 94" counted 22
  distinct *tests* that killed something, not 22 mutants.
- **Why nothing new is copied.** The cleartext reporter writes console output; the config lists both
  reporters, only the JSON is copied, and the ids resolve from it. So the artifact keeps one file, and
  `scripts/mutation.sh` and the README now say where the attribution comes from.
- **Gate:** `MutationGateTests` **43 passed, 0 failed, 0 skipped (14 s)**, `-warnaserror` build clean,
  and `GateScriptTests` with it over the same documents. No budget moved, nothing pushed.
## 2026-12-05 — The policy shard measured without the wizard tests

`killers` read the wizard class off 37 of the shard's 94 killed mutants and as the only killer of two.
That is an inference from a report, so it was measured: a throwaway branch (`mutation/wizard-free-policy`,
`d37c3b2`, from `66112b7`) drops `FullyQualifiedName~WebWizardTests` from
`mutation/stryker-domain-policy.json`, and the shard was dispatched once against it — run `47556217677`,
`projects: domain-policy`, `measure: true`.

- **The survivors are exactly the two.** 95 mutants tested, **92 detected, 3 survivors, 0 never
  executed, 0 timed out**, with the same 46 excluded rows as the committed run:
  `RmaPolicyEvaluator.cs:170:19` (String `$""`) and `:170:9` (Statement `;`), both killed only by
  `WebWizardTests.Confirming_a_return_persists_the_request_and_its_line`, plus the known equivalent
  `305:18`. The prediction and the measurement agree mutant for mutant.
- **The class really was out of the run.** The new report's `killers` output is 92 lines, 0 unresolved
  ids and **0 mentions of `WebWizardTests`**, while the other three still kill what they killed:
  `RmaPolicyEvaluatorTests` on 88 lines, `RmaWorkflowTests` on 34, `McpPolicyToolTests` on 15, and
  `RequestConcurrencyTests` on none — as in the full-filter run.
- **What it cost, measured against measured.** The wizard-free job ran **2 m 22 s**
  (18:51:58 → 18:54:20Z) for the 95 mutants; the committed full-filter job in `47484013637` ran
  **1 h 54 m 44 s** (05:28:38 → 07:23:22Z). The split is therefore worth about 48× on this shard, and
  the ~17-minute projection made from an 11-second filter pass was wrong in the same direction: a mutant
  here costs about 1.5 s, not a filter pass. That contradicts the "a mutant pays its shard's filter"
  model quoted in `scripts/mutation.sh`, the README and plan §9; correcting that model is its own
  change, not one to make from a single run.
- **Not applied.** `main`'s filter is unchanged. The branch was deleted after the run and its commit
  `d37c3b2` was never on `main`; the report is kept as artifact
  `mutation-reports-domain-policy-47556217677-1` for 30 days. A split now costs exactly two survivors, so
  it needs two tests that kill `170:9` and `170:19` outside the wizard — or a named allowance of three.
- **Gate:** no source changed on `main`, so there was nothing to build or test; the evidence is the
  artifact and the dispatch receipt above. `main` is at `66112b7` with a clean tree.
## 2026-12-05 — Readiness answers inside the proxy's probe interval, not a minute later

The sixty seconds in `WebWizardTests` were not the wizard. Timing the slow test's steps in a scratch
copy: host boot 1.4 s, `/health/ready` on the reachable host 0.5 s, the builder 13 ms, the unreachable
host's boot 0.6 s, **the request against `Host=127.0.0.1;Port=1` 57.5 s**, and `/health` 10 ms. Two
other dead targets — a closed port and a name that does not resolve — took 58.7 s and 57.9 s, so it is
not the port: the context is registered with `EnableRetryOnFailure`, and the check was sitting out the
whole retry budget before saying what it already knew.

- **The endpoint has a budget of its own now.** `/health/ready` runs `CanConnectAsync` against a linked
  token that expires after 5 s and answers 503 when it does, with the same status and body as before. A
  caller that hangs up is still the caller's cancellation and is left to unwind as one.
- **The bound belongs to the pack, not to the test.** `deploy/Caddyfile` probes this path every 15 s, so
  a 57.5 s answer means the replacement probe is already waiting when the answer arrives. The test
  asserts the answer arrives inside that interval and says nothing about the endpoint's own 5 s, so the
  budget can move without the assertion claiming a number it does not own.
- **Red first.** `readiness took 57.5 s, longer than the proxy's probe interval` — **1 failed, 0 passed
  (1 m 5 s)**. With the endpoint's budget: the same test passes in **13 s**.
- **What it is worth to the shard.** `WebWizardTests` is **35 passed, 0 failed, 0 skipped (1 m 13 s)**
  against **2 m 10 s** before; 57 s of the difference is the one request. The class is 44% cheaper and
  its slowest test is no longer 45% of the shard's filter.
- **What is left, measured and not applied.** The per-test fixture is 29.2 s over the class —
  `CREATE DATABASE` 119 ms, `MigrateAsync` 638 ms, `SeedAsync` 77 ms per test — so creating each test's
  database from a migrated template would remove about 22 s of the remaining 73 s. Sharing one database
  is not an option: `LiveDatabase` records that a database per test is deliberate, and these tests create
  and confirm returns.
- **Gate:** `dotnet build AIEnabledRma.slnx -warnaserror` succeeds, `WebWizardTests` 35/35 above, and a
  search finds no other suite reading `/health/ready`. No budget moved, nothing pushed.
## 2026-12-05 — The wizard class leaves the policy filter, and the two mutants it owned are killed faster

The wizard-free measurement of `47556217677` left exactly two mutants surviving that the committed
budget does not allow: `RmaPolicyEvaluator.cs:170:19` (String `$""`) and `:170:9` (Statement `;`) — the
`fired.Add($"warranty.tier:{tier.Name}")` on the covered-tier path. They survived every test in the
shard except `WebWizardTests`, which killed them only by rendering the list of rule ids on a page.

- **The fast suite reads that line now.** `RmaPolicyEvaluatorTests.An_uncovered_tier_routes_to_a_paid_repair`
  already pinned the same rule id on the uncovered path; nothing read it on the covered one. The new
  `A_covered_tier_records_the_plan_the_decision_was_judged_against` asserts the decision is eligible
  *and* that `MatchedRuleIds` carries `warranty.tier:standard`.
- **Red first, one mutant at a time.** `fired.Add(...)` replaced by `;`: **1 failed, 0 passed,
  `Assert.Contains() Failure: Item not found in collection` (118 ms)**. The interpolated family emptied
  to `$""`: the same failure **(388 ms)**. Restored, the source is byte-identical and the test passes
  (102 ms).
- **The filter no longer names the class, and the shard's numbers do not move.**
  `mutation/stryker-domain-policy.json` runs `RmaPolicyEvaluatorTests|RmaWorkflowTests|McpPolicyToolTests|RequestConcurrencyTests`.
  A measured run locally — `MUTATION_MEASURE=1 MUTATION_PROJECTS=domain-policy`, mutants 19:43:15 →
  19:55:15Z, about 12 minutes for 95 — reports **95 mutants, 94 detected, 1 survivor, 0 never executed,
  0 timed out, 46 uncounted**, and the survivor is `305:18` alone, which is exactly the list the budget
  records. No budget change: the population and the survivors are the same, and only what kills them
  moved.
- **The attribution says the swap happened.** `killers` on that report: 94 lines, 0 unresolved ids,
  **0 mentions of `WebWizardTests`**, and the two mutants at `170` now name
  `A_covered_tier_records_the_plan_the_decision_was_judged_against`, which is named on **15** mutants
  in all.
- **What it is worth.** The same shard took **1 h 54 m 44 s** with the class in its filter
  (`47484013637`) and **2 m 22 s** without it (`47556217677`); this run's 12 minutes is this machine,
  not the runner. The wizard class no longer costs a policy measurement anything, and its own 35 tests
  are 57 s cheaper since the readiness bound (`b78714c`).
- **Stale prose left alone on purpose.** plan.md's mutation row still says the policy shard keeps
  `WebWizardTests` "precisely because it is what kills its mutants", and prices a mutant at its filter.
  Both are contradicted by the runs above — the class kills 37 of the 94 and all of those are also
  killed by the four classes that remain, and a wizard-free mutant costs 1.5 s — but rewriting that row
  is its own change, not part of this one.
- **Gate:** `dotnet build` of the test project under `-warnaserror` succeeds and
  `MutationGateTests|RmaPolicyEvaluatorTests` is **87 passed, 0 failed, 0 skipped (10 s)**. Nothing pushed.
## 2026-12-05 — The cost model in the prose now matches the measurements

Three places still stated the model the runs have retired, and a fourth stated a choice that has since
been made. Each now says what was measured instead.

- **`scripts/mutation.sh`'s shard comment.** It said "a mutant pays for the test filter its shard runs"
  and priced the split as "the difference in filter passes - about a quarter of the work". Measured, the
  same 95 policy mutants take **1 h 54 m 44 s with `WebWizardTests` in the filter and 2 m 22 s without
  it**, about 72 s a mutant against about 1.5 s. The comment now says what a filter costs is the *order*
  in it — a mutant stops at the first test that fails — keeps the quarter as the split's own value, and
  records that the 190.6 s build figure and the filter-pass model that replaced it were both wrong in
  the same direction.
- **README's mutation section** asked "whether a test class earns the seconds a mutant pays for its
  filter"; it now asks whether a class earns its *place* in the filter, and carries the 2026-12-05
  example: the two mutants only the class killed were pinned in the fast suite, the class left the
  filter, and the shard went from 1 h 54 m 44 s to 2 m 22 s.
- **plan.md's mutation row** said "The policy shard keeps `WebWizardTests` precisely because it is what
  kills its mutants, which is why it cannot be both complete and cheap." It now says the shard *kept*
  the class as the only killer of two mutants, that those two were pinned red-first in
  `RmaPolicyEvaluatorTests`, and that a measured run without the class reports the same 95 mutants and
  the same survivor in 2 m 22 s against 1 h 54 m 44 s — so "complete and cheap" was not a choice the
  tests forced.
- **What was not changed.** plan.md's "a mutant's bill is time-to-first-kill" sentence already agreed
  with the measurement, and its 2026-12-03 figures are a record of that day's runs, not a claim about
  today's, so they stay as written.
- **Gate:** the test project builds under `-warnaserror` and
  `MutationGateTests|GateScriptTests|PlanDocumentTests|ToolDocumentationTests` is **63 passed, 0 failed,
  0 skipped (17 s)** — the document tests read plan.md's structure and the script tests read
  `mutation.sh`, so neither is a prose check and both ran. Nothing pushed.
## 2026-12-05 — The wizard tests copy a migrated template instead of migrating 35 times

`WebWizardTests` is `IAsyncLifetime`, so each of its 35 tests created a database, ran `MigrateAsync` and
seeded it before its body: measured, 834 ms a test — 638 ms of it the migration.

- **`LiveDatabase` takes an optional prepare delegate.** With one, the first test of the process builds
  `<prefix>_template` (drop if left over, create, migrate, seed) and every test's database is
  `CREATE DATABASE ... TEMPLATE`, about 100 ms instead of 834. Without one the class behaves exactly as
  before, which is what the other live suites still use.
- **The isolation is unchanged, which is the point.** `LiveDatabase`'s remark that a database per test
  is deliberate still holds: each test gets its own copy of the same seeded rows, so a leftover return
  from one test cannot decide another — only the *preparation* is shared.
- **The template connection is unpooled.** A session left open on a template fails the copy, and a
  pooled one outlives the context that opened it, so the build uses `Pooling = false` and disposes its
  context before the first copy.
- **Measured against measured.** `WebWizardTests` is **35 passed, 0 failed, 0 skipped (59 s)** against
  **73 s** with the per-test migration, a saving of **14 s** on the prediction of 22 — the copy is not
  free, and the first test also pays the template's own migration and seed.
- **The default path still works.** `PaymentAuditTests|RetentionPruneTests`, which pass no template,
  are **13 passed (15 s)**. After the run the server holds `rma_web_test_template` and no per-test
  database: the per-test copies are still dropped, and the one leftover is named for its suite.
- **What the class has cost today.** 2 m 10 s at the start of the day, 1 m 13 s after the readiness
  bound (`b78714c`), 59 s now — 2.2× in total, and none of it changed an assertion.
- **Gate:** the test project builds under `-warnaserror`; the two runs above are the whole check, and
  the mutation shards are unaffected because no test class in a shard filter uses the template.
## 2026-12-05 — Plan §9 stops asserting the filter model the two runs refuted

§9's mutation row was written on "a mutant pays its shard's filter", and five of its figures were derived
from that — the 60,840 against 45,432 filter-seconds, the 25%, the five-hour policy shard, the 7.8-hour
nightly, and "a mutant costs about its filter". The two measured runs contradict it: the same 95 mutants
are **1 h 54 m 44 s** with `WebWizardTests` in the filter (`47484013637`) and **2 m 22 s** without it
(`47556217677`), about 72 s a mutant against about 1.5 s, for filters of 131 s and 11 s.

- **The row now says what the runs measured.** A mutant pays the time its filter takes to reach the first
  failing test, not the filter's length, and the wizard class is where most of those failures happen.
- **The derived figures stay as dated arithmetic, labelled as such.** They are not deleted — they are the
  record of what was calculated on 2026-12-03 — but each is now marked as inheriting the model, including
  the "proportional to the filter" sentence, which states time-to-first-failure instead.
- **The script and the README already carried the correction** (`b8573c4`, `41c227b`): `scripts/mutation.sh`
  prices a shard by the order of its filter and quotes 72 s against 1.5 s, and the README's mutation section
  quotes 2 m 22 s against 1 h 54 m 44 s. No claim of the old model is left in either.
- **`progress.md`'s own 2026-12-03 entries still argue the model** (lines 1586 and 1786). They are dated
  journal entries and stay as written; the 2026-12-03 entry at 1994 already records superseding the rebuild
  price, and this entry records superseding the model that replaced it.
- **Gate:** `MutationGateTests|PlanDocumentTests|ToolDocumentationTests|GateScriptTests` **63 passed, 0 failed
  (10 s)** with the project built under `-warnaserror`, and a repo-wide grep finds the claim in no `.sh`,
  `.md` or `.yml` file outside the dated journal entries.
## 2026-12-05 — The two tier-rule mutants are pinned in the fast suite, so the split needs no allowance

The request was to take `WebWizardTests` out of the policy shard's filter now that a wizard-free run put
two extra survivors at `RmaPolicyEvaluator.cs:170:9` and `:170:19`, and to either kill them or record a
named allowance of three. Both halves were already done at `4a7510a`, and this cycle is the proof rather
than the change.

- **The split is in the filter.** `mutation/stryker-domain-policy.json` names
  `RmaPolicyEvaluatorTests|RmaWorkflowTests|McpPolicyToolTests|RequestConcurrencyTests`, and
  `WebWizardTests` appears in neither the filter nor the shard's config.
- **The budget asks for no allowance.** `mutation/baseline.json` records `domain-policy` at **95 mutants,
  1 survivor, 0 no-coverage** (2026-12-05), and that survivor is the named equivalent at `305:18`, an `out`
  parameter no caller reads. Three survivors would have been the allowance; there is one, and it is not a
  hole.
- **Both mutants are now proven dead in the fast suite alone, rerunnably.** They sat on
  `fired.Add($"warranty.tier:{tier.Name}")`, the covered-tier rule id the wizard class was the only killer
  of. `mutation/trials/policy-tier-rule-id.txt` applies each to the evaluator, rebuilds Domain and runs
  `A_covered_tier_records_the_plan_the_decision_was_judged_against`: **2 rows, 2 killed, 0 survived**, and
  the control run of `RmaPolicyEvaluatorTests` is **44 passed, 0 skipped (407 ms)**. `--check` resolves
  both rows against the file before docker starts, so a moved line fails the check instead of the trial.
- **What that means for the shard.** A class leaving a filter is safe to do exactly when every mutant only
  it killed has a test that kills it in the filter that stays; that is now true for both, and the budget's
  95/1 is the same population and the same survivor the wizard-free run reported.
- **Gate:** `MutationGateTests|PlanDocumentTests|ToolDocumentationTests|GateScriptTests` **63 passed, 0 failed
  (10 s)** with the project built under `-warnaserror`, and the trial above is the measurement the pins rest
  on.
## 2026-12-05 — The wizard suite's copy-from-template isolation is proved red first

The template fixture (`41c227b`) took 14 s off the class by migrating once instead of 36 times. Its whole
premise is that a copy keeps the isolation a database per test existed for, and that premise was argued
rather than measured — no test in the class would have noticed a shared database, because none read a row
it did not write.

- **One test now looks.** `WebWizardTests.A_row_another_test_wrote_is_not_visible_here` asserts the
  `webhook_events` table holds no probe row, writes one, and reads it back through a second connection.
  `webhook_events` is chosen because no wizard test touches it, so a failure is this test and not fallout
  from another.
- **Red, measured.** Pointing every test of the prefix at one database (a temporary patch to
  `LiveDatabase`, reverted) turns the class from 36 green into **25 failed, 11 passed**, with the isolation
  test failing on exactly its own message: "a database copied from the template already held this suite's
  probe row". A second run against the same leftover database is what makes the red deterministic: the row
  written by run 1 is there before run 2 starts.
- **Green, measured.** On the committed fixture — one migrated template, one copy per test — the class is
  **36 passed, 0 failed (54 s of test time, 61 s wall)**, so the new test costs the class nothing measurable and the copy really
  does start from the seeded template and nothing else.
- **What the red run also showed.** Two tests failed even on a *fresh* shared database in run 1, which is
  the stronger version of the claim: sharing a database is not only a cross-run risk, it breaks the class
  within a single run.
- **The fixture check is now part of the suite, not of a script.** A later change that copies from a
  database other than the seeded template, or reuses one copy between tests, fails this test rather than
  quietly making the class faster and wrong.
- **Gate:** the test project builds under `-warnaserror`; the two runs above are the measurement, with the
  red patch reverted (`git status` clean on `LiveDatabase.cs`) before the green run.
## 2026-12-06 — The whole gate is green at the end of the mutation-shard cycle

Seven commits today touched the wizard fixture, one shard's filter, a budget's prose and the docs, and each
was checked by the smallest run that covered it. The full gate was run once at the end, because the
changes reached `LiveDatabase`, which every live suite uses.

- **`scripts/verify-all.sh suite`: exit 0, "all requested gates passed", `Total tests: 840`, no test
  skipped.** That is restore against the locked file, a `-warnaserror` build of the solution, the EF model
  check for a migration left uncommitted, every test against a throwaway PostgreSQL, and the transitive
  dependency audit.
- **No skips is the part worth naming.** `LiveDatabase` skips its suites when no server answers, so a
  green run against an unreachable host would have read as a pass with zero live coverage; the gate fails
  on `Skipped: [1-9]` and it did not trip.
- **The budget set is complete.** `mutation/baseline.json` now carries all six shards — privacy 178,
  domain-policy 95, domain-operations 130, domain-payment 35, domain-retention 23, domain-webhooks 18 —
  with two named equivalent survivors (`domain-policy` and `domain-webhooks`) and zero never-executed in
  every shard, so `plan.md` §9's first row has nothing left that is ours to close.
- **Gate:** the command above, at this commit, in the SDK container the gate pins.
## 2026-12-06 — The policy shard's gate passes at the new budget, which is the last thing §9 held

The budget was written on 2026-12-05 and the filter changed the same day, but the gate itself had never
been run against the tree it now describes: a budget that no run has compared is a JSON file.

- **`MUTATION_PROJECTS=domain-policy scripts/mutation.sh` at this commit: exit 0**, with the script's own
  summary — `detected: 94`, `survivors: 1`, `never executed: 0`, `mutants: 95`, `not counted: 46`,
  `budget: 1 survivors, 0 never executed, of 95 mutants`, and `mutation survivors within budget`.
- **The run reproduces the wizard-free measurement exactly.** 95 mutants and one survivor is the number
  the shard reported after `WebWizardTests` left the filter, so the class was not carrying coverage the
  fast suite lacked: 94 of 95 mutants are still detected without it.
- **The one survivor is the budgeted equivalent**, the `out` parameter at `RmaPolicyEvaluator.cs:305:18`
  that no caller reads; a second survivor would have taken the shard over its allowance and failed the run.
- **What this closes.** `plan.md` §9's first row had two halves left: the shards without budgets and the
  policy shard's gate. Every shard now has a budget and the one that changed today has been run against
  it, so the only remaining step for that row is a CI dispatch on a pushed commit — an action on the
  remote, not work in the tree.
- **Gate:** the command above, exit 0, on the committed tree; the temporary PostgreSQL and work tree were
  removed afterwards.
## 2026-12-06 — The redactor's cue-less recall is 0 of 6, measured before any model is chosen

§9's last item said the deterministic name pass's "recall is exactly the deterministic cues" and left the
false negatives in P3's prose. That is now a number, taken with a throwaway harness against the shipped
redactor (no model, no new code) and then deleted, so nothing in the suite asserts the gap.

| Case (P3's four categories) | Result |
|---|---|
| `fitted by Harrison on Tuesday` | **MISSED** |
| `Signed off by Dana Whitfield` | **MISSED** |
| Cyrillic `Анна Петрова` | **MISSED** |
| Han `张伟` | **MISSED** |
| `Sgt Kowalski` (honourific outside the list) | **MISSED** |
| `Engineer Mercer` (beside the deny-listed word `Fault`) | **MISSED** |
| control: `Mr Harrison fitted…` | masked, `[NAME_1]` |

- **6 of 6 missed, 1 of 1 control masked.** The gap is complete and the deterministic half is exact where
  a cue exists, which is what the plan claimed — now as a measurement rather than a list.
- **Nothing can close this item in this environment, and it is not a code problem.** The production pack
  pins `ollama/ollama:0.12.3` with the volume mounted and the documented pull is `nomic-embed-text`, an
  embedding model; `ollama list` in `aienabledrma-prod-ollama-1` returns no models at all. A name pass
  needs a chat model, a prompt contract and a recall measurement against a labelled set — three decisions
  the owner makes, which is why §9 marks the row `us, optional` and why I did not install one unasked.
- **What a model would have to beat is now stated**: 0 of 6 on this set, and the redactor's design constraint
  is that its `Redact` is synchronous while a local model call is not, so the pass belongs at the pipeline
  seam rather than inside the recognisers.
- **Gate:** the harness ran as a filtered test (`1 failed`, its message being the table above); the file was
  removed afterwards, and `PlanDocumentTests|ToolDocumentationTests|GateScriptTests` passed with the plan row
  edited.

## 2026-12-06 — The model half of the name pass exists, and it masks the 6 cases that had no cue

`plan.md` §9 row 6 was the last item in the tree with a gap rather than an owner: the deterministic name pass
had no recall beyond its cues, measured as 0 of 6. It has the other half now, behind a switch, and the same six
cases are the measurement.

- **What shipped.** `INameRecognizer` (`Domain`), `ModelNameRecognizer` (`Ai`) and
  `IPiiRedactionSession.RedactNames` (`Privacy`), called from `TriagePipeline` between the deterministic pass and
  retrieval: the recogniser is handed the text the session has *already* redacted, in one call for the statement
  and every turn, and the session masks what it proposes under the same `NAME` placeholder a titled or supplied
  name gets. `Privacy:NamePass:Enabled` (default off) is the switch, and it costs one more completion per triage.
- **Red first.** With the pass disabled by a one-line probe, the three new pipeline tests failed — 3 failed, 32
  passed — and with the probe reverted they pass: `PiiRedactorTests|TriagePipelineTests` **56 passed, 0 failed,
  0 skipped**.
- **The model.** `qwen2.5:1.5b-instruct` (986 MB), pulled into a throwaway Ollama container with its own volume;
  it answered an OpenAI-compatible `/v1/chat/completions` probe, and the production pack's own Ollama container
  and volume were not touched.
- **First measured run through the seam: 5 of 6 masked.** The miss was not the model. Asked about
  "the unit was checked by Engineer Mercer", it answered `{"names": ["Engineer Mercer"]}`, and the session
  refused the candidate because its first word is a role word in the deny list — the same list that keeps
  "Engineer" from becoming a person. `TrimLeadingRoleWords` now drops leading role words while a word remains,
  so the surname masks and a candidate made only of role words ("Fault Code") is still refused whole; the rule
  is pinned by `A_role_word_in_front_of_a_proposed_name_does_not_protect_it`.
- **Second measured run: 6 of 6 masked** — a bare name after a verb (`Harrison`), a full name with no cue
  (`Dana Whitfield`), Cyrillic (`Анна Петрова`), Han (`张伟`), an honourific outside the list (`Sgt Kowalski`),
  and the role-word case (`Engineer Mercer`) — with the cue-present control (`Mr Harrison`) still masked by the
  deterministic half alone. That is the 0 of 6 recorded yesterday, closed by a measurement rather than by a claim.
- **A failing pass does not fail a triage.** It is logged without the names and the request proceeds on the
  deterministic half, pinned by `A_name_pass_that_fails_leaves_the_triage_on_the_deterministic_recognisers`;
  the same test shows the text reaching the model in that case, so the fallback is the measured baseline rather
  than a silent second redactor.
- **Still off by default, and that is a decision rather than an omission.** The pack's Ollama carries only
  `nomic-embed-text`; a deployment that wants the pass pulls a chat model and accepts one more completion per
  triage. `README.md`'s configuration tree and the "What the model is allowed to see" section say so, with both
  measurements.
- **Gate:** the focused run above, then `scripts/verify-all.sh suite` on this tree: exit 0, "all requested gates
  passed", **`Total tests: 846`** — the 840 of the previous baseline plus the six tests this change adds — none
  skipped and the no-tests guard clear. The probe file was deleted before the gate ran.

## 2026-12-06 — The name pass's model is a choice made by measurement, not by what was pulled first

The pass shipped earlier today with `qwen2.5:1.5b-instruct` because it was the first small model at hand. This
records the comparison that makes it the choice rather than the convenience: three local models, one harness,
the same seven cases, each run through `TriagePipeline` with the real `ModelNameRecognizer` and a stubbed triage
model, then the harness deleted.

| Model | Size | Cue-less masked | Runs |
|---|---|---|---|
| `qwen2.5:0.5b-instruct` | 397 MB | **4 of 6** — missed `Анна Петрова` and `张伟` | 1 |
| `llama3.2:1b` | 1.3 GB | **6 of 6**, control masked | 2 |
| `qwen2.5:1.5b-instruct` | 986 MB | **6 of 6**, control masked | 2 |

- **The 0.5B model fails the purpose rather than the budget.** It masks an English bare name and a full name but
  not either non-Latin name, and those are the cases a cue list cannot reach at all: a smaller download that
  loses the scripts is not a cheaper pass, it is the old pass with a network call in front of it.
- **The tie goes to size.** Both 1B-class models masked all six in both runs, so `qwen2.5:1.5b-instruct` wins on
  the download (986 MB against 1.3 GB) and on what it holds resident while answering.
- **`Redact` stays synchronous and model-free.** The recogniser is awaited at the pipeline seam with the request's
  cancellation token and its candidates are masked by `RedactNames` on the same session; `ContainsIdentifiers`'
  probe session and case ingestion — neither of which has a model — are untouched. Blocking the synchronous API
  on a network call would convert an optional recall gain into a way to hang a request thread.
- **What the numbers are and are not.** Seven cases per run at temperature 0, repeated once for the two models
  that tied. They say which of these three models covers the six recorded misses; they do not promise the same on
  names nobody has tried, which is the reason the switch stays off by default.
- **Gate:** `scripts/verify-all.sh suite` was already green on this code (846 tests); the only source change here
  is deleting the probe, so the check is `PlanDocumentTests|ToolDocumentationTests|GateScriptTests` over the three
  documents.

## 2026-12-06 — The name pass measured where there is no name, and it was masking a fault code

Recall said 6 of 6 and could not say whether the pass was precise: a pass that masks every capitalised pair scores
the same. Seven in-scope statements with nobody in them went through the same seam with `qwen2.5:1.5b-instruct`.

| Statement | First run | After the fix |
|---|---|---|
| no capitalised words at all | unchanged | unchanged |
| a platform name (`Windows 11`) | unchanged | unchanged |
| the product and its serial (`Vertex Widget`, `SN-1`) | unchanged | unchanged |
| a support word and a weekday (`Support`, `Tuesday`) | unchanged | unchanged |
| a fault code (`Fault Code E4`) | **EXTRA 1** | unchanged |
| an order number (`ORD-2026-77812`) | unchanged | unchanged |
| a place, not a person (`Manchester`) | unchanged | unchanged |

- **The bug was ours, not the model's.** Asked about "Fault Code E4 is shown", it answered `["Fault Code E4"]` —
  which is what the prompt asks, a name-shaped candidate. The role-word trim from the recall pass then stripped
  "Fault" and "Code" and left `E4`, which the session masked: a fault code the triage model needs to read, turned
  into `[NAME_1]` by the safety pass.
- **The rule is that no name carries a digit.** `IsRecognisableName` refuses a candidate containing one, so the
  trim can no longer end on a code fragment; `A_code_fragment_the_role_word_trim_leaves_behind_is_not_a_name`
  pins it, and the candidate is refused whole rather than partly masked.
- **Measured again after the fix: 0 extra placeholders in 7 of 7**, and recall unchanged at **6 of 6** with the
  control masked, so the digit rule cost nothing in the direction the policy cares about.
- **What this does not measure.** Seven constructed statements are not a precision corpus: they show the seam
  does not fire on the shapes this product's text actually contains, not that it never will.
- **Gate:** `PiiRedactorTests|TriagePipelineTests` **57 passed, 0 failed, 0 skipped**, and both probes deleted
  before the run that produced the numbers above; `PlanDocumentTests|ToolDocumentationTests|GateScriptTests`
  after the document edits.

## 2026-12-06 — The name pass's code is mutated, and the first pass found a rule no test could see

The pass shipped with tests, which is not the same thing as tests that kill its mutants. Seven mutants of
`RedactNames`, the role-word trim and the three refusal rules were applied one at a time against the test that
owns each.

- **First pass: 6 of 7 killed.** The survivor was the bracket rule (`PiiRedactor.cs:307`, `< 0` → `<= 0`).
  Every placeholder the redactor writes carries an index, so `[EMAIL_1]` was refused by the digit rule underneath
  it and no test could see the bracket rule at all — the digit rule was hiding it, not covering for it.
- **The fix is a case, not a rule.** The refusal test now carries `[REDACTED]`, a bracket token with no index,
  which only the bracket rule refuses. Deleting the bracket rule would have been shorter and worse: the redactor
  would then depend on another check's invariant, and a change to the placeholder format would begin masking the
  redactor's own placeholders as names.
- **Second pass: 7 rows, 7 killed, 0 survived**, control `PiiRedactorTests` green at **23 passed, 0 failed,
  0 skipped**. `mutation/trials/name-pass.log` is that run, committed beside the rows, and `--check` resolves
  every row against the file before docker starts.
- **What this settles for the shard, and what it does not.** `mutation/stryker-privacy.json` mutates the same
  file, and its budget — 178 mutants, 0 surviving — is dated 2026-12-02, before any of this code existed. A
  budget is a count of the file it was measured on. The trial is what can be checked on this machine today; the
  shard's population has to be re-measured on a pushed commit before that budget is quoted again, which
  `plan.md` § 9 row 1 now says in its first sentence.
- **Gate:** the trial above, then `scripts/verify-all.sh suite` on this tree — exit 0, "all requested gates
  passed", **`Total tests: 848`** — none skipped, which also closes the full-suite run deferred after the digit
  rule.

## 2026-12-06 — The privacy budget does not describe the file, and 14 of its 21 survivors were holes

`plan.md` § 9 row 1 said privacy's budget was stale because the name pass added code to `PiiRedactor`. Running the
shard at the committed config on this machine says something stronger.

- **Two runs, same survivors.** `MUTATION_MEASURE=1 MUTATION_PROJECTS=privacy scripts/mutation.sh`, twice
  (about 18 minutes each), each reporting **192 mutants in the population, 171 detected, 21 surviving, 0 never
  executed**. The committed budget is 178 / 0 / 0. Fourteen of the 192 are mutants of the name-pass code added
  today; the rest is older code the 2026-12-02 measurement called clean, so the old number cannot simply be
  "before the new code".
- **The two runs agree on every survivor and disagree on one entry**: the `Negate expression` on
  `PiiRedactor.cs:295` was Killed in the first run and Timeout in the second. Under this repository's own rule —
  a budget is two reports agreeing mutant for mutant — that makes these two runs a measurement and not a budget,
  and nothing was written into `baseline.json`.
- **The 21 survivors were triaged, not papered over.** Fourteen are holes and have a test that fails on them
  alone; seven are equivalent, each with a reason read off the replacement. `mutation/trials/privacy-survivors.txt`
  is the fourteen, run end to end: **14 rows, 14 killed, 0 survived**, control `PiiRedactorTests` green at
  **39 passed, 0 failed, 0 skipped**.
- **Three of those pins needed a second look, and the first versions were wrong.**
  — The `Logical mutation` on 396 looked like a dropped `value.Contains(p)` arm. It is not: `eq && C` absorbs into
  `C || D` and the mutant is the original. The row survived the trial, which is what sent me back to read it.
  — The identifier test used `AB12CD34`, which the serial pattern deliberately does not match without a
  separator, so the assertion was vacuous and the control run failed; `AB-1234` is the shape that reaches the check.
  — A 13- or 15-digit card is also phone-shaped, so the text alone cannot tell which rule claimed it. The pin is
  the count of each kind (`Counts["CARD"]`), which is also what the operator reads in the log.
  — The double-space name candidate test added in this cycle was removed again: the role-word trim splits the
  candidate before `Collapse`'s options can matter, so it passed with and without them and pinned nothing. The
  address-placeholder test is what kills that mutant.
- **What is not done.** No budget was written: that needs two runs agreeing mutant for mutant on a pushed commit,
  and the pins landed after these two runs, so the shard has to be measured again. `plan.md` § 9 row 1 now says
  that instead of saying the budget is merely stale.
- **Gate:** the trial above (14 rows, 14 killed, control 39 passed), then `scripts/verify-all.sh suite` on this
  tree: exit 0, "all requested gates passed", **`Total tests: 863`** (848 plus the 15 this cycle adds), none
  skipped.

## 2026-12-06 — Privacy's budget is written from two runs that agree, and a timeout is not a disagreement

The pins landed after the two runs that found the survivors, so the shard was measured again, twice, and the budget
was written from that pair.

- **Two runs, one measurement.** `MUTATION_MEASURE=1 MUTATION_PROJECTS=privacy scripts/mutation.sh`, twice in
  sequence, each reporting **192 mutants tested, 186 detected (2 of them by timing out), 6 surviving, 0 never
  executed**, with 23 rows created and never run. `perl scripts/mutation-report.pl compare <first> <second> privacy`
  exits 0: the two reports say the same about all 192 mutants, and the gate run against the new budget agrees.
- **The six survivors are the equivalents the triage proved, not holes.** `PiiRedactor.cs:295:20` (the equality bound
  after the last word), `382:17` (the whitespace key no recogniser produces), `412:24` (Luhn's short-number guard
  behind the call site's length check), `423:25` (`digit >= 9` after the digit was doubled), `429:17` (the sum's
  direction, which -s ≡ 0 mod 10 makes invisible) and `458:13` (the `||` where every matched token already has a
  letter and a digit). `mutation/baseline.json` records 192 mutants, 6 survivors, 0 never executed and those six
  keys, measured 2026-12-06, and the file's own date moved with it.
- **A mutant killed on one run and timed out on the next now agrees with itself.** The comparison rule is the class
  the counting assigns — detected, surviving, never executed — not Stryker's status: the `Negate expression` on
  `295` flipped Killed↔Timeout between the morning's two runs, and a rule of statuses could only be met by re-running
  until the dice fell right. `mutation-report.pl compare` prints one line per mutant only one report holds, or whose
  class differs, and exits non-zero; three `MutationGateTests` pin the agreement, the detected-then-surviving
  disagreement, and the missing-mutant disagreement. This pair happened to agree on raw statuses too (0 differences
  over 215 rows, 192 of them counted), so the rule is what makes the next pair checkable rather than what made this
  one pass — and `mutation-report.pl` now writes UTF-8, because a key carrying the source's em dash warned on
  every print of it.
- **Two things written the day before were wrong and are corrected at the source.** The trials file called the `396`
  row an equivalent by absorption; the mutant it encoded (`eq` replaced by `eq && value.Contains`) is one Stryker
  never raises, and the two `Logical mutation`s it does raise on that line drop the arms after the equality test —
  both are killed, one of them by `A_value_that_merely_contains_a_protected_one_is_kept`. And the shard reports **6**
  survivors, not the 7 the triage implied, because that test is the pin for the pair.
- **One run of the pair was thrown away before it counted.** The first attempt died with `NU1201 ... does not support
  any target frameworks`: a `dotnet build` of my own was restoring into the same `rma-verify-all-nuget` volume while
  Stryker did. The two runs above ran alone, and no build or container ran beside them.
- **Gate:** `MUTATION_PROJECTS=privacy bash scripts/mutation.sh` — the gate itself, comparing the run with the new
  budget rather than measuring — prints `mutation survivors within budget: privacy` with `budget: 6 survivors, 0
  never executed, of 192 mutants`, exit 0; then `scripts/verify-all.sh suite` on this tree: exit 0, "all requested
  gates passed", **`Total tests: 866`**, none skipped.

## 2026-12-06 — The plan stops calling a shipped name pass missing

`plan.md` § 1 still listed the model-backed name pass as missing and ended the bullet "and none is configured",
while § 5 P3 and § 9 row 6 record it shipped the same day and measured 6 of 6 on the cue-less cases. A reader who
took § 1 as the summary of what is unfinished would have gone looking for work that exists, so the bullet is
corrected where it is written rather than beside it.

- **What it says now.** The pass shipped on 2026-12-06 behind `Privacy:NamePass:Enabled`, measured 6 of 6 on the
  cases with no cue, with the cue-present control still masked by the deterministic half, and it stays off until a
  deployment installs a chat model and accepts one more completion per triage — so what is missing is the
  deployment, not the pass.
- **What was checked for the same staleness.** `privacy` appears in `plan.md` beside numbers only in § 9 row 1,
  which was rewritten with the budget; `README.md`'s privacy paragraph carries the 192 and 6 the runs reported; no
  other statement in either file prices the privacy shard or calls the name pass missing.
- **What is still not done, and cannot be from here.** § 9 row 1's remaining half is a dispatch, which needs a
  pushed commit; the other rows need the owner's corpus review, CRM tenant, provider key and Stripe account.
- **Gate:** the documentation pins on this tree — `PlanDocumentTests` and `ToolDocumentationTests`, **4 passed, 0
  failed, 0 skipped** — after `dotnet build AIEnabledRma.slnx -warnaserror` in the pinned SDK image.

## 2026-12-06 — The mutation workflow stops telling operators that half its shards have no budget

The `workflow_dispatch` block in `.github/workflows/mutation.yml` opened with "The domain shards have no budget
yet", which stopped being true on 2026-12-05 when `domain-operations` and `domain-policy` were budgeted. A reader
dispatching a re-measurement was told, in the file that runs it, that five of the six shards had no number to compare
against — and after the privacy budget was rewritten the same day, none of them lacks one.

- **What the comment says now.** Every shard has a budget and a measuring run is hours long, so the dispatch exists to
  re-measure a shard after its code or its tests change; two such runs are what a budget is written from, and whether
  they agree is decided by `perl scripts/mutation-report.pl compare <first> <second> <project>`, which compares each
  mutant's class — detected, surviving, never executed — so a mutant killed on one run and timed out on the next is
  not a disagreement. The `measure` input's description says the same in one line, because that is the field an
  operator reads in the dispatch form without opening the file.
- **Checked rather than trusted.** The class and the plan's documentation pins pass on this tree: **47 passed, 0
  failed, 0 skipped** over `MutationGateTests` and `PlanDocumentTests` after a `-warnaserror` build in the pinned SDK
  image — the workflow assertions in that class read the same file, so a matrix or naming regression would have
  failed with the comment.
- **And the gate itself was run on a shard that allows no survivor**, because the new `compare` subcommand was added
  to the reader the gate depends on: `MUTATION_PROJECTS=domain-retention bash scripts/mutation.sh` reports 23 mutants,
  23 detected, 0 surviving, 0 never executed against its budget of 23, prints `mutation survivors within budget:
  domain-retention` and exits 0.
- **What this cycle did not do.** Nothing was pushed, so § 9 row 1's dispatch is still on the owner; the other rows
  need the owner's corpus review, CRM tenant, provider key and Stripe account. No code changed: the mutation gate's
  behaviour is the same, and what was wrong was what the tree told its operator about it.
- **Gate:** the 47 tests above and the `domain-retention` gate run, both on this tree.

## 2026-12-06 — The privacy budget's sixth survivor was a hole, and the budget allows five

Every number in `mutation/baseline.json` is a measurement, and so is every survivor the budget allows — the six
were recorded as equivalent on the strength of a written reason each. Re-reading those reasons against the code
found one that does not hold.

- **The claim, and the counter-example.** `PiiRedactor.cs:458` allows `Any(char.IsAsciiLetter) && Any(char.IsAsciiDigit)`
  to be replaced by `||`, and the budget called that equivalent because "every token SerialOrOrder matches contains
  both a letter and a digit". The pattern's second alternative is `\d{6,12}[-\u2013\u2014][A-Z0-9]{2,8}`, whose right side may
  be digits only: `123456-7890` matches it and carries no letter. Under the mutant the token becomes
  `[IDENTIFIER_1]`; under the original it is refused there and masked `[PHONE_1]` by the phone rule. Different
  placeholder, different `Counts`, so it is a hole — the same mistake, in the same file, as the `396` row corrected
  earlier the same day: an equivalence argued from the replacement text instead of from the inputs the check sees.
- **Red first.** `mutation/trials/privacy-458.txt`, one row: **1 row, 1 killed**, control `PiiRedactorTests` **39
  passed, 0 failed, 0 skipped**. The pin is
  `A_dashed_order_of_digits_is_a_phone_rather_than_an_identifier`, which asserts the placeholder and the counts
  rather than the masked text, since the number is masked either way.
- **Measured twice, then written.** Two runs of the shard, `MUTATION_MEASURE=1 MUTATION_PROJECTS=privacy
  scripts/mutation.sh`, both reporting **192 mutants tested, 187 detected (2 of them by timing out), 5 surviving, 0
  never executed**; `mutation-report.pl compare` exits 0 over all 192, so the pair is one measurement and the budget
  was written from it: **192 mutants, 5 survivors, 0 never executed**, the five keys being the equivalents that
  remain — `295:20`, `382:17`, `412:24`, `423:25`, `429:17`.
- **The gate was run against it, not assumed.** A third run in compare mode prints `budget: 5 survivors, 0 never
  executed, of 192 mutants` and `mutation survivors within budget: privacy`, exit 0, with the survivor identities
  diffing clean against the new list.
- **What changed in the documents.** `plan.md` § 9 row 1 and `README.md` carry 187 and five; the trials file says
  five equivalents and records why `458` left the list; the two other reasons checked in the same pass — `382`'s
  blank key, since supplied names are filtered to non-blank before they reach it, and `412`'s short-number guard,
  since the call site already refuses anything outside 13..19 digits — stand.
- **What this cycle did not do.** Nothing was pushed, so § 9 row 1's dispatch is still the owner's; no other shard's
  budget was touched, and the five remaining equivalence claims were re-read rather than re-proved, which is what
  makes the `458` finding a limit of this check and not a proof for the others.
- **Gate:** `scripts/verify-all.sh suite` on this tree: exit 0, "all requested gates passed", **`Total tests: 867`**,
  none skipped; plus the gate run above and the one-row trial.

## 2026-12-06 — The plan's open table now says what is finished and what only the owner can supply

§ 9 is the file a reader opens to decide what is left. Its rows were accurate about *what* was open and silent
about how much of it had been closed since the review, so closing it meant checking the claims rather than adding
another note beside them.

- **The tests the plan names exist.** All nineteen `Class.method` references in `plan.md` resolve in the test tree;
  the one apparent miss, `OperatorServiceTests.cs`, is a file named in § 9 row 1 rather than a test, and every
  § 2 finding reads **Resolved** — F4's five refusals are named in backticks rather than as `Class.method`, which
  is why a regex first reported them as missing, and F7–F9 are Low, which § 8 does not require a test for.
- **The gate says all six shards are gated.** `MUTATION_SELECT=1` prints `gated: domain-policy domain-operations
  domain-payment domain-retention domain-webhooks privacy` and `not gated (no budget): none`.
- **What § 9 now says at the end.** A closing paragraph records that every in-tree item is finished and measured:
  privacy's **192 mutants, 187 detected, 5 surviving, 0 never executed** from the two runs of the same day, six
  gated shards, and a suite green at **867 passed, 0 skipped** on this tree. The open rows are named with their
  owner inputs — the nineteen-article re-read with a regenerated `REVIEWED.sha256`, a real provider key, the Dataverse
  tenant and app registration, and the Stripe account — plus the push that row 1's dispatch waits on.
- **What was not done, and why.** Nothing was pushed, so no dispatch was started and the runner-side pair for
  privacy is still outstanding; rows 2–5 cannot be advanced from this machine at all.
- **Gate:** `PlanDocumentTests` and `MutationGateTests` on this tree — **47 passed, 0 failed, 0 skipped** — after a
  `-warnaserror` build in the pinned SDK image.

## 2026-12-06 — The two survivors the other budgets allow are equivalent, read against the code

The privacy shard's sixth allowed survivor turned out to be a hole rather than an equivalent, so the two the
others still allow were read the same way: against the code the mutant reaches, not against the reason written
beside it. Both hold, and neither can be pinned.

- **`RmaPolicyEvaluator.cs:305:18` (policy, the `String` mutation of `ruleId = string.Empty` to
  `"Stryker was here!"`) cannot be observed.** `MatchesFraudIndicator` is private with one call site —
  `Evaluate`, line 76 — which reads `fraudRuleId` only inside the true branch (`fired.Add(fraudRuleId)`). The
  mutation is on the false path, where the parameter is written for definite assignment and read by nothing, so
  no assertion inside the shard's filter or outside it separates the two files. The budget stays at one.
- **`EfWebhookEventLedger.cs:50:17` (the explicit `await transaction.RollbackAsync`) cannot be observed either.**
  The mutant drops the rollback from the branch where the insert returned no rows. `await using var transaction`
  disposes the transaction uncommitted, and a disposed transaction is rolled back, so the answer (`false`), the
  row filed (none) and the rollback are the same. The measurement agrees rather than replacing the reading: the
  mutant survived both runs of 2026-12-04, and `The_same_delivery_is_recorded_once` — which reaches line 50 —
  requires the third delivery on the same context to be accepted after the refused second one, which an open
  transaction would refuse, then finds two events and two items. Those tests run against a live PostgreSQL and
  `Assert.Skip` without one, so a skipped suite could not have produced the guard kill recorded in the same runs.
- **Nothing was pinned, because nothing can be.** Neither mutant changes an answer, so there is no assertion that
  would fail on it. The entry of 2026-12-05 reached this reading for the same three mutants; what is new is that
  the privacy hole has shown what an unchecked reason costs. Both files are older than their measurements — the
  policy file last changed on 2026-12-03 (`75d99f3`), the ledger on 2026-11-23 (`28e0401`) — so the lines the
  budgets name are the lines read.
- **One claim beside them was wrong, and is corrected in place.** § 9 row 1 said the webhooks budget "records two
  survivors", which stopped being true on 2026-12-05 when `A_blank_number_is_answered_without_a_lookup` killed the
  blank-number `return`; `mutation/baseline.json` has recorded one since. The sentence now says what the file says.
- **The plan's closing numbers hold at this commit.** § 9 ends by saying the suite on this tree is 867 passed
  and that every shard is gated. Measured here rather than read: the suite reports **867 passed, 0 failed, 0
  skipped (4 m 41 s)** against a live PostgreSQL, and `MUTATION_SELECT=1` prints all six shards under `gated:`
  with `not gated (no budget): none`. Neither measurement changed a file, so no budget and no test moved.
- **Gate:** `PlanDocumentTests` and `MutationGateTests` — **47 passed, 0 failed, 0 skipped** — and the full suite
  **867 passed, 0 failed, 0 skipped** — after a `-warnaserror` build in the pinned SDK image. Nothing pushed.

## 2026-12-06 — The privacy budget is confirmed by a runner pair at the pushed commit

- **The push.** `main` went up `b27ac70..5c288c0`, 24 commits, after `git push --dry-run` printed the ref
  range; `origin/main` and `HEAD` are the same commit now.
- **Two dispatches at that commit.** `47707585284` and `47707773880`, both `projects: privacy` with
  `measure: true` at `5c288c0`. A third, `47707577379`, died 38 seconds in on the runner's connection to the
  registry — `docker: failed to copy: read tcp …: connection reset by peer` while pulling the SDK image, which
  the script reported as `FAIL privacy — stryker did not finish` — so nothing was measured, no artifact was
  uploaded, and it is not part of the pair. The shard's concurrency group runs one privacy job at a time, which
  is why the second queued behind the first; the pair took about seven minutes end to end.
- **They agree, mutant for mutant.** Each report counts `5|187|2|0|192|23`: five surviving, 187 detected (two of
  them by timing out), none never executed, 192 in the population, 23 excluded. `mutation-report.pl compare`
  prints no difference over all 192 and exits 0, and `survivors` on both trees is byte-identical to
  `budget-survivors mutation/baseline.json privacy` — the same five keys, on the same lines, for the same
  replacements.
- **So the budget was confirmed, not rewritten.** It already read 192 mutants, 5 survivors and 0 never executed
  on 2026-12-06, from the two runs on this machine that followed the `458` pin; this pair is that number measured
  at the commit the remote holds, which is what row 1 was waiting for. `mutation/baseline.json` is unchanged —
  confirming a budget is not editing one — and § 9 row 1 and the README now name the pair instead of saying the
  row needs a push.
- **The 38-second failure is worth the line it takes.** It reported `stryker did not finish` for a registry
  reset, which reads like a shard failure in the check list; the next two dispatches pulled the same image and
  ran to completion, and nothing in the tree changed for it.
- **Gate:** `PlanDocumentTests` and `MutationGateTests` — **47 passed, 0 failed, 0 skipped**. The budget itself is
  compared by the run rather than by a test: `scripts/mutation.sh` gates against `mutation/baseline.json`, and it
  is the number the pair above reproduces.

## 2026-12-06 — The gate itself compares all six shards at the pushed tip

- **The dispatch.** `47713164893`, `measure` off and no `projects` input, so the whole matrix ran, at
  `29f720d` — `HEAD` and `origin/main` were that commit with a clean tree. Attempt 1, conclusion
  `success`; every job carries `MUTATION_MEASURE: 0` and runs `bash ./scripts/mutation.sh`, which is the
  comparison against `mutation/baseline.json` and not a measurement.
- **What each shard printed.** Each job ends `mutation survivors within budget: <shard>` and no `FAIL`
  line appears anywhere: `domain-retention` 23 mutants, 0 surviving; `domain-policy` 95, 1;
  `domain-webhooks` 18, 1; `domain-payment` 35, 0; `domain-operations` 130, 0; `privacy` 192 with 187
  detected (2 of them by timing out), 5 surviving and 0 never executed. The rows counted apart print
  beside them — 11, 46, 1048, 23, 45, 23 — and each budget line repeats the number in the file
  the run was compared with.
- **Why this is not the pair's evidence again.** A measure run reports numbers and compares nothing, and
  row 1 closed on two of those agreeing mutant for mutant. This run is the gate's own comparison:
  survivor counts against the budget, then the surviving mutants by identity, where a shard that killed
  one and created another fails on the diff. It is also the first time all six shards were compared at
  the commit the remote holds rather than on this machine.
- **What it cost.** Five shards finished in about two minutes each; `domain-operations` took 33
  (22:56:53Z to 23:30:38Z), the shard whose 130 mutants are the most in the matrix. Each shard's JSON
  report is uploaded under its own name and kept 30 days.
- **Nothing moved.** `mutation/baseline.json` is unchanged, and the commit carrying this entry touches
  `plan.md`, `README.md` and `progress.md` only, so the run's evidence describes the same code.
- **Gate:** `PlanDocumentTests` and `MutationGateTests` — **47 passed, 0 failed, 0 skipped**.


## 2026-12-06 — The gate fails a shard that tests fewer mutants than its budget records

- **The hole.** `scripts/mutation.sh` compared survivors with the budget twice — the count (`-gt`) and
  then the identities (`diff`) — and never the population. A shard whose `mutate` glob stopped matching
  reports 0 mutants, an empty survivor list against an empty budget list, and passed. That is not
  hypothetical: on 2026-12-03 the webhooks shard finished in 3m22s having created no mutants, because its
  glob named `Operations/WebhookEvents.cs`, which holds only an entity, a record and an interface
  (section 9). The fix then repointed the shard; no rule stopped the next glob from going quiet.
- **Red first.** `A_shard_that_tests_fewer_mutants_than_its_budget_records_fails` was written against the
  script as it stood and failed on it: 1 failed, 0 passed, "the gate does not compare the run's population
  with its budget's".
- **The rule.** The run's `mutants` is compared with the budget's after the budget line and before the
  survivors, and a shortfall fails the shard with `is not mutating the code it was measured over`. Growth is
  not a failure — new mutants that are killed stay inside the budget — while a shortfall means the
  budget describes a population the run is no longer mutating, and the answer is the pair of runs that
  measures the shard at this commit rather than a smaller number in the file.
- **Why the comparison is one-sided.** The gate is a floor on detection, not an equality check: a change
  that adds mutants and kills them is doing more than the budget asked for, while a change that removes
  them is the one that can hide a survivor, and nothing in a run's report says which mutants left.
- **At the tip.** All six shards test exactly what their budgets record — 23, 95, 18, 35, 130 and 192 —
  so the check passes on the gate run `47713164893` and would have failed the webhooks incident.
- **Gate:** `PlanDocumentTests` and `MutationGateTests` — **48 passed, 0 failed, 0 skipped** — after
  `bash -n scripts/mutation.sh`.


## 2026-12-06 — The model half of the name pass gets tests and a mutation budget

- **What had no test at all.** `ModelNameRecognizer` — the prompt, the one-completion rule, the parsing
  and the three refusals of the model half of the name pass — was constructed by nothing in the suite:
  the pipeline tests hand the seam a `StubNameRecognizer`, so the only code that turns a provider's
  prose into that contract had no test in front of it. Section 9 row 6 names the class beside
  `PiiRedactorTests` and `TriagePipelineTests`, which is true of the session half and was not true of
  this class.
- **Sixteen cases now.** `tests/AIEnabledRma.Tests/ModelNameRecognizerTests.cs` pins one completion
  carrying the statement and every turn joined by `---`, temperature 0 and 200 output tokens against the
  agreed schema, blank texts spending no call, a JSON object read out of prose, the three failure
  messages by exact text, the trimming and the 64-character rule, the 32-candidate bound, a provider
  failure propagating rather than becoming an empty answer, a log line carrying the count and no name,
  and the guard naming `redactedTexts` rather than the `source` LINQ reports.
- **Four holes, applied alone and failing the test that owns each.** The null guard removed: 1 failed.
  The empty-answer refusal removed: 2 failed. The `||` that requires a `names` array turned into `&&`:
  1 failed. The wrong-shape refusal removed: 3 failed. The unmutated file is 16 passed, 0 skipped.
- **Measured, and it is a seventh shard.** `mutation/stryker-namepass.json` mutates
  `**/ModelNameRecognizer.cs` against that class: **45 mutants, 44 killed, 1 surviving, 0 never
  executed**, from two consecutive runs whose reports agree on all 45 (`compare` prints "say the same
  about all 45 mutants" and exits 0), and the gate run with the budget in place prints
  `mutation survivors within budget: namepass`. The one survivor is the `Equality mutation` of
  `start < 0 || end <= start` to `end < start`: `start` is the index of a `{` and `end` of a `}`, so the
  two can never be equal and no text tells those comparisons apart.
- **The first name was refused by a test, and that is the point.** `privacy-namepass` made the
  matrix-only test fail because it contains `privacy` — a shard name that is a prefix of another is a
  second mention of it in every check that looks for one — so the shard is `namepass`. The matrix, the
  script's default list, `mutation/baseline.json`, the two config theories and the reachability list
  carry it, and `MUTATION_SELECT=1` prints seven gated with `not gated (no budget): none`.
- **Gate:** `PlanDocumentTests` and `MutationGateTests` — **50 passed, 0 failed, 0 skipped** — the new
  class **16 passed**, the full suite **886 passed, 0 failed, 0 skipped (4 m 2 s)** against a live
  PostgreSQL, and the shard's own gate run **`mutation survivors within budget: namepass`**.

## 2026-12-07 — The name-pass mutants the tests kill are rows a script can rerun, not prose

The `namepass` shard's four holes were recorded as "applied alone and failing the test that owns each",
with the counts 1, 2, 1 and 3 — a claim with no committed list behind it, because
`mutation/trials/name-pass.txt` covers the redactor's name pass and not the model half added on
2026-12-06.

- **The rows.** `mutation/trials/name-pass-model.txt` holds the four `ModelNameRecognizer` mutants that
  `ModelNameRecognizerTests` kills: the `ArgumentNullException.ThrowIfNull` deleted (58), the
  empty-answer refusal deleted (99), the `||` that requires a `names` array turned into `&&` (112) and
  the wrong-shape refusal deleted (114). Three are statement mutations with a blank replacement; the
  fourth is the logical mutation of the `||`. The test column names the method, not a case, because
  deleting either refusal is a fault every answer of that shape sees — two cases for the empty answer,
  three for the wrong shape — while the `&&` row is the one answer whose property exists and is not an
  array, `{"names":"Ada"}`.
- **The budgeted survivor is noted beside them and is not a row.** `ModelNameRecognizer.cs:104:26`, the
  `Equality mutation` of `end <= start` to `end < start`, cannot be killed: `start` indexes a `{` and
  `end` a `}`, so the two can never be equal. A surviving row fails this trial by design, so the key and
  the reason sit in the same file as a comment, and the shard's budget keeps the one survivor it records.
- **Re-run end to end on this machine.** `scripts/mutation-trial.sh mutation/trials/name-pass-model.txt
  --file src/AIEnabledRma.Ai/ModelNameRecognizer.cs --project src/AIEnabledRma.Ai/AIEnabledRma.Ai.csproj
  --control ModelNameRecognizerTests`: **4 rows, 4 killed, 0 survived, 0 without a verdict**, and the
  unmutated file green under `ModelNameRecognizerTests` (**16 passed, 0 failed, 0 skipped**); the
  complete run, one line per row in list order plus the control, is
  `mutation/trials/name-pass-model.log`. `--check` resolved all four rows against the file first
  (`resolved 4 row(s)`, exit 0).
- **The list is kept honest by the suite.** `MutationTrialTests` carries it in both theories — the row
  count (4) and the `--check` against `ModelNameRecognizer.cs` — so a moved line turns a test red rather
  than into a row that applies nothing and reports whatever the test host was already carrying.
  `README.md`'s `namepass` paragraph names the file and its result.
- **Gate:** `MutationTrialTests` **10 passed, 0 failed, 0 skipped (4 s)**, the trial above exit 0 with
  all four rows killed and the control green. No budget moved; nothing pushed.
## 2026-12-07 — A pull request gates the shards its change can reach

`mutation.yml` ran nightly and by dispatch, so a survivor regression was found by whoever read the
night's report, a day after the change merged. A pull request had no answer at all.

- **The trigger and the question.** `pull_request` is a third event beside `schedule` and
  `workflow_dispatch`, and it carries no `paths:` filter: a path list there is a second copy of what can
  be mutated, and a shard whose globs point outside it would be skipped on every review while its job
  still showed green. Each matrix job asks its own question instead - does the diff against
  `github.event.pull_request.base.sha` match a glob in `mutation/stryker-<shard>.json`? - so the matrix
  stays the only list of shards, and a shard that starts mutating a new file is selectable the moment
  its config says so. The diff needs the base commit, so the checkout fetches full history rather than
  one commit.
- **The selector, run against every committed config.** `scripts/mutation-touched.sh <project>` reads
  changed paths on stdin, takes the `mutate` entries from that shard's config and matches a
  `**/<tail>` glob at any depth. By hand over all seven configs with a file each one mutates, every
  shard matched and exited 0; every shard exited 1 for `README.md`, and an empty change list exits 1
  with `no changed file matches` on stderr. The first runs found two ways it failed silently: an
  expanded word is one `case` pattern, so `$tail|*/$tail` in a variable matches a literal `|` and
  nothing else (the alternatives are written in the source now), and a config read on a
  `core.autocrlf` checkout carries a CRLF into the glob, which then matches no path at all (the reader
  strips it).
- **What a job does with the answer.** A `Decide` step writes `run=1` or `run=0`. The gate step runs
  only when the answer is 1 or the event is not a pull request; `MUTATION_MEASURE` stays `0` on a
  review, so the run compares survivors with the committed budget; and a shard the change cannot reach
  has a step of its own, named after the one it stood in for, saying nothing was measured or gated.
  The concurrency group gains a `pr-<run_id>` suffix on pull requests only: a review is not a
  measurement, and as a pending run in the shard's group it could be cancelled by the next nightly -
  the loss the per-shard group exists to prevent - or hold a review for hours behind one.
- **Red first, then green.** `MutationGateTests` failed before the change with **4 of 50 red**: the new
  selector test on the missing script, and the three workflow tests on the old condition, the old group
  and the two-conditioned-steps count. `py -3 -c "import yaml; yaml.safe_load(open('.github/workflows/mutation.yml'))"`
  parses the file and names six steps and the seven-shard matrix. With the selector, the workflow and
  the test's own expected expressions in place, `MutationGateTests|MutationTrialTests` is **60 passed,
  0 failed, 0 skipped (17 s)**.
- **Gate:** that test run, `bash -n scripts/mutation-touched.sh` clean, and the seven hand runs above.
  No budget moved; nothing pushed.
## 2026-12-07 — The scope guard is the eighth shard, and its fifteen holes are tests

`ScopeGuard` decides whether a question may reach the model at all — its refusals are what a customer
sees and what the audit log records — and no shard mutated it.

- **A probe first, then a narrower shard.** Mutating `ScopeGuard.cs` and `ScopeGuardVocabulary.cs`
  together reported **98 mutants, 23 detected, 75 surviving, 0 never executed**: 15 of the survivors in
  the guard, 60 in the vocabulary. The vocabulary's sixty are a derivation — stems, function words,
  ordering — rather than a decision, so the shard mutates `ScopeGuard.cs` alone (34 mutants) and the
  vocabulary file is recorded as not yet sharded rather than folded into a budget it would dominate.
- **Fifteen holes, each pinned by a test that fails on it alone.** `ScopeGuardTests` (14 cases) now names
  both constructor guards by parameter, the no-topic-word refusal by its whole message, the `request`
  guard, the reason of each of the six refusals, the boundary where the ratio equals its minimum (0.2 is
  in scope), and which turns count: a statement-less question answered from a customer turn, only the last
  customer turns, and an assistant turn excluded. `mutation/trials/scope-guard.txt` applies the fifteen:
  **15 rows, 15 killed, 0 survived**, control **14 passed**. One row is not literal: the statement removal
  at 155:9 spans four lines, so the row empties the sequence (`Take(0)`), which is its observable effect,
  and the file's header says so.
- **Measured twice and compared.** Two consecutive runs of the narrowed shard: **34 mutants, 34 detected,
  0 surviving, 0 never executed** each, and `perl scripts/mutation-report.pl compare` prints
  `agree ... about all 34 mutants` with exit 0. A first attempt at the pair is not counted: the script was
  edited while a run was executing, bash resumed mid-file and died on `syntax error near unexpected token
  'fi'` after Stryker had written the report. Its numbers matched the later runs, but a crashed run is not
  half a measurement, so the pair above is two clean runs.
- **The gate reads it.** `mutation/baseline.json` records 34 mutants, 0 survivors and 0 never executed,
  dated 2026-12-07, and a gate-mode run (`MUTATION_PROJECTS=domain-scope bash scripts/mutation.sh`) prints
  `budget: 0 survivors, 0 never executed, of 34 mutants` and `mutation survivors within budget:
  domain-scope`, exit 0. The matrix, the script's default list, the config theories, the reachability list
  and the domain-shard partition carry the shard; README and plan §9 say eight shards.
- **Gate:** `MutationGateTests`, `MutationTrialTests`, `PlanDocumentTests` and `ScopeGuardTests` green
  below, and the gate-mode run above. Nothing pushed.
## 2026-12-07 — The scope guard's vocabulary is measured, and its three holes are tests

The guard shard mutates `ScopeGuard.cs` alone, and the probe that shaped it left sixty survivors in
`ScopeGuardVocabulary.cs`. Those were measured next: 64 tested mutants, of which four were already
killed, and 60 survived.

- **All but three are one family.** 59 of the 60 are the literal-mutation mutants of the function-word
  list — each word replaced by the empty string — and one is the statement mutation of the null guard at
  the top of `Derive`.
- **Two words are live, 57 are not.** `not` and `please` are the list's only entries that filter something
  the tokeniser has not dropped already: neither is a `TextTokens.Stopwords` entry, so emptying its literal
  lets the word through as a topic term. Every one of the other 57 is in that stopword list, so the
  tokeniser removes the word before the guard's filter runs and the entry never removes a token — removing
  it changes no token stream, in any sentence.
- **The three holes are pinned red first.** `ScopeGuardVocabularyTests` gained
  `A_function_word_carries_no_topic_signal`, which names all 59 words rather than reading the code's own
  set and asserts that `Tokens` keeps none of them, and
  `A_null_article_list_is_refused_by_the_derivation`, which asserts the guard's own refusal and its
  parameter name. `mutation/trials/scope-vocabulary.txt` applies the three: **3 rows, 3 killed, 0
  survived**, control **6 passed**, exit 0.
- **Why the file keeps no shard.** A first attempt extended the config to both files and measured twice:
  **98 mutants, 39 detected, 59 surviving, 0 never executed**, and every one of the 59 was a literal —
  including the two the trial kills. The same mutant dies in a fresh build and lives on the shard runner
  because the function-word set is a static initializer, executed once when the runner's test process
  starts and never re-run for the mutant that changes it. A shard over the file would therefore record a
  number that understates its tests and would invite a budget allowing two false survivors; the config is
  back to `ScopeGuard.cs`, and the 98-mutant run was discarded rather than written down as a budget.
- **Also recorded.** `MutationTrialTests` resolves the three rows against the file and counts them, and
  README and plan §9 state what the file's sixty survivors are and why only three needed rows.
- **Gate:** the trial above, `MutationTrialTests`, `MutationGateTests`, `PlanDocumentTests` and
  `ScopeGuardTests`, and a `-warnaserror` build below. Nothing pushed.
## 2026-12-07 — A pull request that changes a shard's tests runs that shard

The pull-request path selected a shard from its `mutate` globs alone, so the one change that creates a
survivor without touching mutated code — deleting a killing test, or weakening it until it stops
asserting — ran nothing at all.

- **The tests are read from the same config.** `scripts/mutation-touched.sh` now also reads
  `test-case-filter` from `mutation/stryker-<project>.json`, splits it on `|` the way the filter does,
  and takes each entry as a substring of a test class name, which is what
  `dotnet test --filter FullyQualifiedName~X` means: a file is selected when its name contains the entry
  or its text does, case folded, because a file can hold several classes. Nothing is listed in the
  workflow, so the matrix stays the only shard list and a shard that starts running a new test class is
  selectable the moment its filter names it.
- **Four defects the direct runs found, all before the suite could.** A filter with a single entry fed
  `read` a line with no newline, so the loop body never ran and namepass, domain-scope and the other
  single-token shards selected nothing. Ninety `basename` calls cost 16.9 s per invocation, 2.1 s with
  parameter expansion. A `**/*.cs` glob walked `bin` and `obj` — 74 MB of build output — which on a
  bind-mounted checkout is 46 s per invocation and made the test's 31 invocations look like a hung test
  host; a `find` bounded to `tests/<project>/<file>.cs` brought it to 0.19 s. And matching on file names
  alone missed `McpPolicyToolTests`, which is declared in `McpToolTests.cs`: the selector now also
  matches a file that holds the class, one `grep` over the list it already resolved rather than a walk.
- **Pinned by a test that runs the selector.** `MutationGateTests` gained
  `A_pull_request_that_changes_a_shards_tests_runs_that_shard`: for every committed config, every filter
  entry is resolved to a test file (failing the test if no class name contains it) and that path is fed
  to the script, which must exit 0 and name the path; then a test file no filter names must exit 1 for
  every shard, so a selector that selected everything fails too. Red first: the test failed on
  `domain-operations` naming `OperatorPolicyTests.cs` before the script changed.
- **The workflow says what it now does.** The trigger comment, the `Decide` step's comment and the
  not-touched step's message all named globs only; they now name the filter as well, so a reviewer reading
  a green list sees which question was asked.
- **Gate:** the selector run against every config's own test files (above), `MutationGateTests`,
  `MutationTrialTests` and `PlanDocumentTests` below, and the `-warnaserror` build. Nothing pushed.
## 2026-12-07 — The gate's own files select the shards they can change

The pull-request selection read a shard's `mutate` globs and the tests its filter runs, so three paths
that change what the gate measures selected nothing: the script that runs every shard, the budget every
shard is compared with, and each shard's own config. A pull request could edit the gate itself and merge
with no shard having looked at it.

- **Every shard for the gate, one shard for its config.** `scripts/mutation.sh` and
  `mutation/baseline.json` select all eight: the first is how every shard is run, the second is the
  number each is compared with, so a change to either can move any shard's survivors. A
  `mutation/stryker-<project>.json` selects that shard alone — it decides what that shard mutates, so it
  can change the population and the survivors without touching a line the shard runs on, and running
  seven other shards for one glob edit would be the nightly in review's time.
- **Derived from the selector's own location, not listed in the workflow.** The gate script is
  `$(dirname script)/mutation.sh` and the budget `mutation/baseline.json` beside the configs, so the
  matrix stays the only list of shards and a moved file is one edit in the selector rather than a list to
  keep in step.
- **Pinned by a test that runs the selector.** `MutationGateTests` gained
  `A_pull_request_that_changes_the_gate_runs_the_shards_it_affects`: for each committed config,
  `scripts/mutation.sh` and `mutation/baseline.json` must exit 0 and name the path, the shard's own config
  must exit 0, and the next shard's config must exit 1 — so a selector that ran every shard on every
  config edit fails too. Red first: it failed on `domain-operations does not run on scripts/mutation.sh`
  before the script changed.
- **The workflow and README say so.** The trigger comment, the not-touched step's message and the README
  paragraph name the gate's files beside the globs and the tests; the message a review reads when a shard
  was not run now lists all three questions.
- **Gate:** the selector run against every shard for the three paths (above), `MutationGateTests`,
  `MutationTrialTests` and `PlanDocumentTests` below, and the `-warnaserror` build. Nothing pushed.

## 2026-12-07 — The trial lists run on a schedule, so a dead pin is seen

The lists in `mutation/trials/` are the red-first evidence behind every "pinned" claim in the mutation
journal, and nothing executed them once they were committed: the command that produced each verdict
lived in the list's own prose, for a person to type again. A moved line, a renamed test or an assertion
weakened until a row stops failing left a green suite and a survivor list nobody had re-proved. The one
population the shard runner cannot kill at all was in the same position: the function-word list's 59
literals are static-initializer mutants that the runner initialises once and reports as surviving, and
the two live words among them were only ever killed by a fresh build per row.

- **The marks run nightly and on demand.** `.github/workflows/mutation-trials-scheduled.yml` runs at
  03:47 UTC — off the hour, and off the two 03:17 schedules — and by dispatch. One job, because 159 rows
  are less than half the smallest shard's mutants and the shards split for a 360-minute ceiling this
  work does not reach; queued rather than cancelled, because a trial stopped halfway proves nothing
  about the rows after it; 300 minutes, against a measured 29 s a row after a 52 s build.
- **Each list says what it is mutated against.** Three header lines — `# trial: file`, `# trial: project`,
  `# trial: control` — replace the `--file/--project/--control` half of each "Run:" block, so one file
  states the parameters instead of a command beside it that can drift from its rows. `mutation-trial.sh`
  reads them for any option not given; the policy evaluator stays the fallback for the temporary lists
  the suite writes, and `scripts/mutation-trials.sh` refuses a committed list that names nothing rather
  than mutating a file it does not mention.
- **One driver runs the directory.** `scripts/mutation-trials.sh` globs `mutation/trials/*.txt`, runs
  each list, keeps going after a failure so one broken list cannot hide the ones after it, and exits
  non-zero if any row survived or any control stopped passing. `--check` resolves every row without
  docker. The workflow names no list, so a new list is run by being committed.
- **Pinned by a test on each side.** `MutationGateTests` holds the workflow to a schedule, a dispatch,
  the driver by `bash`, queue-not-cancel, no `.txt` in its code and absence from per-push CI;
  `MutationTrialTests` runs the driver's `--check` over whatever is in the directory and requires each
  list's three header lines exactly once.
- **Gate:** `scripts/mutation-trials.sh --check` — 10 lists, 159 rows, every row resolved, exit 0; a full
  run of `mutation/trials/scope-vocabulary.txt` through its header alone (no `--file`, `--project` or
  `--control` on the command line) — 3 rows, 3 killed, control 6 passed, 140 s including its 52 s build;
  a planted survivor — one row on `ScopeGuard.cs:99` named against a class that cannot see it — reported
  SURVIVED and exited 1, with the source restored; `MutationGateTests` fails with the workflow absent
  and passes with it, `MutationTrialTests` runs the driver over the directory; the `-warnaserror`
  build. Nothing pushed.

## 2026-12-07 — A shard whose config cannot be read fails the pull request instead of skipping it

`scripts/mutation-touched.sh` answers three things: 0, the change reaches this shard; 1, it does not; and
2, the shard has no config or its config names no `mutate` globs. The `Decide` step tested the selector
inside an `if`, so every answer that was not 0 became `run=0` — the shard skipped, the job green, and the
step beside it saying the change matched no glob, no test class and no gate file. That sentence was
false: the config had not been read. It is the silent skip the workflow's own comments exist to prevent,
and Stryker would not have caught it either: with no globs it mutates the whole project and still reports
a number, about a population nobody chose.

- **The step reads the status, not an `if`.** `status=0`, then `git diff … | bash
  ./scripts/mutation-touched.sh … || status=$?`, then a `case`: 0 writes `run=1`, 1 writes `run=0`, and
  anything else writes an `::error::` annotation naming the shard's config and exits on that status, so
  the job is red and the check list names the shard whose config is broken. The comment above the step
  says why 2 is not "untouched".
- **Pinned by the step's own text.** `MutationGateTests` extracts the `Decide` run block from the
  workflow and requires the `0)` and `1)` branches, `|| status=$?`, a `*)` branch that `exit`s on the
  status, and `run=0` written before that branch — a two-way fold cannot come back without failing it.
  It also runs the selector with a shard that has no config and asserts 2 and `no config for`, the
  status the branch exists for.
- **The step run outside Actions.** The extracted body with the two `${{ }}` expressions substituted,
  in the repository: a shard with no config exits 2, writes no `run=0`, and prints the `::error::`;
  `privacy` over the last three commits writes `run=1`; `namepass` over the same change writes `run=0`
  with the selector's own "no changed file matches" line on stderr.
- **Gate:** red first — the new test failed on the two-way step, `Assert.Contains` for `exit "$status"`;
  then 57 tests passed across `MutationGateTests` and `PlanDocumentTests`, and the `-warnaserror` build
  was clean. Nothing pushed.

## 2026-12-07 — A newer pull-request run supersedes the waiting one instead of queueing behind it

The pull-request concurrency group was keyed on the run id, so no two pull-request runs ever shared a
group: each push queued its own full set of shards behind the one before it. Three pushes to a branch
were three multi-hour runs, two of them about code the newest commit had already replaced, and a
review's check list filled with runs that could never be superseded. The key is the pull request now,
so a newer push joins the group its predecessor is waiting in and GitHub cancels that waiting run — the
cancellation `cancel-in-progress: false` does not suppress, because it is the join that cancels a
pending run, not the flag.

- **Only the waiting one is cancelled.** `cancel-in-progress` stays false: a run that has started — a
  review's or a measurement's — is never killed halfway. Two pull requests carry different numbers, so
  one review cannot cancel another review's waiting run, and nightlies and dispatches keep the `shared`
  suffix with the serialisation they had.
- **Pinned by the group test.** `MutationGateTests.A_shard_this_dispatch_did_not_name_waits_in_its_own_group`
  now requires `github.event.pull_request.number` in the suffix, `github.run_id` absent from it, the whole
  group expression written out, and `cancel-in-progress: false` beside it — the per-run key cannot come
  back without failing it.
- **Docs.** The concurrency comment says why the key is the pull request and not the run, and what stays
  uncancelled; the README paragraph says a second push supersedes its own waiting run.
- **Gate:** red first — the test failed on `github.event.pull_request.number` not being in the group;
  then 57 tests passed across `MutationGateTests` and `PlanDocumentTests`, and the `-warnaserror` build
  was clean. Nothing pushed.

## 2026-12-07 — Every survivor the budget allows carries its reason beside the allowance

Eight mutants are allowed to survive — five in privacy and one each in namepass, domain-webhooks and
domain-policy — and only privacy's five had their argument written down, in
`mutation/trials/privacy-survivors.txt`. The other three were recorded as equivalent in the README and
the plan: prose a reader had to find, and nothing beside the budget that could be checked against it. An
allowance whose argument lives somewhere else is the hole this gate exists to keep out of the tree.

- **The reason sits with the allowance.** Each project in `mutation/baseline.json` gains `reasons`, keyed
  by the exact string in `survivingMutants`; a project that allows nothing carries an empty map, so an
  allowance cannot be added without one and a reason cannot outlive the mutant it describes.
- **The three new arguments, each read off the code.** namepass: `start` indexes the first `{` and `end`
  the last `}`, one character cannot be both, and `start < 0` has answered otherwise, so `end <= start`
  and `end < start` cannot differ. webhooks: `transaction` is `await using` and the false path returns
  without a commit, so disposing it rolls back exactly what the explicit call does. policy: `ruleId` is
  an `out` parameter whose only caller reads it inside the `if (MatchesFraudIndicator(...))` arm, so the
  false path discards the value.
- **Pinned as a set, not a count.** `MutationGateTests.Every_allowed_survivor_carries_the_reason_it_is_allowed`
  requires `reasons` and `survivingMutants` to be the same set, the list to agree with the `survivors`
  count, and every reason to be at least 80 characters — a label like "equivalent" falls short. Red
  first: with the map absent the test failed with `KeyNotFoundException`.
- **The reader and the preflight still work.** `mutation-report.pl entry` and `budget-survivors` read the
  entries unchanged (192/5, 45/1, 18/1, 95/1), and `MUTATION_SELECT=1` still gates all eight shards.
- **Gate:** red first as above; then 58 tests passed across `MutationGateTests` and `PlanDocumentTests`,
  and the `-warnaserror` build was clean. Nothing pushed.

## 2026-12-07 — The shard selector reads test-file declarations, not mentions of a name

`scripts/mutation-touched.sh` selected a shard for any test file whose text contained one of its
`test-case-filter` entries. Privacy's filter is `PiiRedactor|Redact`, and seven files mention that type:
`PiiRedactorTests.cs`, which declares the class, and six that only construct it or write about it —
`MutationGateTests.cs` among them, which names it twice in prose. A pull request editing any of those six
ran privacy's 192 mutants: hours of a shard whose survivors such a change cannot move.

- **A declaration is what the filter runs.** The content rule now matches `class`, `record`, `struct` or
  `interface` followed by a name containing the entry, which is the class `dotnet test --filter
  FullyQualifiedName~X` would run, and it keeps the case the rule was written for: `McpPolicyToolTests`
  is declared in `McpToolTests.cs`, and that file still selects `domain-policy`.
- **Measured on the selector itself.** Privacy's set for one changed path falls from seven files to one:
  `MutationGateTests.cs` and `TriagePipelineTests.cs` now answer exit 1, `PiiRedactorTests.cs` still exit
  0, and every committed filter entry still resolves to a declaring file
  (`A_pull_request_that_changes_a_shards_tests_runs_that_shard`). The regex costs nothing measurable: ten
  invocations took 12.9 s before the change and 12.9 s after, on this machine.
- **Pinned.** `MutationGateTests.A_test_file_that_only_names_a_class_in_a_comment_does_not_select_its_shard`
  runs the selector on `MutationGateTests.cs` (exit 1, the "no changed file matches" line) and on
  `PiiRedactorTests.cs` (exit 0, naming the file and the entry). Red first: it failed with `Assert.Equal`
  1 against 0 while the text rule was in place.
- **The narrowing has an edge, and it is visible.** An entry that named a test method rather than a class
  would now select nothing, because no type is declared with that name; the per-entry resolution in
  `A_pull_request_that_changes_a_shards_tests_runs_that_shard` fails on that entry instead of the shard
  quietly never running.
- **Gate:** red first as above; then 59 tests passed across `MutationGateTests` and `PlanDocumentTests`,
  and the `-warnaserror` build was clean. Nothing pushed.

## 2026-12-07 — plan §9 records the pull-request gate, the trial lists and the audit that answered itself

§9 closed with "nothing else in this plan can be advanced from this machine" and described the gate as
nightly and dispatch only, which stopped being true when the pull-request path, the trial schedule and the
budget's reasons went in. The plan is the document that says what is left, so a reader of it did not know
that a review runs the shards it can reach, that the trial lists run nightly, or that an allowed survivor
carries its reason beside the allowance.

- **A seventh row, and what actually closes it.** Row 7 records the pull-request path - the three rules the
  selector applies, exit 2 failing the `Decide` step, the concurrency group keyed on the pull request - and
  says the remaining work is a push, one real pull request to watch and the job marked required, owned by us
  on the owner's go. Rows 2-5 stay as they were: they need the four owner inputs.
- **A dated paragraph after the 2026-12-06 one.** It records the trials job (ten lists, 159 rows, 03:47 UTC
  and dispatch, resolve first then run, each list naming its own file, project and control), the `reasons`
  map (same set as `survivingMutants`, one sentence each, and the three that had only README or plan prose),
  and the selector's declarations rule with its measurement - privacy's selection for one changed path from
  seven files to one.
- **The static-initializer audit, answered by reading.** The runner's blind spot is narrower than "static
  initializers": what it cannot activate is a static initializer whose value is consumed only by another
  static initializer, which is `ScopeGuardVocabulary.FunctionWords` read only by `FunctionWordStems` - the
  file that keeps no shard. Every other static field in a mutated file is read at run time (`NotAName` at
  295 and 351, `MatchTimeout` at 323, `DefaultStaleAfter` passed into the run by a test harness), so those
  mutants are activated per call. No test pins that distinction because it describes Stryker's runner rather
  than this tree; the reasons map is what forces a sentence when a survivor appears.
- **Gate:** `PlanDocumentTests` passed, the table holds the six rows it had plus row 7, and `git diff` is
  plan.md only - no code changed, so no build or suite re-run was owed. Nothing pushed.

## 2026-12-07 — A trial row that hangs fails in ten minutes instead of taking the job

Nothing bounded a trial row. `run_mutant` ran one container per mutant with no timeout, so a mutant whose
test host never answered held the trials job until its 300-minute ceiling and every list after it never ran -
the loss the driver's "keep going" exists to prevent, arriving through the row instead of the list.

- **The bound.** Both runs, the mutant's and the unmutated control's, are wrapped in
  `timeout "$TRIAL_TIMEOUT"` with a 600 s default: twenty times the slowest row measured here (about 29 s on
  this machine), so it only fires on a hang. A killed run is its own verdict (`TIMEOUT`, from `timeout`'s
  124) and fails the run like a row that produced no verdict. A machine without `timeout` refuses the run
  rather than quietly going unbounded.
- **The bound exposed a hole in the harness.** With `TRIAL_TIMEOUT=1` the three scope-vocabulary rows
  reported `TIMEOUT` and the run exited 1 in 39 s (the unbounded test-project build) - and it left
  `ScopeGuardVocabulary.cs` with its null guard deleted. `timeout` kills the docker client, not the container
  it started; the container kept running and wrote the mutated file back *after* `restore`, and the next run
  then could not resolve a row against its own file. That is the harness's one invariant ("the file is put
  back after every mutant and by an EXIT trap") broken by the new bound, so the timeout path stops the
  container by name (`rma-trial-$$`) and restores until `cmp` matches the bytes the run started with, ten
  tries, failing loudly if it cannot; the same settle runs before the control class, and the EXIT trap
  removes the container first.
- **Pinned red first.** `MutationTrialTests.A_row_that_hangs_fails_in_bounded_time_instead_of_taking_the_job`
  requires `TRIAL_TIMEOUT=${TRIAL_TIMEOUT:-600}`, both docker runs wrapped, both 124 branches, the
  `timeout is required` refusal, and the named-container settle (`docker rm -f "$CONTAINER"`,
  `cmp -s "$PRISTINE" "$FILE"`, `--name`). It failed on its first assertion against the unbounded harness.
  The trap assertion in `A_partial_run_is_a_failure_and_the_file_is_always_restored` moved from the old trap
  to its invariant, so the new trap does not break it.
- **Correction to the previous entry.** This cycle's plan paragraph claimed the shard runner's blind spot was
  "a static initializer consumed only by another static initializer". Stryker.NET runs static mutants in a
  fresh environment (`perTest` passes them to every test, since their coverage cannot be attributed), so that
  mechanism was an assumption, not the record. What the record shows: a shard over the vocabulary file
  reported all 59 literals surviving while trials that rebuild the file kill three of them, so those three
  were never activated on that shard, and the other 57 are words the tokeniser drops. None of the fourteen
  survivors in the eight budgets is a static initializer, so no allowed survivor depends on the question;
  plan.md and README.md now say that instead.
- **Gate:** probe re-run with the fix - 3 rows `TIMEOUT`, exit 1, `git status` clean for the mutated file;
  default run - 3 rows killed, control 6 passed, exit 0; `MutationTrialTests` 16 passed; `dotnet build
  -warnaserror` 0 errors. Nothing pushed.

## 2026-12-07 — The build in front of the rows is bounded, and a killed row puts its assemblies back

The bound above covered the rows and left one docker run in front of them: the one-time `dotnet build` of
the test project that every row's host starts from. A restore or a compiler that never answers there takes
the whole job before any row's bound can fire, so the bound was protecting the half of the run that could
not be the problem - and it measured 30 to 48 s here, which is 60% of a row before a row exists. The
restore had the same shape of gap on the other side: it put the source file back, while the row also writes
build output - the mutated project's own assembly, and the copy of it the row leaves in the test host's bin,
which is the file a `--no-build` run loads - and a container killed mid-build or mid-copy can leave either
one half-written. The next row then runs a test against bytes no test built, and a green verdict from that
is not evidence of anything.
- **The build carries the same bound.** `dotnet build $TESTS_PROJECT` runs as
  `timeout "$TRIAL_TIMEOUT" docker run … --name "rma-trial-build-$$"`, and 124 is read the way a row reads it:
  `the test project did not build within …s`, not a build error. The container is named and removed for the
  reason measured last cycle - the bound kills the client, not what the client started - and the EXIT trap
  removes it beside the row's.
- **A timed-out build removes its output instead of restoring it.** There is no pristine assembly to put
  back to at that point, and an incremental build reads a truncated one as up to date, so the test
  project's `bin` and `obj` are removed and the next run builds them again. It is the one place where
  "put it back" cannot mean "the bytes the run started with", and the message says which happened.
- **A timed-out row puts both assemblies back.** Once the build has produced the test host, both files a
  verdict passes through are copied beside the source file, and `restore` writes all three back. `settle`
  now requires all three to match the bytes the run started with before it believes the tree is back, so a
  container still writing after the kill is caught inside the same ten tries; the EXIT trap restores all
  three and removes both temporary files.
- **Pinned red first.** `MutationTrialTests` gained
  `A_timed_out_row_puts_back_the_build_output_it_may_have_half_written` (both snapshots, both restores, both
  `cmp`s, the timed-out build's `bin`/`obj` removal and its message), the hang test's count of bounded
  docker runs went from two to three with the build's `--name`, and the trap assertion moved to the new
  trap. Against the script as it stood: 3 failed, 14 passed.
- **Measured, build bound.** `TRIAL_TIMEOUT=15 scripts/mutation-trial.sh mutation/trials/scope-vocabulary.txt`
  - the build alone takes about 30 s here, so that run is the build's path: `the test project did not build
  within 15s; its output was removed rather than left half-written`, exit 1, and the test host's
  `AIEnabledRma.Domain.dll` was afterwards absent (`cksum` reported no such file), which is the removal the
  message claims.
- **Measured, row bound and the restore.** A one-row list whose row replaces the derivation's null guard with
  `for (;;) { }` hangs the test that calls it. At `TRIAL_TIMEOUT=90` the build passed and row 1 reported
  `TIMEOUT`, with no `could not be put back` failure - so `settle` found all three files at the run's own
  bytes - then the control passed 6 in 524 ms and the run exited 1. Afterwards both assemblies read
  `2050418392 326144`, the checksums they had before the run, with the source file clean; the same mutation
  built on its own checksums to `1683945868 326144`, so the file left in the test host's bin is not the one
  the killed row had put there.
- **Measured, the ordinary path.** `scope-vocabulary.txt` under the default bound: 3 rows killed, control 6
  passed, exit 0, source clean - the per-row restore now also rewrites the assemblies, and the rows still
  rebuild the mutant and still fail on it.
- **Gate:** `MutationTrialTests` 17 passed (3 of them red before the script changed) and `PlanDocumentTests`
  passed; `dotnet build -warnaserror` 0 errors; `bash -n scripts/mutation-trial.sh` clean. Nothing pushed.

## 2026-12-07 — The output a timed-out build removes is every project's, not just the test project's

The entry above bounded the build and, when the bound fired, removed the test project's `bin` and `obj` so a
half-written assembly could not read as up to date. That was one project of the closure the build writes. The
mutated project's assembly is built in the same step, and it is the file a row copies into the test host: a
build killed while compiling it leaves a truncated `AIEnabledRma.Domain.dll` that the next incremental build
trusts, copies and never recompiles, so every row runs against bytes no test built - and the snapshot the run
restores to is that same truncated file. It is the defect the row restore exists to prevent, one level up, in
the path that fails the least often and is therefore easiest to leave.
- **The removal covers the projects in the tree.** The timeout path loops `src/*/*.csproj` and
  `tests/*/*.csproj` and removes each project's `bin/Debug` and `obj/Debug`. Which of them the killed build had
  already written is not something the harness can know, and all of it is regenerable output; restore output
  (`obj/project.assets.json` and the lock files beside it) is kept, so the next build does not restore again.
- **Pinned red first.** The assertion in `A_timed_out_row_puts_back_the_build_output_it_may_have_half_written`
  moved from the test project's single `rm -rf` to the loop and the per-project paths, with the reason written
  beside it. Against the script as it stood: 16 passed, 1 failed.
- **Measured.** `TRIAL_TIMEOUT=15 scripts/mutation-trial.sh mutation/trials/scope-vocabulary.txt` printed
  `the test project did not build within 15s; the Debug output of the projects in the tree was removed rather
  than left half-written` and exited 1, and afterwards `bin/Debug` and `obj/Debug` were gone for
  `AIEnabledRma.Domain`, `AIEnabledRma.Tests` and `AIEnabledRma.Web` - the mutated project included - with the
  working tree clean. A run from that cleaned tree then built in 75 s and killed all three rows with the
  control green (exit 0), so the removal costs a rebuild and nothing else.
- **Gate:** `MutationTrialTests` 17 passed and `PlanDocumentTests` passed (18 together); `dotnet build
  -warnaserror` 0 errors; `bash -n scripts/mutation-trial.sh` clean. Nothing pushed.

## 2026-12-07 — A trial killed from outside puts the tree back instead of leaving a mutant in it

The harness says the file is restored after every mutant and by an EXIT trap, and that held for the exits it
takes itself: a normal end, a survivor, a build that failed. It did not hold for a kill. Bash runs an EXIT trap
on a signal only when it has a handler for that signal, and this script had none, so a signal killed the shell
outright - the trap never ran.
- **Measured before.** `TRIAL_TIMEOUT=180 timeout 90 scripts/mutation-trial.sh` over a one-row list whose row
  hangs left `ScopeGuardVocabulary.cs` carrying the row's `for (;;) { }` mutation, both assemblies built from
  it (`1130328970 326144` against the pristine `2835658288 326144`) and the row's container still running
  (`rma-trial-19785`, up 59 s). A trial killed that way does not only lose its own verdicts: the next run
  starts from a mutated file and a mutated test host, which is the state the EXIT trap exists to prevent.
- **The signals now exit through the trap.** `trap 'exit 130' INT` and `trap 'exit 143' TERM HUP` turn a kill
  into an ordinary exit, and one `cleanup` is the EXIT trap: it stops both containers by name, then runs
  `settle` - the same `cmp`-verified restore the row timeout uses, printing its failure if the bytes cannot be
  put back - then removes the two temporary files. `cleanup` is installed before the build and both container
  names exist from the start, so a kill during the build stops its container too; `SNAPSHOTS` is set only once
  the snapshots exist, so an early kill never tries to restore files the run had not taken.
- **One limit, measured.** A signal delivered while the shell is waiting on a container is handled when that
  client returns, so a run killed inside a row exits within that row's own bound rather than instantly
  (measured on a probe: TERM during a 10 s foreground child ran the trap at 11 s, where `timeout` - which
  signals the group - ran it at 2 s).
- **Measured after.** The same command: exit 124, `ScopeGuardVocabulary.cs` clean, both assemblies back at
  `2835658288 326144`, no `rma-trial-*` container left, and `dotnet test --no-build` on
  `ScopeGuardVocabularyTests` green (6 passed) against the tree the kill left behind.
- **Pinned red first.** `A_trial_stopped_from_outside_puts_the_tree_back_and_stops_its_containers` requires
  the two signal traps, `trap cleanup EXIT`, the by-name removal of both containers and the settled restore;
  the older trap assertion in `A_partial_run_is_a_failure_and_the_file_is_always_restored` moved to the same
  invariant. Against the script as it stood: 2 failed, 16 passed.
- **Nothing else moved.** `scripts/mutation-trials.sh --check` still resolves 10 lists and 159 rows (exit 0),
  and `scope-vocabulary.txt` still runs 3 rows killed with the control green (exit 0) under the new trap.
- **Gate:** `MutationTrialTests` 18 passed and `PlanDocumentTests` passed (19 together); `dotnet build
  -warnaserror` 0 errors; `bash -n scripts/mutation-trial.sh` clean. Nothing pushed.

## 2026-12-07 — A list that hangs is stopped so the night still reports

The bound above is a bound on one mutant at a time, and nothing bounded their sum: 159 rows at the ten
minutes a hanging row may take is more than a day, and the job's own 300-minute ceiling would kill the run
with the lists after the bad one never attempted - the loss the driver's "keep going" exists to prevent,
arriving from the shape of the night instead of from one broken list.
- **Every list is stopped at its own ceiling.** `count * 90 + 300` seconds: three times the slowest row
  measured here (about 29 s) for every row, plus five minutes for the build and the control. The ten ceilings
  add up to 159 x 90 s + 10 x 300 s = 17,310 s - 288 minutes - against the job's 300, so a night in which
  every list reaches its cap still ends with a report rather than a runner kill. `MUTATION_TRIALS_LIST_TIMEOUT`
  overrides it, which is how the bound was proved with seconds instead of an hour.
- **A stopped list is its own sentence.** `timeout`'s 124 prints `did not finish within Ns and was stopped; the
  lists after it still run` and counts as a failed list, so the summary still names what was cut off. A machine
  without `timeout` refuses the run (`timeout is required to stop a list`) rather than going unbounded.
- **Stopped before the build finished, the tree's build output is swept.** In that state the cleanup had
  nothing to put back and left what the killed build had begun writing, and an incremental build reads a
  truncated assembly as up to date. `STOPPED` is set by the signal traps and the cleanup runs the same
  `drop_debug_output` the timed-out build runs, which is now one function both paths call.
- **Pinned red first.** `A_list_that_hangs_is_stopped_so_the_lists_after_it_still_run` asks for the ceiling,
  the override, the wrapper, the sentence and the refusal, and the stopped-from-outside test gained the
  `STOPPED` and `drop_debug_output` assertions: 2 failed, 17 passed before the scripts changed. The first
  draft of the sentence was single-quoted and printed `${budget}` literally; the probe caught it, and the
  test now pins the `%ss` form and the `"$budget"` argument rather than the words around them.
- **Measured.** `MUTATION_TRIALS_LIST_TIMEOUT=5 bash scripts/mutation-trials.sh`: all ten lists stopped, each
  with its own sentence, `== 10 list(s), 159 row(s)` and exit 1 - the driver reached the last list. Afterwards
  no `rma-trial-*` container existed, no source file was modified, and no project had a `bin/Debug`. The price
  of that sweep is a cold build for the next list: each of the ten paid its own 30-80 s build here.
- **Measured, the wrapper's healthy path.** `timeout 600 bash scripts/mutation-trial.sh
  mutation/trials/scope-vocabulary.txt`, which is the command the driver now runs: exit 0, 3 rows killed,
  control 6 passed.
- **One limit, measured.** A ceiling is exact between container runs, not inside one: `timeout` sent TERM at
  five seconds and the trial's trap waits for the container it is in, so each list in that probe ran its whole
  build (30-80 s) before stopping. Inside a row the same deferral is bounded by the row's own ten minutes.
- **Gate:** `MutationTrialTests` 19 passed and `PlanDocumentTests` passed (20 together); `MutationGateTests`
  58 passed; `dotnet build -warnaserror` 0 errors; `bash -n` clean on both scripts. Nothing pushed.

## 2026-12-07 — The list ceilings stay under the job's timeout because a test recomputes them

The entry above claims that a night in which every list reaches its cap still reports. That is arithmetic on
today's lists - 159 rows at 90 s plus 10 lists at 300 s is 17,310 s, 288 minutes, against the job's 300 - and
it is false at 166 rows. Nothing recomputed it, so the next list committed would have left a sentence in
README, plan and the driver's header quietly wrong, which is the shape of every figure this repository has had
to go back and correct.
- **The test recomputes it.** `The_list_ceilings_fit_under_the_job_timeout_and_the_documents_state_the_same_total`
  parses `count * 90 + 300` out of the driver - so it cannot agree with a second copy of the numbers - reads
  `timeout-minutes` from the scheduled workflow, counts the rows in `mutation/trials/` and fails when the total
  no longer fits. It also requires the computed figures in the files that state the claim: `17,310 s` in the
  driver, `288 minutes` in the driver, README and plan. A failure names the figure to write, not a diff.
- **Proved both ways.** Raising the ceiling to 120 s a row fails with `10 lists and 159 rows at 120 s a row
  plus 300 s a list add up to 22080 s (368 minutes) against the job's 300: raise timeout-minutes, or lower the
  ceiling`; changing README's 288 to 287 fails on `Not found: "288 minutes"`; the committed tree passes.
- **A format question answered by reading.** The row format cannot carry a mutant whose text contains `@`,
  which looked like the next item. No mutant in the eight committed Stryker reports has an `@` in its original
  or its replacement (grep over the reports: 0 and 0), and `@@` already means "an empty replacement" - the
  scope-vocabulary deletes are written that way - so the escape an extension would have used is taken. Nothing
  measured needs the change, so the format stays as it is.
- **Gate:** `MutationGateTests` 59 passed; `MutationTrialTests` 19 and `PlanDocumentTests` 1 (20 together);
  `dotnet build -warnaserror` 0 errors. Nothing pushed.

## 2026-12-07 — Every run reports what its build and its rows cost, and that report corrected a comment

The bounds here rest on a row measured by hand once: "about 29 s", taken on this machine, for the row bound's
multiple and for the driver's per-list ceiling. A number measured once cannot be re-read when the machine, the
project or the tests change. Every run now prints its own: each row's seconds beside its verdict on the console
and in the log, the build's seconds after it, and the total and the slowest row in the summary.
- **The first run with it disagreed with the comment that justified the ceiling.** `scope-vocabulary.txt`: build
  72 s, rows 60 s / 26 s / 23 s, 207 s in total, slowest row line 63 at 60 s. The ceiling's header said "three
  times the slowest row measured here, about 29 s", and 29 s is a typical row, not the slowest one: the first
  row of a list takes about two and a half times the rows after it, because it builds more of the tree. The
  basis now reads ninety seconds as three and a half times a typical row and one and a half times the slowest
  row seen, and as the largest round allowance whose ten caps still fit the job's 300 minutes - 120 s a row
  would need 368. Corrected in the driver's header, its inline comment and the test's remarks, rather than
  left as the figure that was true when it was typed.
- **Pinned.** `Every_run_reports_what_its_build_and_its_rows_cost` requires the start and per-row timers, the
  seconds in the log's row line, and the summary line that names the build and the slowest row, so the
  measurement is part of what a run produces instead of something somebody repeats.
- **A limit the arithmetic exposed.** A small list's ceiling can be below the row bound: three rows give
  570 s against a row that may take 600. A hanging row there is reported as a stopped list rather than as a
  `TIMEOUT` row, so the row that hung is not named - the list still fails, with its own sentence. Raising the
  floor to a row plus the build would take the ten caps past the job's 300 minutes, so the limit stands, and
  the figures in the driver's header are what any later change to it has to keep true.
- **Gate:** `MutationTrialTests` 20 passed with the ceiling test and `PlanDocumentTests` (22 together);
  `dotnet build -warnaserror` 0 errors; `bash -n` clean. Nothing pushed.

## 2026-12-07 — The plan, the workflow and the scripts now state one cost model

The harness work since the first bound is recorded cycle by cycle in this file, which is the right place for
what was measured and the wrong place for a reader deciding what the nightly costs. plan.md had one paragraph
on the trial lists, written before the row bound, the build bound, the restores, the signal cleanup, the list
ceilings and the per-row durations; and three files still priced a row at 29 s - the trials workflow, the row
bound's own justification, and the hang test's remarks - a figure the first run to report its own cost had
already contradicted, because a list's first row is 60 s.
- **plan.md gains "The trial harness, bounded at 2026-12-07".** Every bound and every restore in one place, the
  288-against-300 arithmetic with the test that recomputes it from the committed rows, the run's own
  measurement as its basis (a 72 s build, rows of 60, 26 and 23 s), and the limit that arithmetic exposed: a
  three-row list's ceiling is 570 s against a row that may take 600, so a hang there is reported as a stopped
  list rather than by the row that hung, and raising the floor would take the ten caps past the job's 300.
- **The workflow's timeout comment stops calling 300 headroom.** It said 159 rows were about 80 minutes and
  that 300 was "room for a slow runner rather than a limit the work needs"; the ten ceilings are fitted to 300,
  so the comment now says which number is a bound and which is headroom, names the measured run, and keeps
  GitHub's 360 as the outer limit.
- **The row bound's basis is corrected where it was written.** Ten minutes is ten times the slowest row
  measured (60 s), not twenty times a 29 s row, in `scripts/mutation-trial.sh` and in the hang test's remarks,
  with the first-row effect named so the next reading does not take 29 s for the worst case.
- **Checked.** The workflow still parses (`yaml.safe_load` reads `timeout-minutes: 300`), `PlanDocumentTests`
  and `The_list_ceilings_fit_under_the_job_timeout...` pass, and the three suites ran green together.
- **Gate:** `MutationGateTests` 59, `MutationTrialTests` 20 and `PlanDocumentTests` 1 - 80 passed;
  `dotnet build -warnaserror` 0 errors; `bash -n scripts/mutation-trial.sh` clean. Nothing pushed.
## 2026-12-07 — The full pass ran, and what it cost corrected the ceiling it was written for

Every bound in the trial harness was justified by rows measured a few at a time, and the plan's own
evidence stopped there: ten lists, 159 rows, none of it run end to end on one machine. It ran here, with
the committed lists and no changes to them: 159 rows, every row killed its mutant, no survivor, no row
without a verdict, every control class green, exit 0, **5,351 s (89 minutes)** end to end, with the ten
lists' own summaries adding to 5,322 s.
- **The per-list figures**, which is what the ceilings had never been checked against: name-pass-model 241 s,
  name-pass 867 s, operations-service 2,199 s (69 rows), policy-boundaries 379 s, policy-strings 625 s,
  policy-tier 94 s, privacy-458 77 s, privacy-survivors 356 s, scope-guard 368 s, scope-vocabulary 116 s.
- **A healthy list one row from being called hanging.** The ceilings were ninety seconds a row plus five
  minutes, fitted so the ten caps added up to 288 minutes against the job's 300. name-pass spent 867 s of its
  930 s cap - 93% - because two of its rows are 220 s and two more 221 s and 224 s in operations-service. The
  arithmetic was sound and the shape was wrong: a per-row allowance small enough to keep the caps under 300
  minutes stops a list whose rows are simply three times a typical row, and the caps were never the night's
  cost anyway. The night cost a third of the job.
- **The ceiling is now twice the slowest measured row.** 240 s a row plus five minutes for the build and the
  control: twice 224 s, and twice name-pass's 124 s a row. name-pass's cap is 1,980 s against its measured
  867 s. `MUTATION_TRIALS_LIST_TIMEOUT` still overrides it, so the bound is still proved with seconds.
- **The pass is the evidence, committed.** All ten logs are in `mutation/trials/` (three new: policy-boundaries
  and policy-strings had none, policy-tier had none), and each now ends with its list's own summary line,
  because `scripts/mutation-trial.sh` writes the summary into the log as well as to the console - proved by a
  fresh `policy-tier-rule-id.txt` run whose log ends `... without a verdict in 108s` with the console unchanged.
- **The test reads the pass, not a sum of worst cases.** `The_ceilings_clear_the_pass...` replaces the
  sum-under-the-job test: it parses the ceiling out of the driver, reads every list's total from the log
  committed beside it, requires each under that list's cap, requires their sum under the workflow's
  `timeout-minutes`, and requires `5,322 s` in the driver, README and plan. Red first:
  at `count * 20` the driver fails with `name-pass.txt took 867 s against its 440 s ceiling`.
- **The documents state the measurement.** Driver header, README, both plan paragraphs and the workflow's
  timeout comment now price the night at 5,322 s (89 minutes) and call the caps allowances rather than a
  budget the job is fitted to; the limit the old shape carried - a three-row list's 570 s ceiling below the
  600 s a row may take - is gone, because that list's ceiling is 1,020 s.
- **Gate:** `MutationTrialTests` 20, `MutationGateTests` 59 and `PlanDocumentTests` 1 - 80 passed;
  `dotnet build -warnaserror` 0 errors; `bash -n` clean on both scripts; `mutation-trials.sh --check` resolves
  10 lists and 159 rows. Nothing pushed.
## 2026-12-08 — A hard kill's recovery note names the assemblies it leaves behind

`scripts/mutation-trial.sh` restores three files after every row and through an EXIT trap — the mutated source,
the project's rebuilt assembly, and the copy the row puts in the test host's bin — and the note at the end of its
header still described the first alone: "If the machine dies mid-run the file is left mutated: `git checkout --
<file>` puts it back". A SIGKILL or a dead machine runs no trap, so `git checkout` returns the source and leaves
both assemblies built from the mutant, and the test host's copy is the file a later `--no-build` run loads.
- **The note now names the build output.** It says all three are restored, that the assemblies are untracked so
  git cannot put them back, and that the mutated project's output and the test host's copy have to be removed
  with the source before anything else is built.
- **README repeats the restore, not the recovery, and already names both.** Its trial paragraph says a timed-out
  row puts back the mutated project's assembly and the copy in the test host's bin as well as the source file,
  which is the build-output sentence the header lacked; no README sentence claims `git checkout` recovers a run.
- **Gate:** `bash -n scripts/mutation-trial.sh` clean; the change is five comment lines in the header, so no
  behavior, test or build was touched. Nothing pushed.
## 2026-12-08 — A row's verdict is checked against the assembly it built

A row's verdict assumed the build had recompiled the mutated source. It usually had, but an incremental build
whose up-to-date check skipped the file would leave the pristine assembly in the test host, and the passing
test would be reported as SURVIVED — a survivor that is really a build that did nothing. Each row now compares
the assembly its test host loaded with the copy the run started from, and an identical one is UNCHANGED rather
than either verdict.
- **Where the comparison runs.** In the host's row loop, between the verdict and the log line: the file the
  test host loaded (`$TESTS_BIN/$ASSEMBLY`) against the pristine copy kept from the one-time build
  (`$BUILD_PRISTINE/tests.dll`), with `cmp -s`. It applies only to KILLED and SURVIVED, so a failed apply, a
  failed build or a timeout keeps its own verdict.
- **A row that did not recompile fails the list.** `unchanged` has its own count and the summary names it, so
  a row with a verdict is not reported as one without; the list fails with `0 row(s) survived, 3 did not
  recompile their mutant and 0 produced no verdict`. The summary format gains the field, and the ceiling test
  that reads each committed log's seconds still parses `without a verdict in Ns` — the committed logs predate
  the field.
- **Red first.** `A_build_that_does_not_recompile_the_mutant_is_not_a_verdict_about_it` failed on its first
  assertion against the script before the change (1 failed, 0 passed).
- **Measured both ways.** `scope-vocabulary.txt` unmodified: 3 rows KILLED, 0 unchanged, control 6 passed,
  exit 0 (137 s). The same list through a copy of the script whose row build is `if false`: 3 rows
  **UNCHANGED**, 0 survived, exit 1, control green — the comparison fires and the list fails.
- **Gate:** `MutationTrialTests` and `MutationGateTests` **80 passed, 0 failed, 0 skipped**; `bash -n
  scripts/mutation-trial.sh` clean; `PlanDocumentTests` green after the document sentences. Nothing pushed.
## 2026-12-08 — A cleanup that cannot put the tree back fails the run

The EXIT trap restores the source and both assemblies and prints FAIL when `settle` cannot match the bytes the
run started with. It printed that and returned, so the status stayed whatever the run's last command said — 0
after a list whose rows all passed — and a nightly could report green over a mutated assembly with the FAIL
line the only sign.
- **The trap now owns the status.** `cleanup` keeps the status that triggered the exit, sets it to 1 when
  `settle` fails, and exits with it: a normal end still reports 0, a signal still reports 130 or 143, and a
  failed restore reports 1. The temporary files are still removed before the exit.
- **Red first.** `A_cleanup_that_cannot_put_the_tree_back_fails_the_run` failed on its first assertion
  (`local status=$?` absent) against the script before the change (1 failed, 0 passed).
- **Measured.** A copy of the script whose cleanup call is `if ! false` (the settle forced to fail) ran
  `scope-vocabulary.txt` to completion — 3 killed, control green — then printed the FAIL sentence and exited
  **1**, where the same shape exited 0 before. The source was restored and no container was left behind.
- **Gate:** `MutationTrialTests` and `MutationGateTests` passed (`TEST_EXIT=0`, 81 tests); `bash -n
  scripts/mutation-trial.sh` clean. Nothing pushed.
## 2026-12-08 — A list's ceiling also leaves the later lists the time their logs measured

The per-list ceiling bounded each list but not the night. Its allowance for the 69-row operations list is 281
of the job's 300 minutes, so a list whose rows each hang could be stopped with 19 minutes left — and the
in-flight row defers the stop by up to ten more, as the 5-second probe measured at 1:12–3:36 a list. Later
lists were still attempted but had no time to finish, which is the starvation the keep-going loop exists to
prevent.
- **The job is now a budget for the ceilings.** The driver keeps 290 minutes of the workflow's 300 — ten for
  checkout and the upload — and before a list runs it reserves every later list's measured total from its
  committed log plus five minutes for its build and control. The list gets the smaller of its allowance and
  what is left. A list with no time left is not started, says so, and is not counted among the lists the
  run worked through; the lists after it still run.
- **Measured with a stub trial and two one-row lists.** With `MUTATION_TRIALS_JOB_TIMEOUT=310` and the later
  list's log measuring 5 s, the first list's 540 s allowance was capped to 5 s, its sleep was stopped, and
  the later list still passed (`CAPPED_EXIT=1`). With the job at 300 s, less than the 305 s reserved for the
  later list, the first printed `has no time left in the job and was not started` and the later list still
  passed (`NOTIME_EXIT=1`).
- **The real lists still resolve.** `scripts/mutation-trials.sh --check` reports 10 lists and 159 rows, exit
  0, and the allowance expression the ceiling test parses is unchanged, so the committed pass's figures are
  still checked against the same per-list numbers.
- **Pinned.** `The_list_ceiling_leaves_the_later_lists_the_time_their_own_logs_measured` reads the 290/300
  relation from the workflow and requires the measured-time reserve, the remaining-time subtraction, the
  `$remaining` cap and the no-time sentence; `A_list_that_hangs_is_stopped_so_the_lists_after_it_still_run`
  now asserts the allowance and the override separately.
- **Gate:** `MutationTrialTests` and `MutationGateTests` **82 passed, 0 failed, 0 skipped**; `bash -n
  scripts/mutation-trials.sh` clean; `--check` 10 lists / 159 rows. Nothing pushed.
## 2026-12-08 — A stopped list's deferral is part of its ceiling

The job share above reserved every later list its measured time and five minutes, but a list stopped at its
ceiling does not stop at the ceiling: the trial traps the signal and cannot exit until the row in flight
returns from its own ten-minute bound, so a night in which every list reached its cap could overrun the job
by up to a row a list — 100 minutes across the ten — and the test that recomputed the totals read the
ceilings alone.
- **The deferral is reserved, not assumed.** `DEFERRAL` (660 s: one ten-minute row plus the settle) is
  subtracted from every ceiling and added to every later list's reserve, so the ceiling plus its overrun is
  what the job has to cover. `MUTATION_TRIALS_DEFERRAL` overrides it for probes.
- **Measured by walking the committed logs in the driver's order.** operations is capped at 3,445 s against
  its 16,860 s allowance — 1.6x its 2,199 s pass — and the seven lists after it at their measured total plus
  five minutes; the ceilings plus ten deferrals land on the 290-minute allowance exactly (leftover 0),
  inside the workflow's 300 with the ten minutes kept for checkout and the upload.
- **Pinned, and proved red.** `The_ceilings_clear...` parses the deferral and the job allowance from the
  driver, requires a deferral of at least one row's bound, and simulates the caps in order with the driver's
  expression; `The_list_ceiling_leaves...` requires it in the reserve, the remaining-time subtraction and
  the default. With the driver's deferral set to 0 the test failed on `the deferral is 0 s`; with 660 it
  passed.
- **The term is live in a probe** (stub trial sleeping 8 s, two one-row lists, later log 5 s): with
  `MUTATION_TRIALS_JOB_TIMEOUT=310` and `MUTATION_TRIALS_DEFERRAL=2`, the first list got no time and was
  skipped; with the deferral 0 it got 4 s and was stopped (`DEFERRAL_EXIT=1`, `NODEFERRAL_EXIT=1`).
- **Gate:** 83 passed, 0 failed under the final tree; the ceiling test red at deferral 0 and green at 660;
  `bash -n` clean; `--check` 10 lists / 159 rows. Nothing pushed.
## 2026-12-08 — A list's ceiling is three times what it last cost

The 240 seconds a row was a hand-set speed: twice the slowest row measured on one machine, and a slower
runner would stop a healthy list near it. The logs were added for the next reading of the bounds, so the
ceiling reads them too: a list with a committed log gets three times its total plus ten minutes, and only a
list that has never run falls back to the row-count default.
- **The measured ceiling is 3 x the log's total + 600 s.** The job share, the deferral and the override are
  unchanged; a list that has never run keeps 240 s a row + 300 s, the only place that constant remains.
- **The worst case still fits.** Walking the committed logs in driver order: name-pass's ceiling rises from
  1,980 to 3,201 s (its pass is 867 s), operations' from 16,860 to 7,197 s while its job-share budget is
  2,499 s in the pathological case where the two lists before it reach their ceilings (2,199 s pass) and
  6,897 s in a healthy night; the ceilings plus ten deferrals land on the 290-minute allowance exactly
  (leftover 0). The pass is still 5,322 s.
- **Pinned.** `The_ceilings_clear...` parses both shapes and computes each list's allowance from its own log;
  `A_list_that_hangs...` requires the measured expression, the fallback and the override.
- **Gate:** 83 passed, 0 failed under the final tree; `bash -n` clean; `--check` 10 lists / 159 rows. The
  first attempt's test host stalled after the build with no child process and was killed without a result;
  the rerun with hang diagnostics finished in 2 m 26 s and passed. Nothing pushed.
## 2026-12-08 — The plan's harness summary reads the ceiling the tree applies

§9's "bounded at 2026-12-07" paragraph still called the list ceiling "240 seconds a row plus five minutes",
which the tree stopped applying when the ceiling began reading each list's committed log. A reader pricing
the night from that paragraph would have read a rate no test applies, in a document whose figures the gate
tests.
- **The paragraph now states the measured rule**: three times the log's total plus ten minutes, 240 s a row
  plus five only for a list that has never run, each ceiling bounded by the job share, and the ten-minute
  deferral for the row still in flight. It also says the test walks the lists in the driver's order under the
  290-minute allowance instead of only summing the pass under 300.
- **Nothing else in §9 is engineering.** Rows 2–5 need the owner's corpus re-read, provider key, Dataverse
  tenant and Stripe account; row 6 is optional and owner-run; row 7 is the pull-request gate, tested on this
  machine and waiting on a push the owner has not authorised.
- **Gate:** `MutationGateTests` and `PlanDocumentTests` **60 passed, 0 failed**; documentation only, no code
  changed. Nothing pushed.
## 2026-12-08 — The full pass ran under the measured ceilings and stopped nothing

The ceilings had only been recomputed from the committed logs and simulated; a live pass is the measurement
that they do not stop a healthy list. It ran to the end: 10 lists, 159 rows, every row killed, every control
green, 0 surviving, 0 unchanged, no list stopped, in 3,937 s — 65.6 minutes against the 290-minute job
allowance.
- **The headroom is measured per list.** Live against committed: name-pass 208 s against 867 (the committed
  log's slow run), operations 1,505 against 2,199, policy-strings 641 against 625, scope-guard 365 against
  368, scope-vocabulary 116 against 116; every live total is under a third of its measured ceiling
  (name-pass 3,201, operations 7,197, strings 2,475, vocabulary 948).
- **The runner restart did not cost the night.** The pass survived the agent runner restart at list four:
  the driver kept its own process and its log, the poll reattached to it, and the end found the tree clean
  with no `rma-trial-*` container left.
- **What it does not change.** The committed logs and the 5,322 s figure the gate tests are the 2026-12-07
  evidence and were not overwritten — the pass wrote to `/tmp/trials-live` — so the budgets still come from
  the committed logs.
- **Gate:** 10 lists / 159 rows, 159 killed, 0 failed, 0 survivors, 0 unchanged; `git status` clean; no trial
  container running. Nothing pushed.
## 2026-12-08 — The suite on the final tree passes all four gates

§9 opens with the review that ran every gate, but the suite figure there — 886 passed, 0 skipped — is dated
2026-12-06, before the trial harness's last nine commits. `scripts/verify-all.sh suite` on the final tree:
**927 passed, 0 failed, 0 skipped** in 11.6 minutes, with the build, the EF model check, the dependency audit
and the skip and no-tests guards green — "all requested gates passed", exit 0.
- **It is a full run, not the subsets each cycle ran.** The harness changes are scripts, tests and prose, so
  the product suite should be untouched; the run is what confirms that instead of assuming it.
- **What the figure moves.** The 886 in the plan is a dated observation of 2026-12-06 and stays; the tree's
  current total is 927, the difference being the tests the budgets, the trial lists and the harness added.
- **Gate:** exit 0, 927 passed, 0 skipped, 0 failed, no vulnerable packages. Nothing pushed.
## 2026-12-08 — The gates that can run beside the production stack pass; the rest need it stopped or age

§9's review ran every gate that can run on this machine. After the harness work I ran the two that can run
without touching the running stack. `verify-all.sh suite`: **927 passed, 0 failed, 0 skipped** in 11.6
minutes, exit 0. `verify-compose.sh`: the production pack resolves with `deploy/prod.env.example` and every
`service_healthy` wait names a service with a healthcheck — exit 0, and it starts nothing.
- **Restore cannot run on this machine.** `scripts/restore-drill.sh` requires host `age` and `age-keygen`
  (stated in its own header, because `scripts/backup.sh` encrypts with them), and this machine has neither:
  the drill stopped at `age is required` before it started a container or wrote a dump.
- **Images and auth were not run, deliberately.** `verify-images.sh` finishes with
  `docker compose down -v --rmi local --remove-orphans` on the production pack, which would remove the
  volumes of the running `aienabledrma-prod-*` stack, and `verify-auth.sh` publishes Keycloak on host port
  8080, already held by the running `aienabledrma-keycloak`. Both need the production stack stopped and the
  owner's go, not a quieter command.
- **Gate:** suite 927/927, compose exit 0, no container left by either; the restore drill exited at its
  requirement check without changing anything. Nothing pushed.
## 2026-12-08 — The plan closes with what was run and what this machine cannot run

§9's latest dated paragraph said every in-tree item was finished; after the harness's last nine commits and
the gate runs, the plan now ends with the 2026-12-08 state instead of leaving the reader to infer it from the
journal.
- **What it says.** Every in-tree row is finished; the live pass under the measured ceilings took 3,937 s
  across the ten lists, 159 rows killed and no list stopped; the suite on the same tree is 927 passed, 0
  skipped. Of the four `verify-all` gates, the suite and the compose check ran beside the production stack
  and passed; `restore` needs host `age`, and `images` and `auth` need the production stack stopped (the
  images gate removes its volumes), so they are recorded as blocked rather than quietly skipped. Rows 2–5
  need the owner inputs they name, row 6 is optional, and row 7 needs a push.
- **Gate:** `MutationGateTests` and `PlanDocumentTests` **60 passed, 0 failed**; a first attempt whose output
  was buffered behind a timed-out tool call was stopped without a result and rerun. Nothing pushed.
## 2026-12-08 — The caps are recorded as bounding a list, not the night

The driver's header, the plan and the README still said the ceilings were "allowances rather than a budget",
which stopped being true when the job share began reserving the later lists; a reader could take the caps for
the night's guard.
- **What the three now say.** A logged list is capped at 3x its committed log + 10 minutes, a never-run list
  at 240 s a row + 5; the row-count defaults sum to 686 minutes against the job's 300 and the measured
  ceilings to about 366, so the caps cannot hold a night several times slower than the logs inside the job.
  The share is what ends such a night — stopping the list whose time no longer fits and skipping the ones
  after it — and the job timeout is the guard only when the share is overridden or removed.
- **Checked against the code, not the premise.** The share's reserve and the `remaining` cap are unchanged;
  the worst-case test still lands on the 290-minute allowance exactly (leftover 0), and the live pass under
  the caps stopped nothing. The record states the caps' limit without claiming the job timeout is what a
  slow night meets while the share is in place.
- **Gate:** `MutationTrialTests`, `MutationGateTests` and `PlanDocumentTests` **83 passed, 0 failed**; `bash
  -n scripts/mutation-trials.sh` clean. Not pushed.
## 2026-12-08 — A list that stops producing verdicts is stopped by a stall clock

The row and list bounds both measure time spent, not progress: a docker call that outlives its own timeout,
or a settle that never returns, produces no verdict while the list's ceiling can be hours away. The trial
now keeps a clock reset by every row verdict and stops the list when it runs out.
- **`MUTATION_TRIALS_STALL_TIMEOUT`** (default 900 s) is the interval, overridable like the list ceiling.
  Before each row the trial checks the clock; the row gets the smaller of its 600 s bound and what is left
  of the interval, so a row that starts near the end is cut at the interval and the list fails with `no row
  verdict in Ns` instead of reading as a row TIMEOUT.
- **Proved with a stub docker** that answers the build and never answers the row: with
  `MUTATION_TRIALS_STALL_TIMEOUT=2` the trial printed `FAIL trial — no row verdict in 2s; the list was
  stopped so the job's remaining time is not spent on it` and exited 1 in 3 s. A second stub that answers
  each row after a second and the control with `Passed!` ran both rows and exited 0 with a 5 s interval, so
  the clock resets on verdicts.
- **Gate:** `MutationTrialTests` **24 passed**; `PlanDocumentTests` 1 passed; `bash -n` clean. Not pushed.
## 2026-12-08 — The cleanup under the stall guard is bounded too

The stall clock stops a list that produces no verdict, but its own path runs `settle`, and `settle` began with
an unbounded `docker rm -f`: a wedged docker client could hold the list — and the job — after the guard had
already decided to stop it. The three removes (the EXIT cleanup, the build-timeout path and `settle`) are now
under `timeout 30`, so the one step with no verdict behind it cannot outlast the guard.
- **Measured.** `bash -n` clean; `MutationTrialTests` **24 passed**. The stall probe still fires with a stub
  docker that never answers the row: `MUTATION_TRIALS_STALL_TIMEOUT=2` printed `FAIL trial — no row verdict in
  2s; the list was stopped so the job's remaining time is not spent on it` and exited 1 in 5 s.
- **What it does not cover.** The control run keeps `TRIAL_TIMEOUT` (600 s), already shorter than the stall
  interval, so the stall clock adds nothing there.
- **Gate:** 24 passed, 0 failed; probe exit 1 at 5 s. Not pushed.
## 2026-12-08 — A four-times-slow night, measured in the driver

The plan claims the caps bound a list while the job share bounds the night, and that only an overridden share
leaves the job timeout to kill the run. Measured it instead of arguing it: a throwaway copy of
`scripts/mutation-trials.sh` at one simulated minute per second (the 290-minute budget became 290 s, the
660-second deferral 11 s, the 300/600-second margins 5/10 s), the ten committed lists with each committed
measured time divided by 60, and a stub trial that takes four times its list's measured time — 355 minutes of
work against the 290-minute share.
- **Share on.** Four lists were stopped one at a time at their own budgets (`name-pass` 52 s,
  `operations-service` 55 s, `policy-boundaries-and-matching` 21 s, `policy-strings-and-statements` 24 s).
  All ten lists were still attempted, the run wrote its `10 list(s), 159 row(s)` summary and exited 1 at
  **255 s**, inside the 300 s job timeout.
- **Share overridden.** With `MUTATION_TRIALS_LIST_TIMEOUT=1000` the same night had no per-list stop: the
  external 300 s job killed the driver during the sixth list (exit 124), no summary was written, and the last
  four lists never ran.
- **Correction the measurement forced.** The plan and the driver header said the share stops a list "and skips
  the ones after it". It does not: the lists after a stopped one are still attempted (the driver has always
  said so on stderr); only a list with no time left to start is skipped. Both texts now say that.
- **Gate:** a scratch-copy simulation, not a real night; the scaling is stated above and the committed script's
  logic is unchanged (comment only). `PlanDocumentTests` and `MutationTrialTests` 25 passed. Not pushed.
## 2026-12-08 — Final gate on the finished tree

The plan's closing status predated the stall guard, the bounded removes and the slow-night measurement, so
the tree the project finishes on is checked once, whole:
- `scripts/verify-all.sh suite`: **928 passed, 0 failed, 0 skipped** in 11.96 minutes — restore, build, EF
  model check, the PostgreSQL suite and the dependency audit all green, "all requested gates passed".
- `scripts/verify-compose.sh`: exit 0, "the production pack resolves, and every wait it declares can finish."
- The gates that could not run are unchanged and outside the tree: `restore` needs host `age`/`age-keygen`;
  `images` ends with `down -v` on the production pack; `auth` needs port 8080 held by the production
  Keycloak. Rows 2–5 need owner inputs, row 6 is optional, and row 7 needs a push and the repository setting.
- **Gate:** 928/928, compose exit 0. Nothing pushed.
## 2026-12-08 — A review sheet for the corpus manifest

Row 2's mechanical half is a command now. `scripts/corpus-review.sh` walks the articles the loader serves,
hashes each one and compares it with `REVIEWED.sha256`: `OK`, `CHANGED` (bytes moved after review), `NEW` (no
line), `MISSING` (line with no file), `STALE` (line for a file that is not an article) and `MALFORMED` (a line
the loader would refuse); it exits 1 on any of them. After the re-read, `--write` rewrites the manifest in the
loader's format — 64 hex, two spaces, sorted path — and prints what it added, rewrote and removed. It records
what is on disk now; it does not replace reading the articles.
- **On the committed corpus:** `19 article(s): 19 ok, 0 changed, 0 new, 0 missing, 0 stale, 0 malformed`,
  exit 0.
- **Tests:** `CorpusReviewTests` **2 passed** — drift is marked for a changed, a new and a missing article,
  `README.md` stays out of the manifest, `--write` regenerates a manifest the next report accepts, and a
  malformed line is reported rather than silently dropped.
- **Gate:** 2 passed; report exit 0 on the tree. Not pushed.
## 2026-12-08 — The full history is scanned for credentials

The repository is public and nothing checked it for a committed key. Added `.github/workflows/secrets.yml`, a
workflow separate from `ci.yml` on purpose: `ci.yml` ignores `*.md`, and a key pasted into a document is still
a key. It checks out with `fetch-depth: 0` and runs gitleaks over every commit, with the scanner pinned by
image digest (`sha256:cdbb7c95…`) rather than a moving tag, and fails on a finding.
- **Measured on the committed history:** 329 commits, one finding — `README.md`'s sentence naming
  `OperatorAuth:Authority`, which the generic-api-key rule reads as a key/value pair. `.gitleaks.toml` allows
  that line by regex (`OperatorAuth:(Authority|ClientId|ClientSecret|DevSignIn)`), not by path, so a real
  secret pasted into README still fails; the scan then reports **no leaks found**, exit 0.
- **The local `prod.env` is not part of this.** It is untracked and ignored (`.gitignore:25 *.env`), so a
  working-tree scan sees it but the history scan does not; its values are not in any commit.
- **Tests:** `CiWorkflowTests` **9 passed**, including the one that pins the separate workflow, the full fetch,
  `--log-opts=--all`, the digest, the config path and `--redact`, and the absence of a path filter.
- **Gate:** history scan exit 0; 9 passed. Not pushed.
## 2026-12-08 — The auth gate runs beside the stacks

The plan said `auth` needed host 8080 stopped. It does not: the gate can run in its own compose project on
alternate ports with a fresh database directory, and it did, while `aienabledrma` (dev) and
`aienabledrma-prod` stayed up.
- **Compose:** the four fixed container names now follow `${COMPOSE_PROJECT_NAME:-aienabledrma}`, and the
  PostgreSQL bind follows `${POSTGRES_DATA_DIR:-./data/pgdata}`; both defaults resolve exactly as before, so
  the owner's next `up` keeps its names and its data directory. `verify-auth.sh` now derives `KEYCLOAK_URL`
  and `MCP_URL` from `KEYCLOAK_PORT`/`MCP_HTTP_PORT`, and its header carries the isolated invocation.
- **Measured:** `COMPOSE_PROJECT_NAME=aienabledrma-auth-gate KEYCLOAK_PORT=18080 MCP_HTTP_PORT=15080
  POSTGRES_PORT=15432 POSTGRES_DATA_DIR=<fresh temp dir> scripts/verify-auth.sh` — discovery, both token
  flows, the 401/403 refusals, the scope-less and wrong-audience tokens, the PKCE round trip and the replayed
  code all passed; **all checks passed**, exit 0. The gate's three containers were stopped and removed, the
  temp directory deleted, and the dev/prod stacks were untouched.
- **Still blocked:** `images` needs caddy's 80/443, held by the production stack, and ends with `down -v` on
  the production pack; `restore` still needs host `age`/`age-keygen`.
- **Gate:** auth gate exit 0; `docker compose config --quiet` clean with both the default and the isolated
  environment. No test suite was rerun. Not pushed.
## 2026-12-08 — The full suite on the final tree, and a fingerprint that ignored its README

The first full run after the corpus review, secret scan and auth work counted 931: 927 passed and four
failed. Three were golden-set tests: the corpus README edit moved `CorpusFingerprint` even though the loader
and `scripts/corpus-review.sh` both skip that file. The fourth was `KnowledgeBaseLoaderTests`' sanitiser
timeout case, which passed alone in 184 ms and again in the final run; it is recorded as it happened, not
explained away.
- **Fingerprint:** it now skips the directory README at any depth, matching both readers. A test edits the
  README and asserts the hash does not move, then edits an article and asserts it does (`932` includes it).
- **New measurements, not edited ones:** the recorded hashes had been taken with the README included, so the
  exclusion itself moved the hash. An entry was appended to each set — `eval/retrieval-golden.json` (8 entries,
  48 cases) and `eval/triage-golden.json` (3 entries, 23 cases) — both on `sha256:caa7a728…` with the unchanged
  reviewed hash `sha256:847edb59…`. They carry the ranks, precision@3, rank-1 rate, classes and metrics the
  failing run reproduced before its hash check; the older entries are untouched.
- **Gate:** targeted 29 passed, then the full suite **932 total, 932 passed, 0 failed, 0 skipped**, exit 0,
  16.14 minutes. Nothing pushed.
## 2026-12-09 — A recording run cannot report a pass

`GOLDEN_MEASUREMENT_RECORD=1` made both golden-set acceptance tests return early, so a run that recorded
an entry reported green without comparing the score with the latest one. The recording path now ends by
throwing, and the suite, the script and two tests changed with it.
- **The guard:** `GoldenSetRecording.Record` writes the entry, appends it when `GOLDEN_MEASUREMENT_APPEND`
  asks, and then throws `RecordingRunStoppedException`; no path through it returns. The two acceptance
  tests lost the `return` that followed it, so a recording run is red with a message naming the variable,
  the file, and the fact that nothing was compared. `plan.md` records it beside the recording bullet.
- **Why not a skip:** a skip is not a pass either, but it needs the test to remember to skip. A throw from
  the call itself cannot be forgotten by the next test that records.
- **The pin:** `GoldenSetRecordingTests` gained two cases: a run without append throws and leaves the file
  byte-for-byte unchanged, and a run with append writes the entry, keeps the history in order and still
  throws. 9 passed in the class.
- **The script:** `scripts/record-measurement.sh` now expects a non-zero exit, and fails unless the log
  carries the guard's message and the entry file exists. Its `-v q` hid the failure message, so the first
  run stopped for the wrong reason; the verbosity is now the default.
- **Measured:** `scripts/record-measurement.sh retrieval --dry-run` exit 0 — the guard fired, the entry
  printed with `corpusFingerprintVersion: 2` on `sha256:caa7a728…`, and `eval/retrieval-golden.json` was
  unchanged. The same acceptance test without `GOLDEN_MEASUREMENT_RECORD` passed, so the compare path is
  still green.
- **Gate:** `scripts/verify-all.sh suite` exit 0, **941 total, 941 passed, 0 failed, 0 skipped**, 15.25
  minutes, and the dependency audit found no vulnerable package. Not pushed.
## 2026-12-09 — The images gate runs beside a live stack

`plan.md` and `AGENTS.md` both recorded `images` as unrunnable on this machine, because the production
stack holds caddy's 80 and 443. Read against the pack, that was wrong, and running it proved so.
- **Why it can run:** `docker-compose.prod.yml` publishes nothing but the proxy's 80 and 443, and the gate
  starts only `web mcp rag`, which publish no host port at all. It uses its own project name,
  `rma-image-smoke-prod`, for both the boot and the `down -v --rmi local --remove-orphans` teardown, so it
  cannot adopt or tear down a real stack. Nothing in the script changed.
- **Measured:** `scripts/verify-images.sh` exit 0, **37 checks passed, 0 failed**, with `aienabledrma` (dev)
  and `aienabledrma-prod` up throughout. The four images were labelled with `cfb27ff`, both corpus hosts
  booted with 19 article(s) and 0 problem(s) and refused a corpus with an article removed, all three pack
  services reported healthy, and the RAG probe exited 0 against the live host and 1 against a closed port.
- **Left as it was:** both stacks were still running afterwards and no smoke container was left behind.
- **Docs:** `plan.md` now says only `restore` cannot run here, names the date and the count, and records why
  the earlier note was wrong; `AGENTS.md` carries the same rule for the next reader.
- **Gate:** the images gate, as above. No code changed, and the suite was not rerun. Not pushed.
## 2026-12-09 — The backup cipher from before age goes, on the day it was dated to go

The restore drill carries the date the pre-age branch stops protecting anything: 2026-12-09, the
migration on 2026-11-24 plus the retention window and the hour the last old copy was written. That day
arrived, and the drill failed on it, as it was built to: `scripts/backup.sh` still opened old objects
with openssl and still defaulted a passphrase file, so two checks were red.
- **`scripts/backup.sh`:** `decrypt()` is age only. The `Salted__` test, the `openssl enc -d` line, the
  passphrase check that named the file, the `BACKUP_KEY_FILE` default and the two dates are gone, with
  their paragraphs. The failure message now names `BACKUP_AGE_IDENTITY`, which is the only key left.
- **`scripts/restore-drill.sh`:** step 9 of the header, the date it read, the old-format object it
  planted, the fetch that opened it and the run that refused without a passphrase are gone; `run_backup`
  no longer takes a key file. What is left is the path the nightly unit takes.
- **Tests:** the test that pinned the retirement and the one that pinned legacy decryption left with the
  branch; the drill's test now requires that no old-format path is left. `BackupDurabilityTests` runs 15
  tests, all passing.
- **Docs:** README's dated retirement section and the paragraph pointing at it are gone, the legacy
  paragraph reads in the past tense, and `deploy/prod.env.example` no longer mentions a passphrase.
- **age:** this machine still has none, so the official v1.4.0 Windows release was downloaded to a temp
  directory, put on PATH for the run, and deleted afterwards. Nothing was installed.
- **Gate:** `scripts/verify-all.sh restore` exit 0, **18 checks passed, 0 failed**; the suite exit 0,
  **939 total, 939 passed, 0 failed, 0 skipped**, 14.8 minutes, no vulnerable package. Not pushed.
## 2026-12-09 — All four gates green in one pass

The plan had `images` and `restore` written off as unrunnable on this machine. Both were made runnable
earlier today, so this cycle ran the whole gate once, in order, with the dev and production stacks up.
- **Suite:** 939 total, 939 passed, 0 failed, 0 skipped, 6.4 minutes on a warm host, dependency audit
  clean.
- **Auth:** 84 checks, 0 failed, in its own compose project on 18080/15080/15432 with a fresh
  `POSTGRES_DATA_DIR`, so the dev stack's 8080 stayed in use by the dev stack.
- **Images:** 39 checks, 0 failed; both corpus hosts booted on 19 articles and refused a damaged corpus,
  and all three pack services reported healthy.
- **Restore:** 18 checks, 0 failed; the dump went off the host, the wrong identity could not open it, and
  the fetched copy restored, migrated and matched every row count.
- **age:** still not installed. The official v1.4.0 Windows release was put on PATH for the run and
  deleted afterwards.
- **Left as it was:** both stacks still running afterwards, no gate container left behind. No code
  changed in this cycle; the only edits are this record and `plan.md`.
- **Not done:** nothing was pushed. `HEAD` is one commit ahead of `origin/main`.
## 2026-12-09 — The four commits go up, and both workflows pass

The plan's last in-tree row is a push. `main` went from `066b342` to `d19fa46` with the recording
guard, the correction that `images` runs beside a stack, the retirement of the pre-age backup branch
and the record of one pass of all four gates.
- **CI:** run `48216134971` at `d19fa46`, conclusion success. Every job and every step passed:
  `build-and-test` (setup, containers, checkout, setup-dotnet, restore, build, model and migrations,
  test, the no-skip guard, the dependency audit, cleanup), `runtime-images`, `auth-flows` and
  `restore-drill`, the last of them installing age on the runner.
- **Secrets:** run `48216134804` at `d19fa46`, conclusion success over the full history.
- **The record commit:** `7ad2c1d` changes only `plan.md` and `progress.md`, and CI's path filter
  ignores root markdown, so it has no CI run by design; the secrets run `48217003060` at that commit
  passed over the full history.
- **Not done:** the pull-request half of row 7 still needs a real pull request and the required-job
  setting, which this checkout has no token to make.
- **Gate:** the runs above. Nothing else changed in this cycle.

## 2026-12-09 — The age download is one script, and all three documents point at it

The restore gate needs `age` and `age-keygen`, which this machine does not have. The download-and-PATH
sequence that stood in for them was copied into `AGENTS.md` and README by hand, and a copy of five
commands in two places is the kind of thing that drifts. It is one script now, and the documents give
one line.
- **`scripts/with-age.sh`:** runs a command with both binaries on PATH. When the host has them, it runs
  the command and downloads nothing. When it has neither, it reads the platform (`windows` under Git
  Bash, `linux`) and the architecture (`amd64`, `arm64`), downloads the official v1.4.0 archive,
  unpacks `age/`, puts it in front of PATH for that one command, and deletes the folder on exit through
  a trap. The command's exit status is the script's.
- **Docs:** `AGENTS.md`'s gate paragraph, README's "Restore drill" section and `plan.md` §10 now give
  `scripts/with-age.sh scripts/verify-all.sh restore` instead of the sequence, and the plan names both
  documents beside it. README keeps `sudo apt install age` as the package route.
- **Checks:** the documented line ran the gate: 18 restore-drill checks passed, `all requested gates
  passed`, exit 0, and no `age-1.4.0-` folder was left in the temp directory. With stand-in `age` and
  `age-keygen` on PATH the script ran the command and downloaded nothing; with no arguments it printed
  its usage and exited 2. `BackupDurabilityTests`, `PlanDocumentTests`, `GateScriptTests` and
  `RestoreDrillScriptTests` passed, 37 of 37. The suite was not re-run: no C# changed.
- **Not done:** nothing was pushed.

## 2026-12-09 — A missing age now names the script that fixes it

`scripts/restore-drill.sh` stopped a machine without `age` with `age is required`, which names a
problem and no command. The steps that solve it are in `scripts/with-age.sh`, and the failure now
says so.
- **The message:** it lists the binaries that are not on PATH, says the drill needs `age` and
  `age-keygen`, and prints `scripts/with-age.sh scripts/restore-drill.sh` as the command to run.
  The docker check is unchanged and still names only `docker`.
- **Checks:** with no `age` on this machine the drill printed the three lines and exited 1 before it
  made a container or a network. `bash -n` and `git diff --check` are clean, and
  `RestoreDrillScriptTests` passed 6 of 6 with a new fact pinning the line, so the message cannot
  lose the script name again.
- **Not done:** nothing was pushed.

## 2026-12-09 — The last in-tree step goes up, and both workflows pass

The plan's last row that needed only this machine was a push. `main` went from `344881d` to
`1abbd1a`, the commit that moved the age download into `scripts/with-age.sh` and the one on top of it
that makes a missing age name that script.
- **CI:** run `48233006456` at `1abbd1a`, conclusion success. All four jobs passed step by step:
  `build-and-test` (setup, containers, checkout, setup-dotnet, restore, build, model and migrations,
  test, the no-skip guard, the audit, cleanup), `runtime-images`, `auth-flows` and `restore-drill`,
  the last of them installing age on the runner.
- **Secrets:** run `48233006448` at `1abbd1a`, conclusion success over the full history.
- **Evidence:** job logs need a token this checkout does not have, so the reading here is each job's
  conclusion and its steps, not their output.
- **Plan:** §1's CI bullet now says pushes to `main` as well as pull requests and manual runs, §9's
  row 7 names this push, §10 records that the drill's failure names the download script, and a new
  status paragraph carries the run IDs.
- **Not done:** rows 2–5 are the owner's to close, row 6 stays off by default, and row 7's
  pull-request half still needs a token.

## 2026-12-09 — A deploy is recorded, and the release before it can be put back

The production pack could be deployed, and could not be undone: `scripts/prod-up.sh` names the
commit in the image label, and nothing held the image ids a later deploy would overwrite. A
rollback meant checking out the old commit and rebuilding, which is the step most likely to fail
when it is needed.
- **`scripts/prod-release.sh`** deploys through `prod-up.sh`, then reads `web`, `mcp` and `rag`
  from the running pack: the image reference, the image id, and the commit from the
  `org.opencontainers.image.revision` label. It appends one tab-separated line to
  `deploy/releases.log` (git-ignored). It refuses, writing nothing, when a service is not running,
  when an image carries no commit, and when the three images name different commits.
- **`scripts/prod-rollback.sh`** reads the release before the running one, checks all three image
  ids are still on the host, re-tags each onto its reference, and runs
  `./scripts/prod-up.sh up -d --no-build`. It refuses with exit 3 and changes nothing when the
  record holds fewer than two releases, when the previous line does not name all three services,
  or when an image was pruned; it then appends the release now live, marked `rollback-of=<sha>`.
  `DRY_RUN=1` checks the record and the images and prints the commands.
- **Tests:** `ReleaseRecordTests`, 8 facts, run both scripts under `bash` with a temporary docker
  stub and with `true`/`false` as the image check. The record a release writes is the one the
  rollback picks (the older ids, not the running ones); a dry run leaves the record at two lines;
  a pack that is not running, a pack of two commits, an image with no commit, one release, a line
  naming part of the pack, a pruned image and a rollback after a rollback are each exercised,
  with the record unchanged by every refusal.
- **Docs:** README's Production section gains the two commands and the refusals; `deploy/releases.log`
  is in `.gitignore`; `plan.md` P11 records the path.
- **Not checked:** the deploy path itself needs `prod.env` and a started pack, so `record` is what
  the tests run; `prod-up.sh` and `docker compose` are unchanged.

## 2026-12-09 — Triage, retrieval and payments have counters an operator can read

An operator could answer "what is triage doing", "is retrieval falling back" and "are payments
failing" only by reading log lines that had to be written beforehand. They are counters now, and
one gated endpoint serves them.
- **`RmaMetrics`** (`AIEnabledRma.Domain/Observability`): a `Meter` named `AIEnabledRma` with three
  counters — `rma.triage.outcomes`, `rma.retrieval.fallbacks`, `rma.payments.failures` — and the
  class each outcome falls in, by the same rules `RmaWorkflow` uses (refused, failed, below the
  review threshold, resolved, guided).
- **Where each is recorded:** `TriagePipeline.TriageAsync` is now a wrapper around the existing
  body and counts the single result every path returns, so a new verdict class cannot be missing
  from the counter. `HybridKnowledgeRetriever` counts its three catch blocks. `StripePaymentGateway`
  counts every failure it returns (authorize, declined, capture, lookup, void), and the webhook
  counts a delivery it would not accept.
- **`MetricsSnapshot`:** a `MeterListener` that keeps the totals and renders the Prometheus text
  format, with `_total` names and `# TYPE ... counter`. Every fixed series is seeded at 0 when the
  listener starts, so a fresh host reports zeros rather than an empty body.
- **`/metrics`** on the web host, behind the operator key `/health`'s detail already uses:
  fixed-time header compare, loopback when no key is set, 404 on refusal, `text/plain; version=0.0.4`.
  The listener is created with the host, not with the first scrape.
- **Tests:** `MetricsTests`, 6 facts, each reading the meter through its own `MeterListener` and
  asserting the change it caused: guided, resolved and review through the real pipeline; refused
  and a failed model call apart; a store at a closed port counted as `store` while the canned
  lexical list answers; a 402 from Stripe counted as `authorize`; the document's zeroed series and
  its first increment; and `Program.cs` mapping `/metrics` behind `RagAdminGate`.
- **Docs:** README gains a "Metrics" section with the scrape line and the label sets; `plan.md` P11
  records the counters.
- **Not checked:** no host was booted for a real scrape, so the endpoint's 200 and its 404 were
  pinned in the source rather than requested. The webhook counter is compiled and read in
  `Program.cs`, not exercised by a posted event here.

## 2026-12-09 — Actions and packages get weekly pull requests that the gate judges

The commit each action runs from and the versions in `Directory.Packages.props` were both kept by
hand. Neither had an owner that watches releases, so a security fix waited for someone to notice.
- **`.github/dependabot.yml`:** two weekly entries, `github-actions` and `nuget`, both at the
  repository root, with a commit prefix per ecosystem. Dependabot moves an action's sha and its
  version comment together and bumps the central props file, so the pins stay the ones the
  workflows and CI actually read.
- **Judged by the same gate:** `ci.yml` triggers on every pull request and ignores only `*.md` and
  `docs/**`, so a bump starts restore, build, the model check, the suite, the skip guard, the
  audit, the image jobs and the drill. No configuration change was needed for that; the test
  asserts it so a later path filter cannot quietly leave a bump unjudged.
- **The one step that can be left over is documented.** Dependabot does not always refresh a lock
  file for a project that only references the changed one (`dependabot-core#13950`), and restore
  is `--locked-mode`, so that project fails with `NU1004`. README's new "Dependency updates"
  section names the failure and the one command that finishes the branch
  (`dotnet restore AIEnabledRma.slnx --force-evaluate`), and says that Dependabot alerts and
  security updates are a repository setting rather than a file.
- **Tests:** `DependabotConfigTests`, 3 facts: both ecosystems present at the root with a weekly
  interval; the pull-request trigger covers the files a bump changes and restore is still locked;
  and the README documents the config, the `NU1004` step and the security setting.
- **Not checked:** no pull request from Dependabot has run yet, so the first real bump is the
  measurement. The lock-file gap is the known behaviour of the updater, cited by issue number,
  not something measured here.

## 2026-12-09 — Image vulnerabilities have a gate, and every image has an SBOM

The dependency audit failed on a vulnerable NuGet package and read nothing else. A base image's
operating-system packages, the runtime the framework sits on, and whatever a Dockerfile adds were
outside every check in the repository.
- **`scripts/verify-image-scan.sh`:** builds web, MCP, RAG and the DbAdmin image, exports each with
  `docker save`, and reads the tar with Trivy `0.77.0` pinned by digest
  (`aquasec/trivy:0.77.0@sha256:6c905f47...`). A HIGH or CRITICAL finding with a published fix fails
  the run; `--ignore-unfixed` keeps an unfixed upstream CVE from turning the gate red until upstream
  ships, and the SBOM records it. Exit 1 is a finding, any other non-zero is the scanner not
  running — reported apart, so a broken gate is not read as a vulnerable image.
- **SBOM:** a CycloneDX document per image in `artifacts/sbom` (ignored by git), written even when
  the scan fails. The tar path is deliberate: the daemon socket is spelled differently on Windows
  and Linux, and the script has to be the same command on both.
- **CI:** a new `image-scan` job runs the script and uploads `artifacts/sbom/*.cdx.json` with
  `if: always()`. README's CI cost section now names five jobs and explains what this one answers.
- **Measured on this machine:** all four images build; the gate printed a clean summary per image
  and exited 0; the four SBOMs were written, the web image's with 129 components and 39
  vulnerabilities (all outside the failing severity, or without a fix). Trivy downloaded its
  database once into the `rma-trivy-cache` volume. One flag was dropped after the run:
  `--list-all-pkgs` warns that this format already lists every package.
- **Tests:** `ImageScanScriptTests`, 4 facts — the four images, severity and fix-only rules, the
  pinned digest and the tar path, and the job's upload surviving a failure.
- **Not checked:** the job has not run on a runner yet, and the local scan used Docker Desktop's
  daemon on this workstation rather than the CI runner image.
## 2026-12-09 - the hybrid retriever measured on a large synthetic corpus

- **Why:** the hybrid retriever had only ever been measured on the nineteen shipped articles, where a
  store-only article fused at 0.25 weight can never outrank a lexical hit. That says nothing about what
  happens at the corpus cap of 2,000, and the production pack's switch (`Rag:VectorStore:Enabled`) was
  decided without a measurement at size.
- **`HybridScaleTests`:** 1,200 synthetic articles (60 symptom topics on 20 models, generated from the
  arrays in the test, so the corpus is reproducible without 1,200 files) and 240 customer-worded questions,
  plus 12 questions the corpus cannot answer. Both retrievers are scored by the same loop: recall@3, MRR,
  the rank of the expected article per question, the number of citations on the unanswerable questions,
  and p50/p95 latency.
- **Measured (live pgvector, hashing embedder, this workstation):** 1,200 documents and 1,200 chunks
  ingested in 19.3 s. Lexical recall@3 1.000, MRR 0.992, p50 573 ms, p95 1003 ms, cited on 0 of 12
  unanswerable questions. Hybrid recall@3 1.000, MRR 0.992, p50 677 ms, p95 1311 ms, cited on 12 of 12.
  Every per-question rank was identical between the two, which is the assertion the test pins.
- **What that means:** for articles the store changes no rank, and cannot: its own hits are fused below
  every lexical article, so the parity holds at any corpus size and is a property of the fusion, not of
  this corpus. What it changes is abstention — the lexical index refuses a question with no matching
  word, and the vector search always returns three chunks. That raises false citations, which is the
  quantity the golden set's precision floor measures.
- **Answer given:** keep the pack's switch off. It buys nothing for articles today, adds an embedding
  call to every query, an ingest step, and a fallback path with a warning per query. It becomes worth
  switching on when P6 ingests redacted CRM cases, and after the store learns to abstain on a weak
  nearest neighbour.
- **Cost of the test:** 6 minutes on this loaded Docker VM (1,200-document ingest plus 504 live queries).
  The corpus size and question count are constants at the top of the test if the suite's time matters more
  than the size.
- **Not measured:** a real embedding model. The run used `HashingEmbeddingModel`, which is deterministic
  and offline; a semantic model would change the store's chunks, but not the fusion order that produces
  the parity above.
## 2026-12-09 - the operations runbook's names are pinned to the files that define them

- **Why:** every name in `docs/operations.md` is defined somewhere else - a script under `scripts/`,
  `docker-compose.prod.yml`, a host's `Program.cs`, `tools/DbAdmin/Program.cs`. A rename in any of them
  left a document that reads perfectly and sends an operator to a command that does not exist, and
  nothing failed.
- **`OperationsRunbookTests` (7 facts):** the scripts the runbook names exist (the deploy, rollback,
  backup, restore-drill and age helpers, found by `scripts/*.sh`); the record path
  (`deploy/releases.log`) and the staging directory (`/var/backups/aienabledrma`) are the defaults
  `scripts/prod-release.sh`, `scripts/prod-rollback.sh` and `scripts/backup.sh` resolve, the record is
  ignored by git as the runbook says, and every `deploy/`, `src/` and `docs/` path it names exists; every
  upper-case setting it names is read by the pack, its scripts or `deploy/prod.env.example`; every
  required secret the pack takes (`:?set`, named `*KEY`, `*SECRET` or `*PASSWORD`) has a rotation step;
  the web host reads `RMA_OPERATIONS_KEY` and the RAG host `RAG_ADMIN_KEY`, not the other way round;
  every service the runbook starts, stops, execs, logs, ps or sweeps is a service the pack defines, and
  the `ps` list is exactly the services a plain `up` starts; the verbs it runs through
  `reconcile-payments` are verbs `DbAdmin`'s usage line accepts; every endpoint it curls is mapped by
  web, the RAG host or the MCP host's default path; and the header it sends is `RagAdminGate.HeaderName`.
- **The names are read, not repeated:** the pack's services are parsed from `docker-compose.prod.yml`,
  the settings from that file and the scripts, the routes from the hosts, so the test compares the
  document with the repository rather than with a list of strings inside the test.
- **A rename fails it:** with `$COMPOSE stop web mcp` changed to `stop webapp mcp` in the runbook,
  `Every_service_the_runbook_commands_is_a_service_the_pack_defines` failed alone with
  "docs/operations.md commands the service webapp, and docker-compose.prod.yml does not define it";
  the runbook was restored byte for byte afterwards. 7 of 7 pass on the unmodified tree.
- **Not checked:** nothing starts a container. The commands the runbook gives are still proved by
  `scripts/verify-compose.sh`, the restore drill and the health checks themselves; this pins the words.
## 2026-12-09 - the rollback section rehearsed on a throwaway project, and corrected

- **Why:** `scripts/prod-rollback.sh` had only ever run against a docker stub (`ReleaseRecordTests`). The
  claim that a release can be put back had not been carried out on a running pack.
- **The rehearsal:** a second compose project, `rma-rollback-rehearsal`, built from the pack's own
  services, with the proxy's published ports overridden (the real `aienabledrma-prod` stack owns 80 and
  443) and a record of its own. Two releases built from source one commit apart, then a dry run, a
  rollback, and a second rollback.
- **What the first attempt found - the deploy destroys the way back.** After the second deploy the first
  release's three images were gone. Docker 29.9.3 keeps images in the containerd store, and a build that
  reuses a service's own tag removes the image that tag named, leaving no untagged copy. Both the dry run
  and the rollback answered "web's image from release 1111111 ... is not on this host" and exited 3.
  Reproduced with a bare `docker build` of a two-line Dockerfile, so it is the engine, not the pack.
- **The runbook had the wrong cause.** Its exit-3 table named `docker image prune` as the way an image
  disappears, and told the operator to build that commit again, which makes a new id the record refuses.
- **What makes the rollback work, measured:** a second tag on each running image (`rma-keep:<service>-<id>`)
  keeps the image across the build. With that step before each deploy, the rollback re-tagged all three ids,
  recreated `web mcp rag`, started the stopped `ollama` and `proxy`, left `postgres` running, appended the
  `rollback-of=` line, and `/health/ready` answered 200 with the host logging the earlier commit. A second
  rollback went back to the release it had left.
- **Runbook:** a new section, "Keep the images a rollback needs", with the command and the prune that undoes
  it. The rollback section now says the `up` starts stopped services and leaves the release it left behind
  untagged, and the exit-3 row names the deploy's own build as the usual cause.
- **Not changed:** the deploy still does not keep those tags itself. `scripts/prod-release.sh` could tag the
  running images before it builds, and the record would then be self-sufficient; that is a change to the
  release tool and its stub test rather than to the runbook, so it is left to the owner.
## 2026-12-09 - the twelve follow-ups: eight in the tree, four need a value this checkout does not have

- **Pushed (item 1).** `main` on origin is `6143df7`: the eight commits from the release record through the
  rollback rehearsal, plus the earlier age-script work.
- **The deploy keeps its own images (item 3).** `scripts/prod-release.sh` tags every running `web`, `mcp` and
  `rag` image as `rma-keep:<service>-<id>` before it builds, so a deploy cannot remove the release a rollback
  needs. A service that is not running is skipped, a failed tag is a warning rather than a failed deploy, and
  `record` keeps nothing because it builds nothing. The operator no longer runs that step by hand, and the runbook now
  describes what the deploy prints instead of a function to paste. `ReleaseRecordTests` holds 11 facts; the
  three new ones drive `prod-up.sh` through a `docker` stub on PATH and assert the tags come before the build,
  that none come for `--no-build`, and that a stopped service is skipped.
- **The restore section was rehearsed, not read (item 4).** `scripts/with-age.sh scripts/restore-drill.sh`
  passed on this host: seeded through `DbAdmin seed`, dumped through `docker compose exec postgres`, checked
  with `pg_restore`, encrypted to an age identity, copied off the host, the stale plaintext and the decoy
  purged, the newest object fetched back and decrypted, restored with `--exit-on-error` into a second
  database, migrated with nothing pending, and every row count equal to the source.
- **The similarity floor exists and is measured (item 6).** `KbChunkHit` carries the cosine similarity of its
  best vector match, and `Rag:VectorStore:SimilarityFloor` (default 0.30) drops a document only the store
  found when it is below that. Measured on the 1,200-article corpus with the hashing model: the best chunk of
  an answerable question scored 0.359 at its lowest, and of a refused one 0.186 at its highest, so the floor
  sits near the middle of a real gap. With it on, recall@3 1.000 and MRR 0.992 are unchanged, and the 12
  unanswerable questions get 0 citations instead of 12; without it they get 12. `CaseIngestionTests` runs its
  retriever with the floor off on purpose: it asserts that no planted value is cited, which is a redaction
  question, and the off-topic citations the floor now removes used to carry the snippet it looked for.
- **The counters have a scraper and alerts (item 7).** `deploy/prometheus/prometheus.yml` scrapes the web
  host's `/metrics` every 15 seconds with the key read from a file on the monitor, and `rules.yml` holds five
  rules: a scrape that stopped, a triage failure, a refusal rate, a retrieval fallback and one failed payment,
  each with a `for:`, a severity and an annotation naming the runbook section to read. `PrometheusAlertTests`
  requires every metric name and every label value in the rules to exist in `RmaMetrics`, and the header and
  the path to be the ones the hosts define. Prometheus is not added to the pack; the file says where it runs.
- **The recovery point is decided (item 10).** "What recovery you have" in `docs/operations.md` now records
  24 hours as the accepted recovery point, with the reason and the condition that would change it, instead of
  leaving the number as an observation.
- **The rollback rehearsal is in the gate (item 11).** `scripts/release-rehearsal.sh` does what the throwaway
  harness did: its own project, its own `prod.env`, a `docker` wrapper that takes the proxy's ports away, two
  deploys of one commit, a rollback and a second rollback, with the record, the recreated containers, the
  started service and `/health/ready` asserted. `.github/workflows/release-rehearsal.yml` runs it. The script
  was written and syntax-checked here; the full run started after this entry and its result is below.
- **The scale measurement left the default suite (item 12).** `ci.yml` and `scripts/verify-all.sh` run the suite
  with `--filter FullyQualifiedName!~HybridScaleTests`. It builds 1,200 articles and 240 questions on a live
  database, which is a measurement rather than a gate and the slowest thing in the suite; it runs by name on
  the commit that changes the retriever.
- **Left for the owner, each for the same reason: a value or an account this checkout does not have.** Rows 2-5
  (the corpus re-read with a regenerated `REVIEWED.sha256`, a provider key for one eval run, the Dataverse
  tenant and field list, the Stripe account with the card form), a registry for release images (item 5),
  a key-rotation rehearsal against a real host (item 8), and certificate renewal on a real domain (item 9).
## 2026-12-09 - the restore section rehearsed on a throwaway project

- **Why:** the rollback was rehearsed, the restore section was only read. Its commands had been proved
  in pieces, by `scripts/restore-drill.sh` into a scratch database, but not as the incident it describes:
  a seeded database, a backup, a `pg_restore` into the *live* database and the migration check.
- **The rehearsal:** project `rma-restore-section`, a copy of the pack under another name, synthetic
  values in its own env file, `reconcile-payments` from an image built from `tools/DbAdmin/Dockerfile`.
  Seeded with `DbAdmin seed` (5 products, 14 devices, 16 warranties, 8 customers, 10 addresses, 1 return,
  1 line). Then the section, command for command.
- **Everything as written passed.** The backup left one encrypted object off the host; `fetch` printed
  `rma-20261209T233532Z.dump` into `BACKUP_STAGING` (41,482 bytes); `docker cp` and
  `pg_restore --clean --if-exists --no-owner --exit-on-error` exited 0 and said nothing; `migrate`
  exited 0; `migrations` printed `Pending: (none)`; every row count matched the dump again.
- **It overwrote the live database, measured:** five product names were edited after the dump, and zero
  of them carried the edit afterwards. The restore is not an import beside the data; it replaces it.
- **What the runbook got wrong, twice.** (1) `--clean --if-exists` drops only the objects the dump holds,
  so a table created after the dump survives the restore - measured with a table made after the backup.
  (2) `scripts/backup.sh` reads `BACKUP_REMOTE` from the environment, and the section sets it only in
  step 2, so step 3 in a new shell stops with "BACKUP_REMOTE is not set". Both are now written down
  where the operator meets them.
- **Not rehearsed:** step 6. `scripts/prod-up.sh` is fixed to the checkout's own pack, so running it
  against a rehearsal project would start the real stack; the health checks after a restore are the ones
  in "Signs that the pack is healthy", which the image gate and the rollback rehearsal both run.
## 2026-12-09 - the alert file cut to one rule per counter

- **Why:** the scrape configuration and its rules were written in one pass, and the file had grown a
  scrape rule and two triage rules beside the three counters. One rule per counter is the shape that
  says what is missing: an operator can read the file and count three.
- **What is there now:** `deploy/prometheus/rules.yml` holds `RmaTriageFailing` (outcome failed),
  `RmaRetrievalFallingBack` (grouped by reason) and `RmaPaymentFailing` (grouped by stage), one for
  each of `rma.triage.outcomes`, `rma.retrieval.fallbacks` and `rma.payments.failures`.
- **What went:** the scrape rule (`up == 0`) and the refusal-rate rule. A stopped scrape is the
  target's own health, which Prometheus shows on its targets page, and it is a different question
  from a counter moving; the file now says so instead of alerting on both. The refusal rate was a
  second rule over the same counter, and a scope guard refusing customers is visible in the outcomes
  the triage rule already reports.
- **The scrape configuration is unchanged:** 15 seconds, the web host over https, the operator key
  read from a file on the monitoring host, and `rule_files` pointing at this file.
- **Pinned:** `PrometheusAlertTests` now requires three rules, one per counter, and still requires
  every metric name, every label value and every header name to exist in the source. 5 of 5 pass.
- **The runbook's count of the rules is read, not remembered.** `OperationsRunbookTests` counts the
  `- alert:` lines in `deploy/prometheus/rules.yml` and requires the sentence in `docs/operations.md`
  that names that file to carry the same number as a word. Losing a rule from either file now fails
  the gate: a rule deleted from `rules.yml` leaves the document promising an alert that no longer
  fires, and a number left behind after a rule was added tells an operator that nothing watches a
  counter that does.
- **CI run 96 named, and the cause fixed.** The push of `6143df7` went red at the Test step. Rehearsed
  with a throwaway PostgreSQL and an LF checkout of that commit, one test fails:
  `MutationGateTests.Every_shard_filter_names_its_tests_by_reachability_and_not_by_grep`. `600aa02`
  added `MetricsTests`, which constructs a `ScopeGuard`, and the scope shard's filter did not name
  `MetricsTests`, so a mutant that only that file can kill would have been budgeted as a survivor.
  The filter now names it. The other six failures in a Windows checkout are line-ending artefacts
  (the trial lists and a golden-set raw string literal); they pass from an LF checkout.
- **The image scan's finding fixed: libc from the base image.** `scripts/verify-image-scan.sh` failed all
  four images on CVE-2026-136270 (Ubuntu 24.04 `libc6`/`libc-bin`, HIGH, fixed 2.39-0ubuntu8.13; the
  images carried 8.12, and the chiseled RAG base 8.9). The base digests are still the newest published
  ones, so a refresh would not have helped. Web, MCP and DbAdmin now run `apt-get install --only-upgrade
  libc6 libc-bin` in the runtime stage. The RAG image has no shell and no package manager, so a stage on
  `ubuntu:24.04` downloads the fixed package, unpacks it, patches the libc6 record of the chiseled
  package database and copies the result over; the runtime gains nothing that can run. A full run now
  reports no HIGH or CRITICAL finding with a published fix, and the four SBOMs are written.
- **A red run names its failures without a token.** The Test step replays the `Failed` lines of
  `test.log` as annotations, and the image-scan step replays its `FAIL` lines, their detail and the
  rows that name a CVE from `image-scan.log`. Both keep their log beside the annotations and exit with
  the status of the command they ran, so the job still fails. The Build step already worked this way;
  the other two now do too. `ImageScanScriptTests` asserts the new invocation.
- **The suite passes on a Windows checkout.** The trial-list tests failed because a CRLF blank line
  is `\r`, not an empty line: `scripts/mutation-trial.sh` saw it as a row with no test name, so every
  list failed its check. `mutation/trials/*.txt` is now pinned to LF in `.gitattributes`, beside the
  corpus and the shell scripts. The golden-set test failed because its fixture is a raw string literal
  in a CRLF source file, so the file it wrote had CRLF while the expected prefix is `
`; the fixture
  now writes LF, which is what a golden file has. Verified in a copy of the tree converted to CRLF
  everywhere except the pinned paths: `MutationTrialTests`, `GoldenSetRecordingTests` and
  `MutationGateTests` pass, 92 of 92.
- **The Test step's annotations are pinned by a fact.** `CiWorkflowTests` gains
  `A_failed_test_reports_the_failing_names_as_annotations`: it reads the Test step itself, and requires
  the log (`| tee test.log`), the grep of the failing lines, the header annotation, and the exit with
  the test command's status. Removing the grep from the step fails it.
- **The alert rules are tested with promtool, and CI runs it.** `deploy/prometheus/rules_test.yml`
  holds one case per rule that must fire and one that must stay quiet, on made-up series whose label
  values are the ones `RmaMetrics` emits; the annotations are compared too, so a rule whose text stops
  naming the runbook section fails. `scripts/verify-alerts.sh` runs `promtool check config` and
  `promtool test rules` from the pinned Prometheus image; the image job in CI runs it, and so does
  `scripts/verify-all.sh`. Measured: pointing the triage rule at `outcome="refused"` makes it fail.
  `PrometheusAlertTests` requires each rule to have a case in the test file.
- **The RAG libc patch retires itself.** The stage is legitimate only while the chiseled base is behind
  `2.39-0ubuntu8.13`, so the build now reads the base's libc6 version from its package record and
  stops when the base already carries it, with the instruction to remove the stage and refresh the
  digest. Measured: the base is 2.39-0ubuntu8.9 and the built image records 2.39-0ubuntu8.13, so the
  build passes today; with `LIBC6_FIXED` set to the base's own version the same build fails and prints
  the instruction. `GateScriptTests` pins the argument, the comparison and the sentence, so the guard
  cannot be deleted while the patch stays.
- **The deploy facts no longer depend on a file git ignores.** `prod.env` is ignored, so a checkout
  has none: the two facts that run `scripts/prod-up.sh` passed on a machine that had deployed and
  failed in CI with "prod-up: no prod.env". `DeployHost` now writes its own synthetic env file and
  points `PROD_ENV_FILE` at it. Measured on a copy of the tree with no `prod.env`: 11/11 before the
  change (on the clone of 3107eec, 2/11 failed), 11/11 after.
- **The audit's last High finding is pinned away.** `ci.yml` failed on `a44158d` at "Audit
  dependencies": `Microsoft.Bcl.Cryptography` 10.0.2, transitive through `Microsoft.IdentityModel`
  8.19.2, is affected by CVE-2026-128145 and fixed in 10.0.16. `Directory.Packages.props` turns on
  `CentralPackageTransitivePinningEnabled` and names 10.0.16, the four lock files that carry the
  package were regenerated with `restore --force-evaluate`, and `dotnet list package --vulnerable
  --include-transitive` reports no vulnerable package in any of the nine projects.
  Measured on 2026-12-10: the suite is 984 of 984 with 0 skipped against `pgvector/pgvector:pg16`.
- **The libc guard and the annotation replay lost what did not earn its place.** The libc6 stage
  compares the base's version from a record that has exactly one `libc6` block (so `head -n 1` was
  dead), and says the base carries the fix and to remove the stage in one line. Each of the three CI
  steps replays its failing lines with one `sed` instead of a `while read` loop, the image-scan
  pattern no longer matches `^ +` (which took every indented row of a Trivy table and pushed the
  script's own `FAIL` lines past the cap), and `GateScriptTests` no longer pins the exact
  `dpkg --compare-versions` expression, which a line break would fail. Measured: the RAG image builds
  and records `2.39-0ubuntu8.13`, the same build stops at the guard with
  `--build-arg LIBC6_FIXED=2.39-0ubuntu8.9`, the `sed` prints `::error::` lines from a sample log, and
  44 tests pass across the five affected classes.
- **The plan now carries the state at 2026-12-10**: the seven commits `e12b3d7..a44158d`, the rehearsal
  (12 of 12), the scrape and its promtool test, the libc patch and its retiral, the annotations, the
  dependency pin, and the scratch-pack proof that `/health/ready` answers 200 and `/metrics` answers
  only the caller with the operator key.

- **The restore drill gets age the way the docs say, and CI is green.** The job's `apt-get install age`
  step exited 100 on `fb3db1e`, so the drill failed about the runner; it now runs
  `./scripts/with-age.sh ./scripts/restore-drill.sh`, which downloads the official release, puts it on
  PATH and deletes it, with no root. That needs the exec bit, which the file lacked: the job answered
  126, so `9ad8ecb` sets it and updates the two facts that read the workflow. Measured here: 18 of 18
  drill checks through that line.
- **Every job is green at `9ad8ecb`.** CI run `48491415998`: `build-and-test` (14 steps, the audit
  included), `restore-drill` (5), `runtime-images` (7), `image-scan` (6), `auth-flows` (5). `secrets`
  `48491415942` and `release-rehearsal` `48491415873` green on the same commit. The audit finding is
  closed by the pin, so the last red step in CI is gone.

- **All four gates, one pass, on the pushed tree.** `scripts/with-age.sh scripts/verify-all.sh` on
  2026-12-10 exited 0 with 141 checks and no failure: suite 984 of 984 (audit clean), auth 84, images 37
  (RAG image builds, no shell, boots with 19 articles, refuses a removed article with exit 139, healthy
  under the pack, labelled `2881fc3`), pack 2, alerts 0 failures from `promtool check config` and
  `test rules`, restore 18. The production stack was not touched; each gate used its own project.

- **The corpus was read again, and one finding is recorded rather than edited.** All 19 articles
  read against `kb-0016`'s rule; the manifest still matches every file (19 ok, 0 changed, 0 new, 0
  missing, 0 stale). `kb-0018` ("is covered by the standard limited warranty as a configuration
  repair") and `kb-0019` ("only the first is covered automatically") state a coverage outcome, which
  `kb-0016` forbids and the policy decides; the other 17 defer, as `kb-0001`, `kb-0011` and `kb-0012`
  show. Not edited here: the bytes carry `REVIEWED.sha256` and the hash both golden sets were measured
  on (`sha256:caa7a728…`, pinned in `GoldenSetRecordingTests`), so the fix needs a regenerated
  manifest and a new recording run, and it is row 2's re-read to sign.
- **Those two sentences now defer, and the manifest and both recordings moved with them.** `kb-0018`
  says "The returns system decides whether that repair is covered, not this article." and `kb-0019`
  "The returns system decides which of the two is covered, not this article." `scripts/corpus-review.sh`
  marked exactly those two `CHANGED`; `--write` rewrote two lines of `REVIEWED.sha256` and left the
  other seventeen articles alone. Both recordings were re-run through `scripts/record-measurement.sh`
  and appended an entry dated 2026-12-10, so the latest entry in `eval/retrieval-golden.json` and
  `eval/triage-golden.json` now names the fingerprint `sha256:6f5c6d21…` and the reviewed hash
  `sha256:6a971180…`. Every number is unchanged: 0.925 recall@3 (37/40), 0.825 MRR, 0.326 precision@3,
  0.646 rank-1 and the same three misses; 1.000 class agreement, 1.000 recall@6 (21/21), 0.849 MRR,
  0.262 citation precision and 0.000 human review. `GoldenSetRecordingTests` dated its test entry
  2026-12-09 and the new entry made that a back-dated append, which the appender refuses, so it now
  reads the newest recorded date from the file and adds a day. Measured: 25 of 25 in the five affected
  classes.
- **Ten follow-ups landed the same day; two were changed by what they measured.** Alerts now reach an
  Alertmanager: a template, a renderer that refuses an empty URL and the published example hosts, and three
  checks in `scripts/verify-alerts.sh` (render, `amtool check-config`, both refusals). Model cost and wait are
  counted (`rma.chat.tokens`, `rma.chat.duration` with buckets to sixty seconds) with a fourth rule,
  `RmaModelSlow`, at a 95th percentile above twenty seconds; promtool confirms it fires on the slow series and
  stays quiet on the fast one. Retrieval: BM25 length normalisation 0.75 -> 0.5 measured recall@3 0.925 ->
  0.950, MRR 0.825 -> 0.850, rank-1 0.646 -> 0.667, with `rq-033` recovered; the recall and MRR floors rose to
  0.95 and 0.85 beside the entry that meets them, and the triage set was re-recorded unchanged at 1.000 with
  its injection pass rate back to 1.000. A 0.20 score floor was tried for abstention and **reverted**: it cut
  cited unanswerable questions 7 -> 5 here, and cost the second injection case on the triage set, whose pass
  rate fell to 0.500. Imported case text now goes through `ArticleSanitizer`, so a note that addresses the
  model is neutralised and counted under `Instruction`, and a case whose sanitiser times out is quarantined.
  `HybridScaleTests` has a nightly job and the dependency audit a weekly one. `DbAdmin gaps` reads refusals as
  an index of words, so twelve phrasings of one fault read as one gap. `scripts/smoke-front-door.sh` checks the
  routes, headers, the operator gate and the unsigned webhook, and `scripts/load-probe.sh` measured 40 requests
  at p50 0.036 s and p95 0.073 s against a local server. What is still open from that list is a real browser
  test of the Elements form.
- **The push went red on two jobs, and both are fixed.** `build-and-test` stopped at xUnit2013 - a rule the
  local `-warnaserror` build did not raise - on `Assert.Equal(1, …Count)` in `AlertRoutingTests`, now
  `Assert.Single`. `image-scan` failed on base-image advisories: `aspnet:10.0` still carried 10.0.15, and
  Trivy named CVE-2026-133298 and CVE-2026-128145 (HIGH, fixed 10.0.16) plus CVE-2026-136568. The four
  Dockerfiles pin the 10.0.16 digests (`e4f02c02…`, chiseled `2721816b…`) and `GateScriptTests` pins the
  chiseled one. Measured: `scripts/verify-image-scan.sh` exit 0, four of four images clean; build with
  `-warnaserror` and 23 tests over the three affected classes pass.
- **The run after that found the failure the filtered runs could not see.** `VectorStoreLiveTests` needs a
  live database, so it passed outside the filters and failed in CI: `hybrid recall@3 0.925 < lexical
  0.950`. `HybridKnowledgeRetriever` asked the lexical index for `TopK 10` and kept the first three, and
  the lexical index puts the related articles a short question reaches through at the end of a wide list,
  so the expansion was cut off. It now asks for the caller's own `TopK`. Measured on a throwaway
  `pgvector/pgvector:pg16`: the class passes and hybrid is back to 0.950, level with the lexical index.

**2026-12-10, end of the plan: the pull-request path is proven and the last item it owned is closed.**
`main` is at `079c767`. On `f767964` CI run `48665188349` passed all five jobs, `secrets`
`48665188363` passed over the full history, and `release-rehearsal` `48665188347` passed. The suite on
this machine, against a throwaway `pgvector/pgvector:pg16` and with the scale test excluded as CI
excludes it, is **996 passed, 0 failed, 0 skipped in 7 m 02 s**.

Pull request #10 carried one change, and it was the last in-tree gap the day's work left: the fix that
put hybrid recall@3 back to 0.950 had nothing that failed if the wide `TopK` returned.
`VectorStoreLiveTests.The_lexical_list_is_asked_for_the_caller_s_top_k_and_not_a_wider_one` wraps the
lexical retriever, records the query the fusion hands it, and compares it with the caller's. It is
live on purpose — the store must answer for the fusion to run at all. Measured here on a throwaway
pgvector: the class passes 7 of 7, and putting `TopK 10` back fails this test alone with
`Expected: 3, Actual: 10`.

The pull request ran the whole path on a runner: **15 checks, every one green** — `build-and-test`,
`image-scan`, `auth-flows`, `runtime-images`, `restore-drill`, `release-rehearsal`, `history` and all
eight `mutation` shards. It merged into `main` by fast-forward, and the seven stable jobs are now the
required status checks on `main` (no required review, no required linear history, admins not forced),
so a pull request cannot merge before they pass while an ordinary push is still allowed.

The plan's row 2 is closed as well: the corpus was re-read on this date and the two articles that
asserted a coverage outcome now defer to the returns system. What the manifest still cannot state is
who read it — `docs-team` is a synthetic name — so a deployment that needs a signature still needs a
person to give one. Rows 3 to 6 and the registry, the second host and the domain stay with the owner,
because each needs something no commit can supply.

**The eight Dependabot pull requests were all merged, and the tip is green.** Each branch was first
brought up to `main` with the update-branch call, because every one had been opened before the day's
fixes and carried their red checks. Three then failed for reasons of their own, and each was fixed on
its own branch rather than merged red:

- **#4, `upload-artifact` 4.6.2 to 7.0.2.** `MutationGateTests` names the uploader's release commit on
  purpose, so the pin moved to `cf430e0… # v7.0.2` with the action. Measured: 76 tests over
  `MutationGateTests`, `ImageScanScriptTests`, `CiWorkflowTests` and `DependabotConfigTests` pass.
- **#8 and #9, `JwtBearer` and `OpenIdConnect` 10.0.16.** Both stopped at `Restore`: the branch held the
  bumped package beside the transitive pin for `Microsoft.Bcl.Cryptography` 10.0.16, and locked mode
  refused the pair. Both lock sets were regenerated with `--force-evaluate`, and
  `dotnet restore --locked-mode` then passed on each branch.

Merged by the API as merge commits, so the record keeps Dependabot's own commits under their own names:
`checkout` 7.0.1 (#2), `setup-dotnet` 6.1.0 (#3), `upload-artifact` 7.0.2 (#4), `coverlet.collector`
10.1.1 (#5), `dotnet-ef` 11.0.1 (#6), `dotnet-stryker` 5.2.0 (#7), and the two authentication
packages 10.0.16 (#8, #9). Each ran the full pull-request path before it merged. `main` is at
`f4436e2`: CI run `48674020695` passed `build-and-test`, `image-scan`, `auth-flows`,
`runtime-images` and `restore-drill`, `secrets` `48674020653` passed over the history, and
`release-rehearsal` `48674020752` passed. No pull request is open.

## 2026-12-12 — Efficiency and security review (branch `efficiency-security-plan`)

- **What landed.** W1–W7 and S12 of the review recorded in plan.md section 11: the production proxy is required and
  trusted so each visitor gets their own rate limit; anonymous lookups never fall back to a full scan and serials
  resolve in one query; the chooser acts on what the visitor typed; webhook bodies and provider responses are
  bounded and provider error bodies are not logged; audit fingerprints are keyed (`MCP_AUDIT_HASH_KEY`, required in
  Production); `get_customer_returns` pages in SQL; the dev sign-in is Development only and Production refuses
  `AllowedHosts` `*`; BM25 statistics are computed once per load and `/retrieve` bounds its input; ingestion writes
  a statement per batch (135 commands for the shipped corpus before); the development Keycloak image is
  digest-pinned.
- **Merged with `main` at `87f0d23`.** `plan.md` kept the owner's version with a new section 11;
  `docker-compose.yml` kept the owner's container name and the digest pin. The rotation runbook gained the audit key.
- **Gate:** `suite` 1032 passed, 0 skipped, 0 failed, no vulnerable packages; `images` all checks ok, the
  production pack's web, mcp and rag healthy. The retrieval golden set is unchanged (recall@3 0.925, MRR 0.825).
- **Not done:** E5 (template database), E7 (meter round trips) were optional; E8 (cron timing) needs the owner.
  The `auth` gate was not run on this branch.

## 2026-12-13 — `efficiency-security-plan` landed on `main`

- **What landed.** Pull request #11 carried the branch into `main` by fast-forward: `main` moved `87f0d23` to
  **`ddbdc71`**, pushed at 05:27 UTC, and the pull request closed as merged. The branch held 20 commits over
  56 files at the tip. Run `49061605691` (ci), `49061605655` (release-rehearsal), `49061605659` (secrets) and
  `49061605886` (mutation, attempt 2) all passed on `ddbdc71`, so the 15 pull-request checks were green before
  the merge.
- **Four red checks, each fixed at its cause.** `5c00058` and `ddbdc71` are the two commits that closed them.
  The audit hash key in `deploy/prod.env.example` was refused by name in Production, so the example now ships
  a base64 string that decodes to `replace-with-a-long-random-key` and `AuditArgumentHasher` refuses that
  value on both the raw text and the decoded bytes. `scripts/release-rehearsal.sh` now writes a derived
  `MCP_AUDIT_HASH_KEY` into its own settings file. Two payment mutants survived at `PaymentReconciler.cs`
  lines 176 and 177; the new summary-line test kills them. The production network gained
  `ip_range: 172.30.0.128/25` beside its subnet, so the proxy's fixed address is out of the dynamic pool,
  and `ReverseProxyRequiredTests` proves the pool excludes it.
- **The secret scan found the published placeholder, not a secret.** `.gitleaks.toml` now holds two
  allowlists: the README line and the old base64 string, both limited to their path and match. Measured:
  gitleaks reports "no leaks found" over 402 commits.
- **Measured on this machine.** `dotnet build AIEnabledRma.slnx -warnaserror` clean; 25 tests pass over
  `AuditHashAndReturnsTests|PaymentReconciliationTests`; 32 tests pass over
  `ReverseProxyRequiredTests|ReleaseRehearsalScriptTests|ImageScanScriptTests|GateScriptTests`;
  `MCP_PROJECTS=domain-payment ./scripts/mutation.sh` reports 0 survivors of 37 mutants, exit 0;
  `./scripts/release-rehearsal.sh` exits 0 with every check ok; and
  `docker compose -f docker-compose.prod.yml --env-file deploy/prod.env.example config` exits 0.
- **The shard that held the merge.** `mutation domain-operations` reported no result for 46 minutes. Attempt 2
  of run `49061605886` left the job `pending` with no runner, because its pull-request concurrency group never
  released. A manual dispatch, run `49064190811`, job `150922564337`, started the shard at 03:58 and finished
  at 04:44: **130 mutants, 0 survivors, 0 never executed**, within the budget.
- **Two nightly jobs were red on `87f0d23`, and both are closed by the same commit.** `mutation` run
  `49009908819` failed `domain-payment` with "surviving mutants rose: 2 > 0", which is the pair `5c00058`
  kills, and `mutation-trials-scheduled` run `49012984945` failed with it. Both shards pass on `ddbdc71`.
- **Not done.** The eight owner items do not move: the provider key for the real eval run, the Dataverse tenant,
  the Stripe account and its card form, a deployment that pulls `qwen2.5:1.5b-instruct`, a registry for the
  release images, a second host for key rotation, a real domain for certificate renewal, and a named corpus
  reviewer.

## 2026-12-13 — Every secret the example ships is refused by name

- **What the review found.** The audit key's rule covered one line. Walking the rest of
  `deploy/prod.env.example` found one secret with no rule behind it: the file prints
  `# EMBEDDINGS_API_KEY=replace-me` as a line to uncomment, and `AI_API_KEY` is read by the pack but
  was not named in the example at all. A copy that uncommented either reached the provider with this
  repository's own value and failed on its first call, after the deployment had reported itself up.
- **The fix.** `ProductionConfiguration.Problems` now refuses a placeholder `Ai:OpenAiCompatible:ApiKey`
  and `Embeddings:ApiKey` by name, beside the payment keys' rule. The example names `AI_API_KEY` beside
  its base URL, and says that an empty value is valid for a local endpoint.
- **The walk.** `ExampleSettingsTests` reads the file rather than one line. Every uncommented line must
  be classified as a secret or as a setting that is not one, so a new line cannot arrive without a
  decision. Every `${VAR:?}` in `docker-compose.prod.yml` must be named by the example. Then each
  secret's own shipped value goes to the rule that guards the setting it fills and must be refused
  with a message that names that setting; the audit key is decoded first, because base64 hides the
  marker.
- **Measured.** `dotnet build AIEnabledRma.slnx -warnaserror` clean, 0 warnings; 37 tests pass over
  `ExampleSettingsTests|ProductionConfigurationTests|ConfigurationSurfaceTests|OperationsRunbookTests`.
  Replacing the audit key with 32 random bytes of base64 makes the walk fail alone, with
  "MCP_AUDIT_HASH_KEY's example value carries no marker a rule could recognise, so a copy would be
  accepted". No mutation shard mutates `Domain/Configuration`, so no filter and no budget changed.

## 2026-12-13 — Why `mutation domain-operations` waited on pull request #11

- **The shard was not waiting for a runner.** It was waiting for its concurrency group. Pull request #11
  carried two pushes, and both put `domain-operations` in `mutation-mutation-domain-operations-pr-11`,
  because the group is keyed on the pull request so a newer push supersedes a waiting one. Run
  `49059786248` (head `5c00058`) started its `domain-operations` job `150908378200` at 03:12:23 and
  finished at 04:02:17, so the group was held for 50 minutes.
- **The next push could not start that one shard.** Run `49061605886` (head `ddbdc71`) began at 03:27:30.
  Its seven other shards started at 03:27:33 and finished within two minutes, because their groups were
  free. `domain-operations` could not start: `cancel-in-progress: false` protects the running job, so the
  newer job queued behind it, and GitHub shows a queued job as "waiting for a runner". Re-running the
  workflow did not help — the re-run joined the same group and queued in the same place, and GitHub
  cancelled the first attempt's job `150914274095` at 03:52:49 as part of the re-run.
- **The timing is exact.** Attempt 2's `domain-operations` job `150921280749` started at **04:02:19**, two
  seconds after the older job released the group at 04:02:17, and ran to 04:41:23. That is 35 minutes of
  waiting on a check that reads as a missing runner, and 39 minutes of work once it started.
- **The fix.** `cancel-in-progress` on the mutation job is now
  `${{ github.event_name == 'pull_request' }}`, the expression `ci.yml`, `secrets.yml` and
  `release-rehearsal.yml` already use. A second push cancels its predecessor's shard and starts at once; a
  nightly or a dispatch keeps `false`, because a measurement is the number itself and is not thrown away
  for a newer dispatch. The cost is the cancelled shard on a commit the review has moved past.
- **Pinned.** `MutationGateTests.The_concurrency_group_is_per_shard_so_one_dispatch_cannot_displace_another`
  and `A_shard_this_dispatch_did_not_name_waits_in_its_own_group` now read the full `cancel-in-progress`
  value and require the expression, so a bare `true` fails them. The workflow comment carries the run ids
  and the timings, and `README.md` says the same.
- **Measured.** `dotnet build AIEnabledRma.slnx -warnaserror` clean, 0 warnings; 69 tests pass over
  `MutationGateTests|CiWorkflowTests`. Setting the value back to `false` fails both group tests with
  `Expected: "${{ github.event_name == 'pull_request' }}" / Actual: "false"`, so the pin holds. The change
  is in the workflow and its pins, so no shard's config or budget moved.

## 2026-12-13 — A docs-only change passes the gate like any other

- **The gap.** `ci.yml` and `release-rehearsal.yml` carried `paths-ignore` for root markdown and
  `docs/`, and a skipped path filter leaves a required check absent rather than green. Only
  `history` (from `secrets.yml`, which has no filter) ran on a docs-only push, so the push needed the
  admin bypass. Measured on the last docs-only push, `2f933d8`: one run, `secrets` `49071785386`.
- **The fix.** Both workflows lose the filter. Every job starts, runs
  `scripts/docs-only.sh <event> <before> <pr-base> <sha>` — one `git diff` — and every step that does
  work waits for `steps.scope.outputs.documentation != 'true'`. A documentation-only change therefore
  reports all seven checks green in seconds, and `branch protection` is satisfied with no bypass.
  `knowledge-base/**/*.md` stays code: the retrieval tests read it.
- **The script.** `scripts/docs-only.sh` keeps the rule in one place. Root-level markdown and `docs/`
  are documentation; a manual dispatch always runs the whole gate; a missing base commit or a failed
  `git diff` exits 2 instead of reporting "documentation" about a diff it never saw; `--paths` answers
  from stdin so a test can check the table without repository history.
- **Measured.** With `--paths`: `README.md` + `docs/` answers `documentation=true`;
  `knowledge-base/kb-0001.md` and a docs file beside a source file answer false. Against real history:
  the push diff `2f933d8...HEAD` answers false, an empty diff answers false, a dispatch answers false,
  and a base that does not exist exits 2. All three workflows parse as YAML, and the parsed `ci.yml`
  shows the scope step in each of its five jobs, the note step for a docs-only change, and the guard
  on every step that does work. `dotnet build AIEnabledRma.slnx -warnaserror` is clean, and 105 tests
  pass over `CiWorkflowTests|DependabotConfigTests|GateScriptTests|MutationGateTests|OperationsRunbookTests`.
- **Pinned.** `CiWorkflowTests` asserts there is no `paths-ignore` key in the trigger, that every job
  asks the script and guards its work, that `release-rehearsal.yml` does the same, and runs the
  script's table as a theory. `DependabotConfigTests` now asserts no path filter at all, so a
  Dependabot pull request always reaches the gate.

## 2026-12-13 — Retrieval abstains on a share of the question, not a raw score

- **The gap.** A raw BM25 floor was tried on 2026-12-12 and reverted: 0.20 cut the cited
  unanswerable questions from seven to five on the retrieval set, and on the triage set it refused
  `tq-021`'s only match, so the injection pass rate fell from 1.000 to 0.500. A BM25 score is
  measured in a corpus's own units, so a value tuned on one corpus broke another.
- **The signal that travels.** `TextTokens.Words` gives the question's own words, without the stem
  expansion the index stores beside each one. `KnowledgeIndex` now computes, for every candidate, the
  share of those words the article contains as written or as a stem. `RagRetrievalOptions.MinimumCoverage`
  is a floor on the best candidate's share, so the number means the same thing in a corpus of 80
  articles and in one of 1,200: the question is on both sides of the comparison. `ScoreFloor` stays at
  0 and is unchanged.
- **The sweep.** On `eval/retrieval-golden.json`, in steps of 0.05: recall@3 0.950 and MRR 0.850 hold at
  every value up to and including 0.25; 0.30 costs four answerable questions (recall 0.850, MRR 0.750)
  and cannot be used. At 0.20 and 0.25 the cited unanswerable questions fall from seven to five, so
  0.25 is the last value on the plateau and the one chosen.
- **Measured at 0.25.** Retrieval: recall@3 0.950 (38/40), MRR 0.850, precision@3 0.333 -> **0.375**,
  rank-1 0.667 -> **0.708**, false citations 0.875 -> **0.625**, and every answerable case keeps its
  rank. `rq-041` and `rq-043` abstain beside `rq-042`; `rq-044` to `rq-048` still cite three articles
  each, which is the next gap. Triage: class agreement 1.000, recall@6 1.000, MRR 0.849,
  citationValidity 1.000, citationPrecision 0.262, human-review rate 0, **injection pass rate 1.000** —
  unchanged, which is the point of a floor expressed as a share of the question.
- **Recorded.** New entries in `eval/retrieval-golden.json` and `eval/triage-golden.json`, written by
  `scripts/record-measurement.sh` from the runs themselves. The floors stay 0.950 / 0.850 / 0.320 so a
  vector store is held to the same bar.
- **Pinned.** `KnowledgeIndexTests` adds four facts: an unanswerable question returns nothing at the
  floor, the same floor gives the same decision on a corpus of one article and one of six, an article
  covering exactly the floor is kept, and the default is the measured 0.25.

## 2026-12-13 — The abstention floor, tried a second way, and proved

- **The plain share stands.** `MinimumCoverage` 0.25 (a share of the question's own words) keeps
  recall@3 0.950 (38/40), MRR 0.850, precision@3 0.375, rank-1 0.708 and cuts the cited unanswerable
  questions from seven to five (rq-041 and rq-043 now abstain beside rq-042).
- **The idf-weighted share was measured and rejected.** Weighing each word by the idf the score uses:
  at 0.15, recall@3 0.950, precision@3 0.417, rank-1 0.750, cited unanswerable 3/8 — better on the
  retrieval set. Measured on the triage set at the same 0.15: class agreement 0.957, recall@6 0.952,
  **injection pass rate 0.500**. A long triage question with common words reads as thin coverage,
  which is the failure the raw score floor had, so the weighting is out. Numbers from
  `dotnet test ... --filter "FullyQualifiedName~The_registered_retriever_meets_the_recorded_recall_at_three|FullyQualifiedName~The_registered_pipeline_meets_the_recorded_triage_baseline"`
  and from a temporary sweep in steps of 0.05 over both sets.
- **Why five of eight still cite.** rq-029 (a hit) and rq-045 (unanswerable) both cover 0.50 of their
  question with two words and miss three; rq-046's "refund" exists once in the corpus, in the article
  that lists what the assistant cannot decide. The pairs overlap on every lexical statistic, so a
  floor cannot separate them without being fitted to the set.
- **The red case.** Deleting `&& scored.Max(x => x.Coverage) < _options.MinimumCoverage` from
  `Search` makes `KnowledgeIndexTests.A_question_the_corpus_cannot_answer_returns_nothing_at_the_coverage_floor`
  fail with `Assert.Empty() Failure: Collection was not empty` (one shared word, "unit", is enough for
  a citation); restored, it passes, and the same article still answers the question it can answer.
- **The mutant.** Stryker over `KnowledgeIndex.cs` with a temporary
  `mutation/stryker-rag-retrieval.json` (deleted after the run; no shard or budget committed):
  138 mutants, 95 detected, 43 survived, none on the new signal. The abstention line's six mutants are
  all killed (`||`→`&&`, negation, `== 0`→`!=`, `<`→`>`, `<`→`<=`, `Max`→`Min`), and `Coverage` kills
  three of its four. The survivors are in ranking, expansion and snippet code this change does not
  touch.

## 2026-12-13 — The browser test of the customer's problem step

- **What landed.** `tests/AIEnabledRma.Tests/BrowserChatTests.cs` boots the built Web host on a free
  loopback port, opens it in a Chromium-based browser, fills the start form, picks the account on the
  chooser, types a fault on the problem step, and asserts on the answer in the rendered page: "What we
  found", "We cannot take this return", a `kb-` citation, and no page error. `Microsoft.Playwright`
  1.66.0 is a test dependency; the lock file and `Directory.Packages.props` carry it.
- **The form the item named does not exist.** There is no Stripe Elements card form in the tree:
  decision D5 needs the owner's Stripe account and a CSP change for `js.stripe.com`. The problem step is
  the customer page that talks to the assistant, so that is what the test drives; the card form's test
  goes with the card form.
- **Measured.** With the Playwright Chromium headless shell and a throwaway PostgreSQL on a Docker
  network: `dotnet test ... --filter FullyQualifiedName~BrowserChatTests` passed in 18 s, after the
  first run failed at the start step because a known address goes through the chooser (now taken in the
  browser). With the same database and no browser: SKIP in 1 ms.
- **The probe matters.** Ubuntu's `chromium` package is a stub that exits 1 with "requires the chromium
  snap"; the first run found it, launched it and failed. The candidate now has to answer `--version`
  with a version, so an unusable stub reads as absent and the test skips cleanly.
- **Locked restore checked.** `dotnet restore AIEnabledRma.slnx --locked-mode` passes against the
  committed lock.

## 2026-12-13 — The answer reaches the details step, and the browser test gets a clock

Two entries from the ranked follow-up list in plan §15, both closed in code.

**The answer on the details step.** Troubleshooting that does not settle a fault continues the
return, and the controller redirected to the details page without the answer: the customer saw a page
of questions and no sign that anything had read the description. The answer now travels in
`TempData` (`RmaWizardController.TriageAnswerKey`), `Problems.cshtml` renders it under "What we
found" with the article each step came from, and `TempData.Peek` keeps it across a refresh. A return
with no triage behind it renders nothing. Pinned by
`WebWizardTests.The_answer_travels_to_the_details_step_when_the_fault_is_not_resolved`.

**The browser test on a clock.** `BrowserChatTests` skips without a browser, so it proved a page only
on a workstation that had Edge.

```
.github/workflows/browser-test-scheduled.yml   Mondays 06:17 UTC, plus manual dispatch
  services:  pgvector/pgvector:pg16            the image ci.yml uses
  browser:   cli.js install --with-deps chromium, path from RMA_BROWSER_PATH
  version:   read from Directory.Packages.props, so a bump moves the browser with it
  gate:      "Passed: [1-9]" must appear and no [SKIP] may appear, or the job fails
```

`BrowserWorkflowTests` pins the clock, the filter, the skip check, the database and browser
variables, and the read-only permission with every `uses:` on a full commit. `docs/operations.md`
says how to start it by hand.

Checks: build clean with `-warnaserror`; `BrowserWorkflowTests`, `OperationsRunbookTests` and
`PlanDocumentTests` green. The job itself has not run yet — it is on `main` only after a push.

## 2026-12-13 — The coverage floor reads the question, not the product name

Found by the full-suite run that followed the follow-up work, and fixed in the same session.

`KnowledgeBaseHardeningTests.A_title_borne_injection_never_reaches_the_prompt` failed with an empty
prompt. The cause was not the sanitiser. `TriagePipeline` builds the retrieval query as the statement
plus `"{Model} {ProductName}"`, and the coverage floor from `d57df7f` counted those device words in its
denominator. No article repeats a model or product name, so the share fell under 0.25 and the
retriever abstained on a fault the corpus documents. In the product that is the worst kind of refusal:
a short, plain report ("the charge light blinks amber") against a product name the articles do not
carry would have answered "automated troubleshooting was unavailable".

The fix: `KnowledgeRetrievalQuery.Question` carries the customer's own words (statement and the last
four customer turns). `KnowledgeIndex.Search` measures coverage against it when it is set, and against
the whole query when it is not, so the retrieval golden set, whose queries are the customer's words,
measures exactly what it measured before. Ranking still uses the whole query.

Checks: `KnowledgeIndexTests`, `KnowledgeBaseHardeningTests`, `TriagePipelineTests`,
`TriageGoldenSetTests`, `RetrievalGoldenSetTests`, `TriageGateTests` and `ScopeGuardTests` — 95 passed,
0 failed, so recall@3 0.950, the abstention count and the injection pass rate of 1.000 all held. A new
red case, `Product_context_in_the_query_does_not_dilute_the_coverage_floor`, fails without the field.

## 2026-12-13 — The model key rule follows the provider flag

The placeholder rule added for `Ai:OpenAiCompatible:ApiKey` and `Embeddings:ApiKey` applied to every
host. The tool server composes with `checkAiProvider: false` because its tools evaluate stored data
and policy and never call a chat model, so the model key rule could refuse a valid Production
deployment over a value nothing there reads.

The model key now sits behind the same flag as `Ai:Provider`. The embeddings rule is unchanged and
still applies wherever the rule set is applied. `ProductionConfigurationTests` pins both directions:
the web host is told about both keys, the tool server about the embeddings key only. The walk test
over `deploy/prod.env.example` still refuses every shipped secret by name, because it exercises the
full rule set.

Checks: build clean with `-warnaserror`; `ProductionConfigurationTests`, `ExampleSettingsTests`,
`WebStartupTests` and the MCP suites — 101 passed, 4 skipped (live-database tests), 0 failed.

## 2026-12-13 — The follow-up list now matches the tree, and the push waits

plan.md §15 was read against `8a8199f`, and five commits were local then. Eleven are local now, so the
header names the current tree and every commit, and the model key rule has row 12 for the same reason as
row 11: it was found while finishing.

The owner was asked to push the eleven commits, because the docs-only gate and the weekly browser job
have never run on the remote. The answer was no. Nothing was pushed, and row 1 stays open with that
answer recorded.

Checks: a docs-only change, so the plan text was read back against `git log` and `git status`; the working
tree is clean and `main` is eleven commits ahead of `origin/main`.

## 2026-12-13 — No article covers this, and the person it goes to

Row 6 of plan §15, plus the four smaller rows that were waiting beside it.

Retrieval now says why it returned nothing. `KnowledgeIndex` reports `Abstained` and `BestCoverage` when
the corpus has articles in scope and none clears the coverage floor; the hybrid retriever forwards both.
The scope guard reports `OnTopic`, computed before the candidate check so an empty retrieval can still
be told apart from an off-topic question; the reason it returns is unchanged.

`TriagePipeline` hands the case to a person when retrieval abstained, the corpus has articles in scope and
the question is on topic. The customer reads "No support article covers this yet"; when the question shares
words with an article the pipeline asks one question back first. Both set confidence to zero, so the
workflow files the review item, and both write a refusal row (`no-article-covers-question` or
`thin-coverage`) that `DbAdmin gaps` groups by word. Off-topic questions keep their refusal.

The prompt now has a ceiling: `TriagePromptBudget` cuts the reference block to 24,000 characters in rank
order, never splits an article unless it is the only one, and the pipeline logs how many it left out.

Also in this change: every budget in `mutation/baseline.json` names the Stryker version it was measured
with (5.1.0) and `scripts/mutation.sh` prints the pin beside it; `ci.yml` installs the Playwright browser
before the suite; the customer pages gained labels, fieldsets, captions and hint links, pinned by
`AccessibilitySourceTests`.

Measured:

- `TriageGoldenSetTests` recorded over 24 cases, `tq-024` new: class agreement 1.000, recall@6 1.000
  (21/21), MRR 0.849, citation validity 1.000, citation precision 0.262, human review rate 0.042 (1/24,
  was 0), injection pass rate 1.000.
- `RetrievalGoldenSetTests` unchanged and green against its recorded entry: recall@3 0.950, MRR 0.850,
  precision@3 0.320, five of eight unanswerable questions still cited.
- `TriageGoldenSetTests`, `RetrievalGoldenSetTests`, `KnowledgeIndexTests`, `TriagePipelineTests`,
  `ScopeGuardTests`, `TriagePromptBudgetTests`: 90 passed, 0 failed. `AccessibilitySourceTests`: 3 passed.

Commands: the recording run was
`GOLDEN_MEASUREMENT_RECORD=1 GOLDEN_MEASUREMENT_APPEND=1 dotnet test --filter TriageGoldenSetTests`, then
the same filter without the variables to compare; everything ran in the `mcr.microsoft.com/dotnet/sdk:10.0`
container with the committed NuGet cache.

## 2026-12-13 — The retrieval shard is measured and gated

Row 5 of plan §15. `mutation/stryker-rag-retrieval.json` mutates `**/KnowledgeIndex.cs` in
`AIEnabledRma.Rag.csproj`, runs through the MTP runner at concurrency 1 with coverage analysis off, and
filters to the classes that reach the index: `KnowledgeIndexTests`, `RetrievalGoldenSetTests`,
`TriageGoldenSetTests`, `RetrievalCostTests`, `KnowledgeBaseHardeningTests` and `CaseIngestionTests`. It
is in `PROJECTS` in `scripts/mutation.sh` and in the matrix in `.github/workflows/mutation.yml`, so the
nightly runs it and a pull request reaches it from its own config.

Two consecutive measurement runs, each `MUTATION_PROJECTS=rag-retrieval MUTATION_MEASURE=1`:

- run 1, 17:50:28 to 18:05: `rag-retrieval|0|153|0|0|153|376` - 153 mutants, all detected, none surviving,
none that no test executed, 376 rows outside the population (Ignored, CompileError, Pending).
- run 2, 18:06 to 18:21: the same row, 153 mutants all detected.
- `perl scripts/mutation-report.pl compare <run1> <run2> rag-retrieval`: "agree ... say the same about
all 153 mutants".

There are no survivors, so there is no reason to write: `survivingMutants` and `reasons` are both empty
and the budget allows nothing, which means the next new survivor fails the nightly rather than joining a
list. Every kill comes from a class in the filter: 548 test ids from `KnowledgeIndexTests`, 159 from
`RetrievalGoldenSetTests`, 149 from `RetrievalCostTests`, 77 from `TriageGoldenSetTests` and 31 from
`KnowledgeBaseHardeningTests`.

The entry is measured on 2026-12-13 under Stryker 5.2.0, the pinned tool. The version moved from the
file to each shard entry in the same change: 5.1.0 for the eight older measurements, 5.2.0 for this one,
and the run prints the pin beside them (`stryker: pinned 5.2.0, budgets measured with 5.1.0,5.2.0`).

The gate itself then ran on the committed tree, `MUTATION_PROJECTS=rag-retrieval bash
./scripts/mutation.sh` with the comparison on rather than measuring: it printed `budget: 0 survivors,
0 never executed, of 153 mutants`, `mutation survivors within budget: rag-retrieval`, exit 0. So the
shard is gated, not only measured.

The shard's own scripts clean up after themselves; the leftover `rma-mutation` network and any
`rma-mutation-pg` container from the earlier attempt were removed, and `docker ps -a` and
`docker network ls` show neither a mutation container nor the network. The scratch report copies under
`/tmp/rma-mut*` were deleted after the numbers were written down.

## 2026-12-13 — The plan read against the tree that holds the shard

plan §15's header named `8eea9d5` and ten work commits; the tree is `e3723aa` with fourteen local commits,
so the header now lists them. Row 5 is `done 2026-12-13` with its two agreeing runs and its gate run, and
§16 carries the combined result: 90 passed for the six classes over the triage and retrieval work, 3 for
`AccessibilitySourceTests`, 65 then 62 for `MutationGateTests` and `BrowserTestOnEveryChangeTests`, and the
shard's comparison run at 153 mutants with no survivors.

The combined run's log was a scratch file under `/tmp` and is gone; the numbers above come from its own
summary line and from the shard's console output at the time. Nothing was pushed: the owner's answer of
2026-12-13 stands.

## 2026-12-13 — The batch read again, and cut where it could be

A second read of the abstention handoff, `TriagePromptBudget`, the accessibility views, the `ci.yml`
browser step and their tests. Four things went, each because nothing depended on it: `TopicHits` on
`ScopeGuardResult` (set, never read), the accessibility layout fact (markup this change did not touch), two
browser-test facts about behaviour that already existed, and a corpus-out-of-scope fact whose one new
assertion moved into the test that already existed. The two handoff facts are one theory with two rows.

Kept on purpose: the two copies of the browser install, because a shared script would change the weekly
job and the test that pins its install for ten lines; and `AbstainedFromCoverage`, because it is the one
typed fact that says a handoff happened rather than a refusal.

Checks after the cut: `TriageGoldenSetTests`, `RetrievalGoldenSetTests`, `KnowledgeIndexTests`,
`TriagePipelineTests`, `ScopeGuardTests`, `TriagePromptBudgetTests`, `AccessibilitySourceTests` and
`BrowserTestOnEveryChangeTests` — 93 passed, 0 failed, 0 skipped. The triage golden set still compares
against its recorded 2026-12-13 entry, and the retrieval set is unchanged.

The full local gate then caught what the cut broke: `MutationTrialTests` failed on the scope guard's trial
list, because a row names a line by number and the lines moved. The guard now keeps the ratio in a named
local (`topicRatio`) so the row that moves the boundary still names one line, and the fifteen rows were
re-resolved: `scripts/mutation-trial.sh --check ... scope-guard.txt` — 15 rows resolved, exit 0;
`scripts/mutation-trials.sh --check` — 10 lists, 159 rows, exit 0.

The second full run failed for a different reason: the suite container has no browser, so the two
`BrowserChatTests` facts skipped, and the gate's skip check turned that into "the live suites must run
against the service database" — a message about the wrong thing. `scripts/verify-all.sh` now installs the
pinned Playwright Chromium into a volume and exports `RMA_BROWSER_PATH`, the same steps `ci.yml` runs, so
the local gate and the runner test the pages alike. Third run: **1,074 passed, 0 skipped, exit 0, "all
requested gates passed"**.

The push ran seven checks; six passed and `build-and-test` failed at the browser install with
`SyntaxError: Invalid or unexpected token`. The step ran `node "$package/node/linux-x64/node"`, which hands
the runner's own Node an ELF binary to compile. Both workflows now call the package's bundled runtime
directly. That is the same mistake the local gate had, and the local gate's version is what the third run
above proved.

The push that fixed it, `10b6d87`, ran all seven checks green: `build-and-test` (browser installed, the
suite ran, and the skip guard passed), `auth-flows`, `runtime-images`, `image-scan`, `restore-drill`,
`release-rehearsal`, `history`. The browser test now drives the customer's pages on every push to `main`,
not only in the weekly job.

## 2026-12-14 — The scope-guard list run again, and the ratio row still kills

`scripts/mutation-trial.sh mutation/trials/scope-guard.txt --log mutation/trials/scope-guard.log`, one mutant
at a time through docker: **15 rows, 15 killed, 0 survived, 0 unchanged, 0 without a verdict**, 1,157 s,
exit 0. Control: `ScopeGuardTests` — 14 passed, 0 failed, 0 skipped.

The row to watch was the ratio, since the guard now keeps the share in a named local. The row rewrites line
129 from `topicRatio >= _options.MinimumTopicTokenRatio` to `topicRatio > _options.MinimumTopicTokenRatio`,
and `A_ratio_exactly_at_the_minimum_is_still_in_scope` fails in 24 s. Killed.

The other fourteen, all killed: the constructor null guards (76, 77), the empty-vocabulary message (94), the
null request (105), four refusal reasons (110 `no-devices-in-session`, 116 `empty-input`, 140
`no-scoped-knowledge`, 157 `no-meaningful-tokens`), `in-scope` (165), the conversation statement emptied with
`Take(0)` (179), the role flipped to `!=` (180), `SkipLast` for `TakeLast` (181), and the two handoff
sentences (210, 211).

This machine is slower than the one the old log came from: the one-time build took 407 s, the first row
127 s, and most rows 24 to 47 s. The list stayed inside its bounds — `TRIAL_TIMEOUT` 600 s a row, the 900 s
stall clock — so no row reported TIMEOUT and none reported UNCHANGED, which is the check that the build
really recompiled each mutant. `git status` after the run shows only the log changed, so every row put
the source file back.

The committed log is the run's own summary line, not a later reconstruction.

The committed logs now add up to 6,111 s (102 minutes), 789 s more than the 5,322 s the 2026-12-07 pass
measured, because this run was slower. `MutationGateTests` reads that total from the logs and requires it in
`scripts/mutation-trials.sh`, `README.md` and `plan.md`; the first pull-request run failed on the old
5,322 s figure, so those three files now state 6,111 s and the measured ceilings sum to about 406 minutes.

## 2026-12-14 — Why the push landed with the checks still pending

Three pushes to `main` printed `Bypassed rule violations for refs/heads/main: 7 of 7 required status checks
are expected` and landed while the seven jobs were running. The workflows are not the cause. `main` carries
classic branch protection with the seven contexts required, and `enforce_admins` was `false` — the switch
GitHub labels "Do not allow bypassing the above settings". The only account with write access is
`bobhuang1`, the repository owner with `admin: true`, so its pushes were exempt from its own rules. There is
no repository ruleset and no organization ruleset on this repo.

`POST /repos/bobhuang1/AIEnabledRMA/branches/main/protection/enforce_admins` turned the switch on. The
endpoint now reads `enabled: true`, with the same seven required contexts, `strict: false` and no required
review. Now no administrator can push a commit that lacks the checks.

The consequence to expect: a direct push to `main` is refused with "Required status check is expected",
because a check can only report once its commit exists. A change goes in through a branch and a pull
request, which pull request #10 already proved on 2026-12-10.

## 2026-12-15 — The follow-up list worked through, with two items set in GitHub

Item 2: `scripts/mutation-totals.sh` sums the totals in `mutation/trials/*.log`, prints each list's total
and ceiling, the pass and the measured ceilings, and checks that `scripts/mutation-trials.sh`, `README.md`
and `plan.md` state the pass. It reads the ceiling factor and floor from the driver, not from a copy.
`MutationGateTests.The_totals_script_prints_the_pass_and_names_a_file_that_does_not_state_it` runs it on
the tree (6,111 s, 102 minutes; ceilings 24,333 s, 406 minutes) and on a temporary copy whose README omits
the figure (exit 1, README named). `MutationGateTests` and `MutationTrialTests`: 87 passed, 0 failed,
0 skipped, in the SDK container.

Item 3 was already done: all five domain shards (`domain-policy`, `domain-operations`, `domain-payment`,
`domain-retention`, `domain-webhooks`) exist, are in the matrix and have budgets in `mutation/baseline.json`.
The comment in `scripts/mutation.sh` that said they were not yet measured, and that a project with no
entry was refused, no longer matches the code. It is not edited in this change, for the reason below.

Item 4: the ranked table in plan §15 read against the tree. Row 1 (push) is done by PR #12, row 6 (no
article covers this) is done by §16, the header names `facd4e2`, and rows 13 to 16 record this session.
The 5,322 s figure in the `MutationGateTests` comment describes the 2026-12-07 pass and stays.

**Found on pull request #13: the nightly mutation gate is red, and was before this change.** Editing
`scripts/mutation.sh` selects every shard (the gate itself is every shard's business), so the pull request
ran all ten and two failed: `domain-scope` and `rag-retrieval`. The nightly runs of 2026-12-11 to
2026-12-14 failed on the same two (with `domain-payment` on 12-11 and 12-12). `domain-scope` recorded 34
mutants and 0 survivors on 2026-12-07; `ScopeGuard.cs` gained the `OnTopic` and ratio code on 2026-12-13,
and the run now finds 47 mutants with 4 survivors: `ScopeGuard.cs:36:42` (true to false), `:126:26`
(conditional false), `:128:15` (division to multiplication) and `:192:19` (false to true). `rag-retrieval`
recorded 153 detected on 2026-12-13; both the nightly and the pull request find 111 detected and 42
survivors, the same set each time (the nightly log of 2026-12-14 and this run agree). The comment fix in
`scripts/mutation.sh` waits until those budgets are re-measured and the shards pass. A comment-only edit
to a shard's own config (`mutation/stryker-<project>.json`) selects only that shard.

Items 8, 9 and 10 are repository and Docker settings, so only the table and this entry record them:

- `main`'s required status checks now have `strict: true`, so a pull request must be up to date with
  `main` before it can merge. `enforce_admins` stays true.
- The merged branch `record-the-scope-guard-run-and-the-bypass-fix` is deleted, and
  `delete_branch_on_merge` is on.
- All 432 dangling Docker volumes were removed (0 left). Docker Desktop was stopped when the session
  began; starting it brought the trial stack containers back up. No attached volume was touched.

Items 1, 5, 6 and 7 still need the owner: a real hostname and mailbox for the trial stack, a model
provider key for an eval run, a Stripe account for the card form, and a host for the release images.

## 2026-12-15 — Both red shards re-measured, and the timing test leaves the filter

The nightly mutation gate was red for `domain-scope` and `rag-retrieval`, against recorded budgets
that did not match either run.

- `domain-scope`: the budget of 34 mutants and 0 survivors was measured on 2026-12-07. `ScopeGuard.cs`
  gained `OnTopic` and the ratio code on 2026-12-13 (`ed6ef77`, `6a87bda`, `5a97c49`), so the run now
  mutates 47 and the four survivors it found (`36:42` true, `126:26` conditional false, `128:15`
  division to multiplication, `192:19` false to true) were real holes in the new code. `ScopeGuardTests`
  gained `Assert.True`/`Assert.False` for `OnTopic` in the existing in-scope and off-topic tests and two
  new tests, `A_topic_word_below_the_ratio_is_still_off_topic` and
  `A_zero_ratio_floor_keeps_a_function_word_question_on_topic`. Two runs under Stryker 5.2.0 each
  measured **47 mutants, 47 detected, 0 surviving, 0 never executed**; `compare` reported the runs agree
  on all 47 mutants. `mutation/baseline.json` now records 47 mutants, 0 survivors, measured 2026-12-15.
- `rag-retrieval`: the budget of 153 mutants and 0 survivors was measured on 2026-12-13 on a slow local
  machine. The timing test `RetrievalCostTests.A_two_thousand_article_index_answers_a_long_query_quickly`
  (`fastest < 200` ms) fails on unmutated code there, and Stryker counted that failing test as killing 149
  mutants; the GitHub runner passes the test at baseline, so the nightly and pull request #13 found 111
  detected and 42 survivors. A local run of the old tree reproduced 153 killed and 0 survivors, with the
  cost test named as killer of 149 mutants. `mutation/stryker-rag-retrieval.json` no longer lists
  `RetrievalCostTests`, and `KnowledgeIndexTests` gained 15 deterministic tests for the uncovered holes
  plus a `categoryHints` parameter on its `Query` helper. The first rerun left 5 survivors; the extra
  one (`260:20`, `Any` to `All` in the scope-token check) showed that the new multi-token test matched
  one token exactly and short-circuited the fuzzy comparison, so the test now uses a longer token
  (`Vertex Widget Pro`) that does not equal the family. Two final runs each measured **153 mutants, 149
  detected, 4 surviving, 0 never executed**; `compare` reported agreement on all 153. The four survivors
  are equivalent (`122:28`, `155:81`, `278:9`, `323:29`) and each has a reason in `mutation/baseline.json`.

The README, plan §15/§16 and `mutation/trials/scope-guard.txt` header now carry the new numbers. The
work is committed on the local branch and not pushed.

### 2026-12-15 (follow-ups)

- **Mutation baseline pre-check.** `scripts/mutation.sh` now runs each shard's own test filter on
  unmutated code before Stryker starts, and fails if that run is red, skips a test, or matches
  nothing. A failing baseline test can no longer be counted as killing every mutant, which is how
  the 2026-12-13 rag-retrieval run reported 149 killed mutants on a slow machine. Pinned by
  `MutationGateTests.Every_shard_runs_its_filter_on_unmutated_code_before_a_mutant`.
- **Retrieval cost test made deterministic.** `RetrievalCostTests` no longer asserts a 200 ms
  wall-clock bound. It counts token lookups through a counting token set and asserts the work for
  2000 articles stays within 20 times the work for 200 articles (and within the linear bound), so
  a slow or shared machine cannot fail it and a quadratic corpus scan still fails it.
- **Nightly failure alert.** `.github/workflows/nightly-alert.yml` runs when any scheduled
  workflow finishes red, opens one issue per workflow (or comments on the open one) with the run
  link and commit, and uses the repository token only. Pinned by `NightlyAlertWorkflowTests`.
- **Hosted-provider eval switch prepared, run still needs a key.** `TriageGoldenSetTests` reads
  `RMA_EVAL_AI_PROVIDER`, `RMA_EVAL_AI_BASE_URL`, `RMA_EVAL_AI_MODEL` and `RMA_EVAL_AI_API_KEY`
  when set, and `scripts/record-measurement.sh` passes `--provider`, `--base-url`, `--model` and
  the key by environment name only. The recorded numbers stay on `example-local`; a hosted run
  waits on the owner's provider key.
- **Stripe Elements card form wired, live test still needs Stripe test keys.** The payment page
  renders Stripe Elements (`js/payment-elements.js`, `PaymentMethodToken` still the posted field)
  when `Payments:Provider=stripe` and `Payments:Stripe:PublishableKey` is set; the CSP allows
  only `js.stripe.com`, `hooks.stripe.com` and `api.stripe.com`. The example env names
  `STRIPE_PUBLISHABLE_KEY`, compose passes it, and Production refuses its placeholder. Pinned by
  `StripeElementsCardFormTests`; the browser run against Stripe test mode waits on the account.
- **`DbAdmin gaps --summary`.** The gap report can now print one line per topic without the
  example statements, plus the same summary sentence, so a whole report fits a ticket. Pinned by
  `KnowledgeGapReportTests.A_summary_report_lists_the_topics_without_the_example_lines`.
- **Owner items documented, not run.** `docs/operations.md` now carries the trial-launch checklist
  (hostname, mailbox, TLS), the registry and key-rotation prerequisites, and the corpus re-review
  sign-off. These wait on a real hostname/mailbox, a registry and second host, and a named
  reviewer, which only the owner can supply.

### 2026-12-16 (follow-ups)

- **Mutation trials run as the checkout user on Linux.** `scripts/mutation-trial.sh` now passes the
  host UID/GID to its containers and mounts the NuGet cache at `/nuget` (with `HOME=/tmp`), so a
  mutant build no longer leaves root-owned files that the host-side restore cannot overwrite. Pinned
  by `MutationTrialTests.The_containers_write_build_output_as_the_checkout_user_on_linux`.
- **Nightly alerts and the schedule watchdog.** `.github/workflows/nightly-alert.yml` now calls
  `scripts/nightly-alert.sh`: a failed scheduled run opens or comments on one issue, a success closes
  it, and the daily 07:17 UTC watchdog opens an issue when a scheduled workflow has no recent
  successful run. It uses only `github.token`, `contents: read`, `actions: read` and `issues: write`.
  `NightlyAlertWorkflowTests` runs the failure, recovery and watchdog paths against a local GitHub
  API stub.
- **Host-side backup alerts.** `deploy/rma-backup.service` and the new
  `deploy/rma-backup-freshness.service` carry `OnFailure=rma-alert@%n.service`;
  `deploy/rma-alert@.service` runs `scripts/alert-webhook.sh`, which sends an Alertmanager-shaped
  alert to the https receiver in `/etc/aienabledrma/alert.env`. The freshness timer checks the newest
  encrypted object at the destination against `BACKUP_MAX_AGE_HOURS` (default 26). Pinned by
  `BackupAlertTests`.
- **Stripe Elements browser test.** `BrowserChatTests` now drives the card form with a local
  `js.stripe.com` stub and a local PaymentIntents stub: the real `payment-elements.js` mounts the card
  element, fills the hidden `PaymentMethodToken`, the server sends the deposit to the stub, and the
  review page shows `69.00 USD`. No Stripe account is needed for the test; the live test-mode run
  still waits on the owner's keys and webhook registration.
- **Hosted-provider eval stub test.** `HostedProviderEvalTests` builds the same `EvalPipeline` with
  `RMA_EVAL_AI_PROVIDER=openai-compatible` and a local `/v1/chat/completions` stub, and asserts the
  bearer key, model name and a non-fallback verdict. The real-provider measurement still waits on the
  owner's key.
- **Trial preflight and local HTTPS proxy test.** `scripts/trial-preflight.sh` checks required values,
  placeholders, hostnames, mailbox, https endpoints, Stripe publishable-key prefix, alert receiver,
  DNS and `verify-compose.sh`. `scripts/verify-proxy.sh` runs the committed `deploy/Caddyfile` with
  Caddy's internal CA and two local upstream stubs, then verifies HTTPS requests for `localhost` and
  `mcp.localhost` through Caddy's root certificate. CI runs it after `verify-alerts.sh`. Pinned by
  `TrialPreflightTests`.
- **Documentation corrected.** README, `docs/operations.md`, `plan.md` and the Stripe test comments no
  longer say the Elements card form is missing or needs a CSP change. The backup install commands now
  include the freshness timer and the alert template/env.
- **Mutation gate dispatches.** `mutation` workflow run `49850484711` ran on `main` at
  `b7ab18c` for `domain-scope` and `rag-retrieval` after the failed runs on `f64b1f5`; both named
  shard jobs completed successfully and the other shard jobs were marked not named by the dispatch.
- **Still owner-blocked:** Stripe test-mode run/keys/webhook (item 9), real hosted-provider eval run
  (item 10), real trial hostname/mailbox/DNS/TLS (item 11), signed corpus review (item 12), real
  Dataverse CRM import (item 13), and registry push/second-host key rotation (item 14). The exact
  values and Linux commands for each are in the "Owner handover" section of `docs/operations.md`.

### 2026-12-19 (owner handover)

- **Owner handover notes.** `docs/operations.md` now has an "Owner handover" section for the six
  open checks. It lists the exact hostname, mailbox, credential, field-list and DNS/TLS inputs each
  one needs, notes that no real value is stored in the tree, and gives the Linux commands and
  proofs to close each check: trial preflight and certificate check, Stripe test keys and webhook,
  hosted eval through `scripts/record-measurement.sh`, Dataverse wiring and approval, signed
  corpus review, and registry push plus second-host key rotation. The follow-up entry below wires
  `DbAdmin kb-cases --dataverse`.

### 2026-12-19 (owner handover follow-up and local drills)

- **Owner checklist and request.** `scripts/owner-checklist.sh` reports the six open checks with the
  first missing value and one copyable command each. The "Owner handover" section of
  `docs/operations.md` now starts with a status table and links a copyable
  [`docs/owner-request.md`](docs/owner-request.md); `README.md` links both and the launch checklist.
  Stale `eval.yml`/`RMA_EVAL_ENABLED` wording in `progress.md` now points to
  `scripts/record-measurement.sh`.
- **Work moved forward.** `DbAdmin kb-cases` accepts `--dataverse` or `--file`;
  `src/AIEnabledRma.Rag/Cases/DataverseClient.cs` adds validated options and a cached
  client-credentials token provider, and compose passes `DATAVERSE_*` to the `migrate` service.
  `scripts/push-images.sh` builds/tags/pushes the four images, `deploy/compose.registry.yml` is the
  pull override, and `scripts/corpus-sign.sh` validates a named reviewer and signs the corpus.
  Local proof helpers: `scripts/fake-stripe-webhook.sh`, `scripts/rehearse-key-rotation.sh` and
  `scripts/local-owner-drill.sh`. The launch checklist is in `docs/operations.md`; the alert route
  proof now says to run on every host before launch.
- **Finding fixed.** The key-rotation drill exposed that the one-shot `migrate` service did not
  receive the Stripe provider values even though DbAdmin registers the payment gateway at startup;
  compose now passes `Payments__Provider` and the Stripe secret/webhook keys to `migrate`.
- **Evidence.** Build with `-warnaserror` clean; focused tests passed (DataverseClientTests,
  KbMarkReviewedTests, CaseIngestionTests, OperationsRunbookTests, ExampleSettingsTests,
  TrialPreflightTests, PlanDocumentTests, ProductionPackReadinessTests: 61; OwnerHandoverTests +
  OperationsRunbookTests: 14; final focused set after the compose fix: 20). `scripts/verify-proxy.sh`
  passed. A local Caddy receiver answered HTTP 200 to a signed
  `payment_intent.payment_failed` event from `scripts/fake-stripe-webhook.sh`.
  `scripts/rehearse-key-rotation.sh` passed: synthetic pack build, migrate, initial web/mcp health,
  rotated `RMA_OPERATIONS_KEY` new key 200 and old key 404, rotated `POSTGRES_PASSWORD` old refused
  and new accepted, rotated `MCP_AUDIT_HASH_KEY` with mcp healthy. `scripts/with-age.sh
  scripts/restore-drill.sh` passed all checks in 192 s on this Windows/Docker host (staging mode
  note only, because chmod does not restrict on MINGW). `scripts/release-rehearsal.sh` passed all
  checks in 625 s: two deploys of one commit, kept first-release images, two rollbacks, and
  `/health/ready` 200 after rollback. It also needed `SKIP_PRE_MIGRATION_BACKUP=1` in its synthetic
  deploy, because `prod-up.sh` now takes a pre-migration backup and the rehearsal env has no
  backup destination; the backup path stays covered by the restore drill.

### 2026-12-19 (corpus signing on Docker Compose hosts)

- **Corpus signing without the .NET SDK.** `scripts/corpus-sign.sh` now runs `DbAdmin kb-mark-reviewed`
  in the pack's one-shot `migrate` service through Docker Compose by default (`--profile ops run
  --rm`, corpus mounted at `/corpus`, host UID/GID for write access). `--env-file` selects the pack
  env file (default `PROD_ENV_FILE` or `prod.env`). The dry run and `--apply` behavior stay: dry run lists commands, `--apply` marks every
  article and rewrites `REVIEWED.sha256`. `scripts/owner-checklist.sh` check 4 and the runbook
  ("Signed corpus review", article review note, owner request) now show the helper and state that
  the host needs Docker Compose but no .NET SDK.
- **Evidence.** Build with `-warnaserror` clean; OwnerHandoverTests (including an `--apply` test
  through a fake `docker` that records the compose arguments), OperationsRunbookTests and
  KbMarkReviewedTests: 23 passed. No real compose container was started for signing.

### 2026-12-19 (fresh-eyes review follow-up)

- **Dataverse base URL wired.** `DataverseOptions.ApiBaseUrl` owns the organisation API base, and
  `DbAdmin kb-cases --dataverse` sets `HttpClient.BaseAddress` from it before creating the source.
  `DataverseClientTests` pins both the value and the wiring.
- **Owner checklist wording and commands.** It now reports `SET` values rather than `READY` proofs,
  says a set value is not a passed proof, requires `pk_test_` for the test-mode publishable key,
  and its ready commands source the env file where they use its variables.
- **Docs and script trim.** Removed the older duplicate "Trial launch", "Release images from a
  registry" and "Corpus re-review sign-off" sections in favour of the Owner handover checks;
  corrected the alert env mode, alert test unit and the registry/pull-host note. Removed the fake
  `docker` wrapper from `scripts/rehearse-key-rotation.sh` and the unused `RMA_WEB_HOST` note from
  `scripts/fake-stripe-webhook.sh`.
- **Evidence.** Build with `-warnaserror` clean; OwnerHandoverTests, OperationsRunbookTests,
  KbMarkReviewedTests, DataverseClientTests, CaseIngestionTests, AlertRoutingTests,
  PrometheusAlertTests and TrialPreflightTests: 56 passed. `scripts/rehearse-key-rotation.sh`
  passed all checks after the wrapper removal.

### 2026-12-19 (full suite gate)

- **Gate passed.** `scripts/verify-all.sh suite` on this branch: **1301 passed, 0 skipped, 0 failed**;
  EF model check clean and dependency audit clean (`all requested gates passed`). It ran against the
  throwaway PostgreSQL and browser volume in 1087 s (18 m 7 s) wall clock; the test run itself took
  12.47 min.

### 2026-12-20 (corpus signing proof through Compose)

- **Real Compose proof.** `scripts/corpus-sign.sh --apply` ran against a throwaway Compose project
  (`rma-corpus-sign-drill`) with a temporary corpus copy, a temporary env file, and the current
  `migrate` image built from this working tree. The Compose `migrate` containers updated all 19
  articles and rewrote `REVIEWED.sha256` with 19 lines; `scripts/corpus-review.sh` reported 19 ok,
  0 changed, 0 new, 0 missing, 0 stale, and 0 malformed. The repository corpus and manifest stayed
  unchanged, and the running `aienabledrma-prod` containers kept the same IDs and status. The proof
  used `MSYS_NO_PATHCONV=1` and a Windows-style env-file path on this Git Bash host. The temporary
  stack, image, and files were removed.

### 2026-12-20 (local rehearsal drills and handover split)

- **Corpus signing inside the local drill.** `scripts/local-owner-drill.sh` now signs a temporary
  corpus copy through the Compose `migrate` service and checks it with `scripts/corpus-review.sh`;
  `--skip-corpus` leaves it out. `scripts/corpus-sign.sh` converts paths for Git Bash and passes
  `MSYS_NO_PATHCONV=1` and `--no-deps` to Compose. The temporary corpus project is removed before
  key rotation so it releases the fixed network; the first quick run failed on that overlap and
  the second passed all requested local owner drill checks (`--skip-pack --skip-restore`).
- **Three extra local drills.** `scripts/rehearse-local-registry.sh` pushes the four images to a
  throwaway local registry and pulls them through `deploy/compose.registry.yml`.
  `scripts/rehearse-dataverse.sh` runs `migrate kb-cases --dataverse --report` against a fake
  Dataverse token and incidents endpoint. `scripts/rehearse-stripe-api.sh` points
  `reconcile-payments` and `audit-payments` at a fake Stripe PaymentIntents endpoint. All three use
  throwaway Compose projects and clean up. `docker-compose.prod.yml` passes
  `DATAVERSE_AUTHORITY_BASE_URL`, `DATAVERSE_ALLOW_LOCAL` and `STRIPE_API_BASE_URL`; DbAdmin
  refuses `DATAVERSE_ALLOW_LOCAL` in Production and the fake drills run in Development.
- **Evidence.** Real `rehearse-dataverse.sh` passed (`all fake Dataverse rehearsal checks passed`);
  real `rehearse-stripe-api.sh` passed (`all fake Stripe API rehearsal checks passed`);
  real `rehearse-local-registry.sh` passed (registry tags, pull through the override, revision
  label and compose resolution); after fixing its image-cleanup loop it passed again and left no
  registry container, images or network. Focused build with `-warnaserror` clean; focused tests
  (LocalRehearsalTests, OwnerHandoverTests, OperationsRunbookTests, DataverseClientTests,
  ExampleSettingsTests): 36 passed, 0 failed.
- **Audit and branch split.** The handover work moves to its own `owner-handover` branch in
  separate commits for owner configuration, helper scripts and drills, the registry cleanup fix,
  and evidence.

### 2026-12-20 (Dataverse authority allowlist and full suite gate)

- **Production authority rule.** Production now accepts only `https://login.microsoftonline.com`
  for `DATAVERSE_AUTHORITY_BASE_URL`, unless the host is in the new
  `DATAVERSE_AUTHORITY_HOST_ALLOWLIST`. `DATAVERSE_ALLOW_LOCAL=true` still lets the local drill
  use the fake endpoint. DbAdmin, Compose and `deploy/prod.env.example` pass the allowlist.
- **Full suite gate.** `scripts/verify-all.sh suite` passed on `owner-handover` after the change:
  1311 passed, 0 skipped, 0 failed, 1153 s. Before the gate, focused tests passed (41 passed,
  0 failed) and `scripts/rehearse-dataverse.sh` passed.

### 2026-12-20 (fresh-eyes review of owner handover)

- **Cut unused paths.** Removed the `DBADMIN_CMD` branch from `scripts/corpus-sign.sh` (Compose
  is the only path), removed `--secret` from `scripts/fake-stripe-webhook.sh` (the secret comes
  from `STRIPE_WEBHOOK_SECRET` only), trimmed the fake webhook to the payment-failed payload and
  the record-only branch, and fixed `scripts/owner-checklist.sh --help` to exit 0.
- **Shared rehearsal setup.** `scripts/rehearsal-lib.sh` now writes the synthetic env file and
  builds/starts the throwaway database for the three extra drills. Their project names include
  the shell PID, so concurrent runs cannot remove each other's resources. Fixed the duplicated
  Dataverse sentence in `docs/operations.md`.
- **Evidence.** Focused build with `-warnaserror` clean; focused tests (LocalRehearsalTests,
  OwnerHandoverTests, OperationsRunbookTests, DataverseClientTests, ExampleSettingsTests):
  41 passed, 0 failed. `rehearse-dataverse.sh`, `rehearse-stripe-api.sh` and
  `rehearse-local-registry.sh` passed. `local-owner-drill.sh --skip-pack --skip-restore` passed.
  The local owner drill must run without `MSYS2_ARG_CONV_EXCL='*'` exported, because
  `verify-proxy.sh` needs Git Bash path conversion for `docker cp`.

### 2026-12-20 (full suite gate after rehearsal refactor)

- **Full suite gate.** `scripts/verify-all.sh suite` passed on `owner-handover` after the rehearsal
  refactor and review cuts: 1311 passed, 0 skipped, 0 failed, 1058 s.

### 2026-12-20 (full suite gate after validation helper sharing)

- **Full suite gate.** `scripts/verify-all.sh suite` passed on `owner-handover` after sharing the
  validation rules in `scripts/validation-lib.sh`: 1311 passed, 0 skipped, 0 failed, 990 s. A second
  gate run after the record-only `progress.md` update passed the same way: 1311 passed, 0 skipped,
  0 failed, 1009 s.

### 2026-12-20 (owner handover brainstorm pass)

- **Shared drill helpers.** `scripts/rehearsal-lib.sh` now owns `hostpath`, `rehearsal_check_tools`,
  `rehearsal_wait_for_http` and an optional env-file target for `rehearsal_write_env`, and it runs a
  script's extra cleanup after `compose down`. `scripts/local-owner-drill.sh` sources the library
  and no longer defines its own path helpers; `scripts/rehearse-key-rotation.sh` uses the shared
  init, env writer, cleanup, compose and finish helpers and has a PID-suffixed project name.
- **Shared test helpers.** New `tests/AIEnabledRma.Tests/TestRepo.cs` owns `RepositoryRoot`,
  `RepositoryText`, `Script`, `CopyDirectory`, `CountOccurrences`, `MakeExecutable` and `RunScript`.
  `OwnerHandoverTests`, `LocalRehearsalTests`, `TrialPreflightTests` and `DataverseClientTests` use
  it instead of local copies.
- **Real Dataverse validation in the checklist.** `DbAdmin validate-dataverse` checks the
  `DATAVERSE_*` settings offline through `DataverseOptions.Validate()` and shares the setting
  reader with `kb-cases`. `scripts/owner-checklist.sh` check 5 calls it in the built `migrate`
  image, lists every missing value for each check in order, and no longer prints `first missing`.
- **Reliable proxy wait.** `scripts/verify-proxy.sh` waits for the published HTTPS port before
  copying the root certificate, retries the copy with the last `docker cp` error in the failure
  message, and converts the certificate path for Docker and curl. It passed normally and with
  `MSYS2_ARG_CONV_EXCL='*'` set.
- **Owner request and status view.** `docs/owner-request.md` now links each check to its section
  in `docs/operations.md` instead of repeating values. New `scripts/handover-status.sh` lists the
  six open owner checks and the latest recorded pass for each local drill in `progress.md`.
- **Evidence.** Focused build with `-warnaserror` clean; focused tests (OwnerHandoverTests,
  TrialPreflightTests, LocalRehearsalTests, OperationsRunbookTests, ExampleSettingsTests,
  HostedProviderEvalTests, DataverseClientTests): 50 passed, 0 failed. `scripts/rehearse-key-rotation.sh`
  passed and cleaned up; `scripts/local-owner-drill.sh --skip-pack --skip-restore` passed with
  `scripts/verify-proxy.sh`, `scripts/corpus-sign.sh` signing 19 articles in a temporary copy, and
  the key rotation rehearsal, then cleaned up; `scripts/rehearse-local-registry.sh` passed and
  cleaned up. Direct `DbAdmin validate-dataverse` runs exited 0 for valid Production settings and
  1 for an http `DATAVERSE_BASE_URL`.
- **Fresh-eyes review.** Cut the dead trial-preflight fallback in `scripts/owner-checklist.sh`, the
  unused bash check in `scripts/local-owner-drill.sh`, the repeated authority parse and duplicate
  user-info check in `DataverseOptions.Validate()`, and the `proof`/`ok` alternatives in
  `scripts/handover-status.sh` (every drill entry says `passed`). Fixed the stale
  `scripts/fake-stripe-webhook.sh` examples and the handover status row in the launch checklist.
  Focused tests: 50 passed, 0 failed; `scripts/local-owner-drill.sh --skip-pack --skip-restore`
  passed and cleaned up.
- **Gate:** `suite` 1314 passed, 0 skipped, 0 failed, all gates passed, 2004 s (xUnit 23.77 min);
  the dependency audit is clean. The first run was stalled by a runner restart and ended with 1312
  passed and 2 `WebWizardTests` timed out on canceled requests; the rerun passed both in 5 s and
  1 s, so the failures came from the stall, not from the code. A second run on the same tree
  passed cleanly: `suite` 1314 passed, 0 skipped, 0 failed, all gates passed, 1206 s (xUnit
  11.98 min); the dependency audit is clean.

### 2026-12-20 (handover status, checklist and second-host pass)

- **Status shows the real state.** `scripts/owner-checklist.sh --state` prints one line per check,
  `<number> SET|OPEN`, and `scripts/handover-status.sh` reads it for the env file (`--env-file`,
  default `prod.env`). Each owner check now shows `(values set)`, `(values missing)` or `closed`
  with the heading that recorded it. A check closes when a `progress.md` entry says
  `Owner check <n> closed`, and the runbook gives the entry format.
- **One check at a time.** `scripts/owner-checklist.sh --only <n>` runs and prints only check n;
  for check 2 it prints the note that check 1 comes first. A bad number exits 2.
- **Generic runbook links test.** `OwnerHandoverTests` reads every `operations.md#...` link in
  `docs/*.md` and `README.md` and fails when no heading produces that anchor. The owner-request
  test now takes the six section anchors from the runbook headings instead of a hardcoded list.
- **One command for all local drills.** `scripts/local-owner-drill.sh` now runs
  `scripts/rehearse-local-registry.sh`, `scripts/rehearse-dataverse.sh` and
  `scripts/rehearse-stripe-api.sh` after the key-rotation rehearsal; `--skip-extra` leaves them
  out.
- **Second-host rotation proof.** `scripts/rehearse-local-registry.sh` starts a second pack from
  the pulled registry images, applies migrations and proves a rotated `RMA_OPERATIONS_KEY`: the new
  key answers 200 on `/metrics` and the old key 404. The shared `rehearsal_http_status` and
  `rehearsal_wait_web_ready` helpers now live in `scripts/rehearsal-lib.sh` and serve both drills.
- **Evidence.** Focused build with `-warnaserror` clean; focused tests (OwnerHandoverTests,
  TrialPreflightTests, LocalRehearsalTests, OperationsRunbookTests, ExampleSettingsTests,
  HostedProviderEvalTests, DataverseClientTests): 54 passed, 0 failed. `scripts/rehearse-local-registry.sh`
  passed and cleaned up; `scripts/local-owner-drill.sh --skip-pack --skip-restore`   passed with
  `scripts/verify-proxy.sh`, `scripts/rehearse-key-rotation.sh`, the local registry, fake Dataverse
  and fake Stripe API rehearsals, then cleaned up.

### 2026-12-21 (fresh-eyes review of handover changes)

- `scripts/handover-status.sh` now ends a `###` entry body at the next level 1 to 3 heading, so a
  later `##` section cannot close a check or credit a drill by leak. It counts values set only for
  open checks. The runbook says the closed record needs a `###` entry.
- `scripts/owner-checklist.sh` builds the selected check list once, instead of repeating the
  `--only` guard in three loops.
- Tests: the status test asserts the `(values missing)` suffix in one loop, and its progress fixture
  has a later `##` section to guard the heading boundary. Removed a stale `first missing` check.
- Evidence: `bash -n` on the changed shell scripts is clean; focused build with `-warnaserror`
  clean; focused tests (OwnerHandoverTests, LocalRehearsalTests, OperationsRunbookTests): 25
  passed, 0 failed. `scripts/handover-status.sh --env-file deploy/prod.env.example` prints six open
  checks and 9 of 9 local drills with a recorded pass.

### 2026-12-21 (owner-handover suite gate after status and drill changes)

- **Gate:** `scripts/verify-all.sh suite` exited 0 on the current owner-handover working tree:
  1318 passed, 0 skipped, 0 failed, all requested gates passed. xUnit time 15.87 min (952 s); wall
  time 1960 s (32 min 40 s); solution build 6 min 19 s; the dependency audit is clean. No failure
  needed a fix. Log: `/tmp/rma-suite-final.log`.

### 2026-12-21 (handover follow-ups: live state, preflight, docs guards, gate log, alert route)

- **Runbook state follows real state.** The Owner handover section no longer says six checks are
  still open and its table has no hardcoded State column; it names `scripts/handover-status.sh` as
  the source of the current state. A test keeps hardcoded state out of the section.
- **Second-host preflight and copyable steps.** Check 6 now has a "Second-host preflight" block
  that runs `scripts/trial-preflight.sh prod.env` and checks the registry override, then copyable
  commands for all five rotations with the old key kept for the 200/404 proof.
- **Ready progress entry.** `scripts/owner-checklist.sh --only <n>` prints a ready `### <date>
  (owner check <n> closed)` entry when check n has its values set; the full run points to it.
- **Docs link and script guards.** `OwnerHandoverTests` now checks every relative link in
  `docs/*.md` and `README.md` points at a file and heading, and every `scripts/*.sh` the docs name
  exists. The new guard found a dead `#security-model` anchor in `README.md`; it now points at
  `#security-model-of-the-wizard`.
- **Drill list guard.** A test reads the drills array from `scripts/handover-status.sh` and fails
  when a listed script is missing, a `scripts/rehearse-*.sh` is not listed, or a listed drill is
  not run by `scripts/local-owner-drill.sh`. The status test reads the same list.
- **Gate wall time and log path.** `scripts/verify-all.sh` copies its output through `tee` to
  `VERIFY_ALL_LOG` (default a new file under `artifacts/`) and prints `wall time: <n> s; log: <path>` on pass
  and fail. `docs/mcp.md` names the variable.
- **Local alert-route proof.** `scripts/local-owner-drill.sh` now posts a systemd failure alert
  with `scripts/alert-webhook.sh rma-backup.service` to its local receiver and checks the
  receiver log for the POST to `/alerts/rma`, without an owner account.
- **Evidence.** `bash -n` clean on the changed scripts; focused build with `-warnaserror` clean;
  focused tests (OwnerHandoverTests, LocalRehearsalTests, OperationsRunbookTests, GateScriptTests):
  47 passed, 0 failed. `scripts/local-owner-drill.sh --skip-pack --skip-restore --skip-corpus
  --skip-extra` passed the proxy, signed Stripe event and alert-route checks, then exceeded the
  280 s tool timeout in the key-rotation rehearsal and was stopped; its leftover receiver
  container was removed. `VERIFY_ALL_LOG=/tmp/verify-all-test.log ./scripts/verify-all.sh bogus`
  exited 1, printed `wall time: 1 s; log: /tmp/verify-all-test.log`, and wrote the output to the
  log. The full suite gate was not run for these follow-ups.

### 2026-12-21 (fresh-eyes review of handover follow-ups)

- **Cuts.** `scripts/owner-checklist.sh` now always prints the `--only` progress-entry hint (it was
  missing when all six checks had values set). Check 6 preflight drops `git log` and
  `docker compose version`; `scripts/verify-all.sh` no longer converts a relative log path. Tests
  lost brittle wording and internal-line checks, and the check 6 test reads the step comments.
  Fixed paragraph wraps in `docs/operations.md` and `README.md`.
- **Evidence.** `bash -n` clean; `scripts/verify-all.sh bogus` exited 1 and printed wall time and
  log path; focused build with `-warnaserror` clean; focused tests (OwnerHandoverTests,
  LocalRehearsalTests, OperationsRunbookTests, GateScriptTests): 47 passed, 0 failed.

### 2026-12-21 (full suite gate for handover follow-ups)

- **Gate:** `scripts/verify-all.sh suite` exited 0 on the current owner-handover working tree:
  1324 passed, 0 skipped, 0 failed, all requested gates passed. xUnit time 31.74 min (1905 s);
  wall time 3365 s (56 min 5 s); the dependency audit is clean. No failure needed a fix.
  Log: `/tmp/rma-suite-followups.log`.

### 2026-12-21 (handover follow-up ideas)

- **Owner check 1.** Still blocked on real owner values; nothing was fabricated or recorded.
- **Scheduled local rehearsals.** New `.github/workflows/local-rehearsals-scheduled.yml` runs
  `scripts/local-owner-drill.sh --skip-pack --skip-restore` weekly (Wednesdays 05:17 UTC) and on
  demand. `nightly-alert` watches it with the other scheduled workflows; the watchdog allows 192
  hours.
- **Gate logs under `artifacts/`.** `scripts/verify-all.sh` now writes its default log under
  `artifacts/` (ignored by git); `VERIFY_ALL_LOG` still overrides it. `docs/mcp.md` follows.
- **Close helper.** New `scripts/close-owner-check.sh <n> --proof "<text>"` appends a valid
  `(owner check <n> closed)` entry to `progress.md` and checks that `scripts/handover-status.sh`
  lists the check as closed. `scripts/owner-checklist.sh --only` names the helper.
- **Second-host preflight.** New `scripts/second-host-preflight.sh` checks `RMA_IMAGE_REGISTRY`,
  `RMA_IMAGE_TAG`, the trial preflight and the registry override resolve. Check 6 names it.
- **Stale passes and strict mode.** `scripts/handover-status.sh` marks passes older than 30 days
  as stale (`--max-age-days <n>`, `--today <date>`) and `--strict` exits 1 while a check is open,
  a drill has no record or a pass is stale.
- **Ready drill entry.** `scripts/local-owner-drill.sh` prints a ready `progress.md` entry on
  success.
- **Evidence.** `bash -n scripts/*.sh` and `git diff --check` clean; focused build with
  `-warnaserror` clean; focused tests (OwnerHandoverTests, LocalRehearsalTests,
  OperationsRunbookTests, GateScriptTests, NightlyAlertWorkflowTests): 56 passed, 0 failed,
  0 skipped. `scripts/verify-all.sh bogus` exited 1 and wrote its default log under
  `artifacts/`. The full suite gate and the local-owner drill were not rerun for this pass.

### 2026-12-21 (fresh-eyes review of handover follow-ups, second pass)

- **Cuts.** `scripts/handover-status.sh` lost `--today` and `--max-age-days`; the stale limit is a
  fixed 30 days. `scripts/close-owner-check.sh` lost `--date` and the `--check` alias. The duplicate
  manual preflight block is gone from the "Second-host preflight" section of `docs/operations.md`.
  Tests now build dates from the real UTC date. Fixed the `restore-drill-scheduled` indent in
  `.github/workflows/nightly-alert.yml`.
- **Evidence.** `bash -n` and `git diff --check` clean; focused build with `-warnaserror` clean;
  focused tests (OwnerHandoverTests, LocalRehearsalTests, OperationsRunbookTests, GateScriptTests,
  NightlyAlertWorkflowTests): 56 passed, 0 failed, 0 skipped.
- **Full suite gate attempts.** Both stopped with Docker's `error waiting for container: unexpected
  EOF` while the engine returned 500 errors: 855 passed then 440 passed, 0 failed. Logs:
  `artifacts/verify-all-20261221T185252Z-703927.log` (5388 s) and
  `artifacts/verify-all-20261221T202425Z-755790.log` (3499 s). A full run on the final tree is open.

### 2026-12-22 (full suite gate on the review tree)

- **Gate:** `scripts/verify-all.sh suite` exited 0 on the current working tree: 1328 passed,
  0 skipped, 0 failed, all requested gates passed. The dependency audit is clean. No failure
  needed a fix. Wall time 1968 s (32 min 48 s). It replaces the two Docker-failed attempts above.
  Log: `artifacts/verify-all-20261222T004540Z-762873.log`.

### 2026-12-22 (handover review fixes and local drill pass)

- **Review fixes.** `scripts/handover-lib.sh` holds the one drill list and the `progress.md`
  heading rules. `scripts/handover-status.sh` counts a drill pass only when the drill name and
  `passed` are in the same sentence without a failure word, and marks a heading with no valid date
  or a future date as stale. `scripts/close-owner-check.sh` reads `--proof -` from stdin and
  checks the entry on a temporary copy before it changes `progress.md`.
  `scripts/owner-checklist.sh` uses the UTC date, lists the articles that still name `docs-team`
  for check 4, and prints the closing proof command and what to look for with `--only`.
  `scripts/second-host-preflight.sh` rejects a trailing or empty registry path part. The rotation
  steps in `docs/operations.md` pipe the `ALTER ROLE` SQL to `psql` on stdin, so the password is
  not in a command line and a pasted block does not stall. The scheduled
  workflow comment ties the weekly cron to the 192-hour watchdog and records the measured drill
  wall time.
- **Tests.** `OwnerHandoverTests` runs `handover-status.sh` on a temp file for the false-credit,
  undated, future and partial-run cases, runs `second-host-preflight.sh` on bad registry paths,
  and covers the stdin proof and the check 4 article list. Source-string tests were cut from
  `OwnerHandoverTests` and `LocalRehearsalTests` where the scripts can run. The drill list guard
  reads `scripts/handover-lib.sh`.
- **Evidence.** `bash -n scripts/*.sh` clean; focused build with `-warnaserror` clean; focused tests
  (OwnerHandoverTests, LocalRehearsalTests, OperationsRunbookTests, GateScriptTests,
  NightlyAlertWorkflowTests): 58 passed, 0 failed, 0 skipped.
  `scripts/local-owner-drill.sh --skip-pack --skip-restore` passed: all requested local owner
  drill checks passed (wall 954 s, rc 0). `scripts/handover-status.sh --env-file
  deploy/prod.env.example` shows 9 of 9 local drills with a recorded pass. The full suite gate was
  not rerun for this pass.

### 2026-12-22 (fresh-eyes review of handover review fixes)

- **Cuts.** `scripts/handover-lib.sh` has one closing-heading helper that takes the check number
  instead of a generic needle and pattern. `scripts/close-owner-check.sh` drops the status check
  after the append; the temporary-copy check already proves the entry. `scripts/owner-checklist.sh`
  no longer stores a proof copy for checks 2, 3 and 5 that equals the command; `--only` falls back
  to the command. The rotation blocks in `docs/operations.md` read the new database password with
  `sed` into a lowercase shell variable and pipe the SQL to `psql` on stdin, so the password is not
  exported or put in a command line. Tests cover the heredoc form and reject `psql -c`.
- **Evidence.** `bash -n scripts/*.sh` and the heredoc snippet clean; focused build with
  `-warnaserror` clean; focused tests (OwnerHandoverTests, LocalRehearsalTests,
  OperationsRunbookTests, GateScriptTests, NightlyAlertWorkflowTests): 58 passed, 0 failed,
  0 skipped. The full suite gate was not rerun for this pass.

### 2026-12-22 (handover brainstorm: safe close, fast status, weekly record)

- **Safe close.** `scripts/close-owner-check.sh` refuses a proof that looks like a key, token or
  long value (`sk_`, `whsec_`, `Bearer`, `TOKEN=`, 32 or more hex characters, 40 or more base64
  characters) and folds line breaks onto one line. It checks the entry with
  `scripts/handover-status.sh --closed-only`, so it no longer runs `scripts/owner-checklist.sh`
  twice. `--env-file` is gone from the close helper.
- **Fast status.** `scripts/handover-status.sh` adds `--fast` (value shapes only: no corpus review
  or Dataverse validator) and `--closed-only` (closed or open record only). The default stays the
  full check.
- **Workflow record.** `scripts/local-owner-drill.sh` prints one `passed` line for each drill it
  ran. The weekly `local-rehearsals-scheduled` workflow writes that ready entry into the run
  summary; a person pastes it into `progress.md` because the workflow has read-only permission.
  `progress.md` keeps older drill records as history; a pass turns stale 30 days after its heading
  date and a new pasted entry refreshes it.
- **Registry and request.** `scripts/second-host-preflight.sh` rejects `.` and `..` path parts,
  uppercase repository parts and a registry with no path. `docs/owner-request.md` has a neutral
  title and points to `scripts/handover-status.sh` for current state.
- **Evidence.** `bash -n scripts/*.sh` clean; focused build with `-warnaserror` clean; focused tests
  (OwnerHandoverTests, LocalRehearsalTests, OperationsRunbookTests, GateScriptTests,
  NightlyAlertWorkflowTests): 60 passed, 0 failed, 0 skipped. `scripts/verify-all.sh suite` exited
  0 on the current tree: 1332 passed, 0 skipped, 0 failed, audit clean, wall time 975 s (16 min
  15 s). Log: `artifacts/verify-all-20261222T032659Z-814870.log`.

### 2026-12-22 (fresh-eyes review of the handover follow-up commits)

- **Cuts.** `scripts/second-host-preflight.sh` checks the registry path with one regular
  expression that rejects empty, `.`, `..` and uppercase parts, instead of a regex plus an IFS
  loop. The stale `registry_is_valid` special cases for the host stay.
- **Pass rule.** `scripts/handover-lib.sh` treats `not pass` like `not passed`, so a sentence such
  as "passed the first step but did not pass the last" does not count as a drill pass.
- **Tests.** `LocalRehearsalTests` again checks that the extra rehearsals use throwaway projects
  and fake endpoints, and that the temporary corpus project releases its fixed network before
  key rotation starts. The stale/strict test reads the drill count instead of hard-coding 9.
  `progress.md` has the missing blank line between two entries.
- **Evidence.** `bash -n scripts/*.sh` clean; focused build with `-warnaserror` clean; focused tests
  (OwnerHandoverTests, LocalRehearsalTests, OperationsRunbookTests, GateScriptTests,
  NightlyAlertWorkflowTests): 61 passed, 0 failed, 0 skipped. The full suite gate was not rerun
  for this pass.

### 2026-12-22 (owner request wording follows real state)

- **Owner request.** `docs/owner-request.md` no longer says "open items": the reply checklist now
  asks the owner to answer every check that `scripts/handover-status.sh` lists as open. The test
  rejects "open items" and requires that wording. All six checks are currently open and no check
  is closed in `progress.md`.
- **Evidence.** Focused build with `-warnaserror` clean;   `OwnerHandoverTests`: 26 passed, 0 failed,
  0 skipped. The full suite gate was not rerun for this pass.

### 2026-12-22 (full suite gate on the review tree)

- **Gate:** `scripts/verify-all.sh suite` exited 0 on the current tree (`9c82b2a`): **1333 tests
  passed, 0 failed, 0 skipped**; the dependency audit is clean. Wall time 931 s (15 min 31 s).
  Log: `artifacts/verify-all-20261222T042721Z-816326.log`.

### 2026-12-22 (handover follow-up batch: review holes, docs, alert, workflow test)

- **Review holes.** `scripts/handover-lib.sh` rejects a drill sentence that says skip or skipped
  (option names like `--skip-pack` still count as a pass). `scripts/close-owner-check.sh` refuses a
  proof that names another closed owner check and rejects AIza, AKIA, GitHub, Slack and JWT key
  shapes. `scripts/handover-status.sh` honours `--strict` with `--closed-only` and shares one
  owner-check print loop. `scripts/second-host-preflight.sh` rejects empty, leading or trailing
  hyphen or dot host labels and non-numeric ports.
- **Docs check 6.** `docs/operations.md` check 6 now points at the section 5 rotation steps and no
  longer sources `prod.env` or repeats the five rotation commands; the old and new operator key
  proof stays.
- **Stale drill alert.** `scripts/nightly-alert.sh watchdog` opens an issue when `progress.md` has
  no fresh pass for any local drill (missing, older than 30 days, undated or future) and closes it
  when a fresh pass is recorded.
- **Workflow test.** `GateScriptTests` runs the weekly workflow's summary shell from the YAML with
  success and failure outcomes and checks the extracted ready entry.
- **Trimmed tests.** `OwnerHandoverTests` checks field names and commands instead of repeating long
  prose snippets.
- **Evidence.** `bash -n scripts/*.sh` clean; focused build with `-warnaserror` clean; focused tests
  (OwnerHandoverTests, LocalRehearsalTests, GateScriptTests, NightlyAlertWorkflowTests,
  OperationsRunbookTests): 63 passed, 0 failed, 0 skipped. The full suite gate was started, but the
  runner restarted mid-run; the surviving container then recorded BrowserChatTests timeouts and
  the gate did not finish. The Docker daemon became unresponsive afterwards, so the gate was not
  rerun.

### 2026-12-23 (full suite gate on the review tree)

- **Gate:** `scripts/verify-all.sh suite` exited 0 on `a6bc1fa`: **1335 tests passed, 0 failed,
  0 skipped**; the dependency audit is clean. Wall time 950 s (15 min 50 s). Log:
  `artifacts/verify-all-20261222T234923Z-910250.log`.
- **Docker state.** Docker Desktop was stopped when this pass started; it was started and the
  daemon answered as 29.9.3. Two earlier runs on the same tree exited 125 when the Docker engine
  restarted mid-run (`error waiting for container: unexpected EOF`) at 679 and 333 tests passed
  with 0 failed; the gate record above is from the third run.

### 2026-12-23 (handover follow-up review cleanup)

- **Shared stale rule.** `scripts/handover-lib.sh` now owns `handover_pass_stale_reason`;
  `scripts/handover-status.sh` and `scripts/nightly-alert.sh` call it instead of repeating the
  30-day, undated and future-date checks. The skip words are a second `s !~` clause in the pass
  check.
- **Smaller guards.** `scripts/second-host-preflight.sh` validates the host and optional port in
  one pattern. `scripts/close-owner-check.sh` says "an owner check" in the cross-check refusal and
  also catches `ASIA` keys and other Slack token prefixes.
- **Runbook.** Check 6 now says to recreate with `$COMPOSE up -d --no-build --wait <service>`
  where section 5 calls `scripts/prod-up.sh`. The operator key in the smoke, section 5 and check 6
  proofs goes to curl on stdin (`-H @-`), so it is not in the command line.
- **Tests.** `GateScriptTests` uses `TestRepo.RunScript` (new optional working directory) instead
  of its own `RunShell` helper; the runbook test checks the stdin header form, and the close test
  covers the wider secret guard.
- **Evidence.** `bash -n scripts/*.sh` clean; focused build with `-warnaserror` clean; focused
  tests (OwnerHandoverTests, LocalRehearsalTests, GateScriptTests, NightlyAlertWorkflowTests,
  OperationsRunbookTests): 63 passed, 0 failed, 0 skipped. The full suite gate was not rerun
  after this review pass.

### 2026-12-23 (handover follow-ups: portable dates, env file guards, reports and helpers)

- **Status and alerts.** `scripts/handover-status.sh` accepts `--today <YYYY-MM-DD>` to pin the
  pass age check and `--format json` for one machine-readable object. The fixed 2026-12-21 status
  test pins `--today 2026-12-22`. `scripts/nightly-alert.sh` names the configured progress log in
  the stale-pass issue title and body instead of hardcoding `progress.md`. Date parsing in
  `scripts/handover-lib.sh` and `scripts/nightly-alert.sh` tries GNU `date -d` and falls back to
  BSD and macOS `date -j` or `date -r`.
- **Env file guards.** `scripts/validation-lib.sh` gains git-tracking and other-user access
  checks. `scripts/trial-preflight.sh` fails when `prod.env` or the alert env file is tracked by
  git or accessible to other users.
- **Closing and recording.** `scripts/close-owner-check.sh` lists the owner checks still open in
  order and warns when check 2 closes while check 1 is open. `scripts/record-drill-pass.sh`
  appends the ready drill pass entry from a saved `drill.log` (or stdin) after checking the
  success line, the drill names and the 30-day freshness rule on a temporary copy.
- **Final report.** `scripts/handover-report.sh` prints closed checks with their proofs, open
  checks with value state and local drills; `--record` appends the `owner handover complete`
  entry only when handover is ready.
- **Runbook and README.** Check 1 and the launch-checklist Stripe row read values from `prod.env`
  with `sed` instead of sourcing it. The runbook and README describe the new options, scripts and
  env file rules.
- **Evidence.** `bash -n scripts/*.sh` clean; focused build with `-warnaserror` clean; focused
  tests (OwnerHandoverTests, LocalRehearsalTests, GateScriptTests, NightlyAlertWorkflowTests,
  OperationsRunbookTests, TrialPreflightTests): 72 passed, 0 failed, 0 skipped. One earlier
  parallel focused run had a transient failure in an existing handover-status test and passed on
  rerun. The full suite gate was not rerun after this pass.

### 2026-12-23 (full suite gate on the handover follow-up tree)

- **First run failed on `9dbde78`.** `scripts/verify-all.sh suite` exited 1: 1339 tests passed,
  1 failed (`OwnerHandoverTests.The_handover_report_prints_closed_and_open_checks_and_records_only_when_ready`),
  0 skipped. Wall time 1206 s (20 min 6 s). Log:
  `artifacts/verify-all-20261223T031738Z-955209.log`. The script `scripts/handover-report.sh`
  held an apostrophe inside a single-quoted `printf` string, so bash stopped at end of file with
  exit 2.
- **Fix.** Commit `bc29771` rewords that sentence to "the closing proof of each check".
  `bash -n scripts/*.sh` is clean. Focused `OwnerHandoverTests`: 30 passed, 0 failed, 0 skipped.
- **Interrupted run.** One gate started after the fix exited 125 after 162 s with "error waiting
  for container: unexpected EOF" (the Docker engine restarted mid-run). Log:
  `artifacts/verify-all-20261223T034038Z-958603.log`.
- **Gate:** `scripts/verify-all.sh suite` exited 0 on `bc29771`: **1340 tests passed, 0 failed,
  0 skipped**; the dependency audit is clean. Wall time 1871 s (31 min 11 s). Log:
  `artifacts/verify-all-20261223T034332Z-958793.log`.

### 2026-12-23 (fresh-eyes review of 9dbde78)

- **JSON output.** `json_escape` in `scripts/handover-status.sh` now escapes with `perl JSON::PP`, the same writer `scripts/nightly-alert.sh` uses. Bash pattern replacement did not double backslashes on Git Bash, so `C:\backup` came out as a `\b` escape that parsed to a backspace. `--format json` now exits 2 when perl is missing. The JSON test now covers a quote, a backslash and a tab in a proof.
- **Record guard.** `scripts/handover-report.sh --record` ignores CR when it checks `progress.md` for an existing record for the day, so a CRLF log does not get a second record. The report test covers a CRLF log.
- **Env file access.** `file_is_other_accessible` in `scripts/validation-lib.sh` now runs `stat -L`, so a symlink is checked through to its target. The preflight test covers a symlink to a private env file.
- **Test helper.** `TestRepo.RunCommand` and `RunScript` now share one private process runner. Behavior is unchanged.
- **Evidence.** `bash -n scripts/*.sh` clean; focused build with `-warnaserror` clean; focused tests (OwnerHandoverTests, LocalRehearsalTests, GateScriptTests, NightlyAlertWorkflowTests, OperationsRunbookTests, TrialPreflightTests): 72 passed, 0 failed, 0 skipped. Host Git Bash JSON output parsed with `perl JSON::PP` and kept the backslash and quote. The full suite gate was not rerun after this pass.

### 2026-12-23 (full suite gate on the review tree)

- **Gate:** `scripts/verify-all.sh suite` exited 0 on `1f994af`: **1340 tests passed, 0 failed,
  0 skipped**; the dependency audit is clean. Wall time 981 s (16 min 21 s). Log:
  `artifacts/verify-all-20261223T163122Z-969870.log`.

### 2026-12-23 (handover next, dry-run, since options and review cuts)

- **Changes.** `scripts/handover-status.sh --next` prints the first open check and the
  `scripts/owner-checklist.sh --only <n>` command to run. `scripts/close-owner-check.sh --dry-run`
  prints the entry and leaves `progress.md` unchanged. `scripts/handover-report.sh --since <day>`
  shows only checks closed on or after that day. The cut: `scripts/owner-checklist.sh` no longer
  has the `--reviewer` option, which no script, test or doc used. The weekly drills workflow now
  prints from the drill success line through the ready entry, so
  `scripts/record-drill-pass.sh` can read the saved block. `docs/operations.md`, `README.md` and
  `docs/owner-request.md` describe the new options; `docs/operations.md` and `README.md` also say
  that `--format json` needs `perl`.
- **Evidence.** `bash -n scripts/*.sh` clean; focused build with `-warnaserror` clean; focused
  tests (OwnerHandoverTests, LocalRehearsalTests, GateScriptTests, NightlyAlertWorkflowTests,
  OperationsRunbookTests, TrialPreflightTests): 76 passed, 0 failed, 0 skipped. New tests cover
  `--next`, `--dry-run`, `--since` and one end-to-end path that closes all six checks, records the
  drill passes, passes `--strict` and appends the final record.
- **Gate:** `scripts/verify-all.sh suite` exited 0 on `ab750fc`: **1344 tests passed, 0 failed,
  0 skipped**; the dependency audit is clean. Wall time 4363 s (1 h 12 min 43 s). Log:
  `artifacts/verify-all-20261223T194713Z-986941.log`. Another project's gate ran on the same
  machine at the same time, so this run was slower than earlier gates.

### 2026-12-23 (review fixes for the handover options)

- **Changes.** Review findings fixed: `scripts/handover-report.sh` rejects `--since` with
  `--record` (exit 2), so an appended record cannot hide earlier checks. A closure with no valid
  heading date stays shown under `--since` and is counted. `scripts/handover-lib.sh` has one
  `handover_heading_date` helper for the stale rule and the report.
  `scripts/close-owner-check.sh --dry-run` shows the check 2 order warning.
  `scripts/handover-status.sh --next` rejects `--closed-only`, `--format json` and `--strict`.
  The weekly drills workflow and `docs/operations.md` tell the owner to copy only the lines inside
  the block. `docs/operations.md` notes that `scripts/handover-status.sh` is a live view and is not
  copied into `progress.md`. Tests cover the new guards, the undated closure and the dry-run
  warning; the dry-run test and the end-to-end path do not depend on one UTC day.
- **Evidence.** `bash -n scripts/*.sh` clean; focused build with `-warnaserror` clean; focused
  tests (OwnerHandoverTests, LocalRehearsalTests, GateScriptTests, NightlyAlertWorkflowTests,
  OperationsRunbookTests, TrialPreflightTests): 76 passed, 0 failed, 0 skipped. Host Git Bash
  checks: `--since --record` exit 2, `--next --strict` exit 2, dry-run check 2 prints the warning
  and leaves the file unchanged, undated closure shown under `--since`.
- **Gate:** `scripts/verify-all.sh suite` exited 0 on `6a49b22`: **1344 tests passed, 0 failed,
  0 skipped**; the dependency audit is clean. Wall time 1416 s (23 min 36 s). Log:
  `artifacts/verify-all-20261223T224753Z-1085818.log`.
### 2026-12-24 (nine ranked follow-ups and PR check fixes)

- **Changes.** Nine follow-ups: `scripts/verify-all.sh` now runs `suite`, `auth`, `images`,
  `restore`, `secrets` and `release`; `scripts/with-age.sh` pins the SHA-256 of the three age
  v1.4.0 archives; release evidence workflow, manifest, SBOM upload and optional cosign signing;
  Dependabot Docker ecosystems for the four Dockerfiles; CodeQL workflow for C# and
  JavaScript/TypeScript; AI provider daily cap and circuit breaker with `rma_chat_refusals_total`
  and the `RmaProviderCallsRefused` alert; TLS certificate expiry check in the nightly watchdog;
  request IDs through Web, MCP, RAG, triage refusals and MCP tool calls with the `AddRequestIds`
  migration; four CI test shards behind the required `build-and-test` aggregate job. Also fixed
  the PR #27 check failures: updated the aspnet:10.0 base digest to the image with the fixed
  shadow-utils package, and made the Prometheus work directory readable by promtool. Tests
  normalize raw-string env files to LF for Linux preflight checks, and the scope mutation filter
  includes the new tests that construct `ScopeGuard`.
- **Evidence.** Focused Release build with `-warnaserror` clean; targeted tests for the fixes
  pass; `scripts/verify-alerts.sh` exit 0; `scripts/test-shard.sh` splits the real
  `--list-tests` output into 35/36/35/35 classes with no missing or duplicate class; CodeQL SHA
  and age checksums checked against GitHub.
- **Gate:** `scripts/verify-all.sh suite` exited 0 on `dcc1aea`: **1410 tests passed, 0 failed,
  0 skipped**; the dependency audit is clean. Wall time 1018 s (16 min 58 s). Log:
  `artifacts/verify-all-20261224T023227Z-1573.log`.
- **Gate:** `scripts/verify-all.sh secrets` exited 0 on `dcc1aea`: 491 commits scanned, no leaks
  found. Wall time 28 s. Log: `artifacts/verify-all-20261224T024936Z-1522.log`.

### 2026-12-24 (review fixes and fresh gates)

- **Review fixes.** Closed gaps found in the follow-up review: local `image-scan` gate, CodeQL
  watchdog entry, release tag and image revision label checks, request-id indexes, refusal alert
  threshold of five in 15 minutes, breaker generation tokens, browser install only on its shard,
  and the `with-age.sh`, test environment and stale gate-list assertions.
- **Gate:** `scripts/verify-all.sh suite` exited 0 on `205d746`: **1412 tests passed, 0 failed,
  0 skipped**; the dependency audit is clean. Wall time 970 s (16 min 10 s). Log:
  `artifacts/verify-all-20261224T032701Z-1632.log`.
- **Gate:** `scripts/verify-all.sh secrets` exited 0 on `205d746`: 493 commits scanned, no leaks
  found. Wall time 30 s. Log: `artifacts/verify-all-20261224T034317Z-1142.log`.

### 2026-12-24 (follow-ups: request timeline, watchdog, release evidence)

- **Follow-ups.** Added the request timeline, the watchdog self-check, the production config drift
  test, the release manifest verify mode with provenance attestation and a signed-tag helper, the
  Trivy and layer cache reuse in the image scan, and the README layout row for `AIEnabledRma.Http`.
- **Gate:** `scripts/verify-all.sh suite` exited 0 on `bae1650` plus the uncommitted follow-up
  changes: **1432 tests passed, 0 failed, 0 skipped**; the dependency audit is clean. Suite time
  12.29 min.
- **Gate:** `scripts/verify-all.sh image-scan` exited 0 on the same tree: the four images (web,
  mcp, rag, dbadmin) carry no HIGH or CRITICAL vulnerability with a published fix, and their SBOMs
  are in `artifacts/sbom/`.
- **Gate:** `scripts/verify-all.sh secrets` exited 0 on the same tree: 495 commits scanned, no
  leaks found. Wall time 27 s.
- **Combined log:** `artifacts/verify-all-20261224T043325Z-475.log` (three gates, exit 0, wall time
  1484 s).

### 2026-12-24 (brainstorm follow-ups: attestation verify, dry run, watchdog clear, secrets, rollback, provenance, cache, timeline JSON)

- **Follow-ups.** The release workflow now verifies every attestation with `gh attestation verify`,
  and its `dry_run` input builds, attests and verifies the files on disk without touching a
  release. `release-manifest.sh --verify` also checks the provenance block (builder, repository,
  workflow run URL). A successful watchdog run clears both its failed-run issue and its own
  missing-run issue. `DATAVERSE_CLIENT_SECRET`, `SMTP_USERNAME` and `SMTP_PASSWORD` are classified
  in `ExampleSettingsTests`, and `ProductionConfiguration` refuses the SMTP placeholders by name.
  `MigrationRollbackTests` rolls back and re-applies whatever the newest migration is, with the
  request-id column and index check kept separately. The Trivy database cache uses one key per
  ISO week, so the cache history stays bounded. `DbAdmin request-timeline <id> --json` writes the
  same rows as one compact object.
- **Gate:** `scripts/verify-all.sh suite` exited 0 on the working tree with these changes:
  **1437 tests passed, 0 failed, 0 skipped**; the dependency audit is clean. Suite time 32.35 min.
- **Gate:** `scripts/verify-all.sh secrets` exited 0 on the same tree: 503 commits scanned, no
  leaks found.
- **Combined log:** `artifacts/verify-all-20261224T191657Z-1715.log` (suite and secrets, exit 0,
  wall time 2526 s).

### 2026-12-24 (code review fixes: manifest verification, nightly clear, timeline arguments, shard parsing)

- **Review fixes.** Closed the code review findings on `follow-ups-9`:
  - `scripts/release-manifest.sh --verify` now requires each image to name `rma-scan-<name>:local`
    with a `sha256:` 64-hex ID and a 64-hex SBOM hash. A GitHub Actions manifest must use the
    `push` or `workflow_dispatch` event, the tag ref `refs/tags/<tag>`, a numeric run id and
    attempt, and a run URL that matches the repository and run id. The release workflow pins
    `GITHUB_REF` to the tag ref on the manifest write step, so a manual run records the tag ref.
  - The nightly-alert clear step runs only on a scheduled run and passes `RUN_URL`, `RUN_ID` and
    `RUN_HEAD`, so the closing comment names the recovery run. The watchdog script skips its own
    stale check on a scheduled run, where that clear step owns the recovery, so it does not open
    and close the missing-run issue in the same run. A manual run still checks the schedule itself.
  - `DbAdmin request-timeline` argument parsing moved to `RequestTimelineReport.ParseArguments`
    and has a test: `--json` in any order, a mistyped `--` flag, a missing or invalid id.
    `RequestId.IsAccepted` uses `\z`, so a trailing newline is refused. Removed the pass-through
    `RequestTimelineReport.IsAccepted`.
  - `scripts/test-shard.sh` refuses a test-name line it cannot parse instead of skipping it.
  - `MigrationRollbackTests` no longer pins the request-id migration as the newest migration.
  - README and `docs/operations.md` state the manifest provenance rules exactly.
  - Workflow tests extract the step block they assert on, and the release dry-run guards are
    asserted per step. `release-evidence.yml` uses CRLF in the working tree like its siblings.
- **Focused tests:** 59 tests in the six affected classes passed in Docker with PostgreSQL.
- **Gate:** `scripts/verify-all.sh suite` exited 0 with these changes: **1440 tests passed,
  0 failed, 0 skipped**; the dependency audit is clean. Test time 14.95 min.
- **Gate:** `scripts/verify-all.sh secrets` exited 0 on the same tree: 510 commits scanned, no
  leaks found.
- **Combined log:** `artifacts/verify-all-20261224T220011Z-1139.log` (suite and secrets, exit 0,
  wall time 1223 s).
### 2026-12-25 (follow-ups: rotation drill, host checks, shard weights, line endings, alert webhook)

- **Changes.** The five follow-ups from the brainstorm, plus one fix the gate found:
  - `scripts/rehearse-key-rotation.sh` now starts `rag` and proves all five compiled rotation keys
    the runbook lists. It adds `RAG_ADMIN_KEY` (`/diagnostics` 200 with the new key, 404 with the
    old) and `STRIPE_WEBHOOK_SECRET` (a signed webhook gets 200 with the new secret and 400 with the
    old), beside the three it proved before. The runbook rotation section names the same five keys,
    and `LocalRehearsalTests` requires each one in the script and the section.
  - `DbAdmin prune --check` is a read-only mode: same dry-run report, no sweep ledger row, exit 1
    when any table is past its window, and `--check --apply` is refused. Flags parse in
    `PruneArguments` (`DbAdminPruneTests`). `scripts/retention-window-check.sh` runs it through the
    pack's one-shot `migrate` service; the new `deploy/rma-retention-check.service` and `.timer`
    (05:47) alert on failure through `rma-alert@%n.service`.
  - `scripts/disk-space-check.sh` checks free space on the Docker volume store, the backup staging
    directory and the checkout (`RMA_DISK_MIN_FREE_PERCENT`, default 10). The new
    `deploy/rma-disk-space.service` and `.timer` (05:37) alert on failure.
  - Test shards balance by measured cost: `scripts/test-shard-weights.tsv` records per-class time
    from the 2026-12-24 suite log, `scripts/test-shard.sh` accepts the weights file and `ci.yml`
    passes it. `TestShardTests` requires a row per test class. A class added later starts at 1 ms
    until the next measurement.
  - `scripts/check-line-endings.sh` checks the index for CRLF in pinned files, mixed endings and
    non-executable `scripts/*.sh` (the sourced `*-lib.sh` files excepted). `verify-all.sh suite`
    runs it on the checkout. It found 19 command scripts that were mode 100644 in the index; all
    are 100755 now.
  - `scripts/nightly-alert.sh` posts one Alertmanager-shaped payload (`RmaNightlyAlert`, `firing`
    when a new issue opens, `resolved` when an open issue closes) to the optional
    `RMA_ALERT_WEBHOOK_URL`. The workflow passes that secret to its four script steps. A bad URL or
    a failed post is a warning; issue handling does not depend on it.
  - The three age v1.4.0 archive digests in `scripts/with-age.sh` were re-checked against the
    `digest` fields of the v1.4.0 assets in the GitHub releases API; all three matched.
  - The first gate run failed `TestShardTests.Empty_or_malformed_input_is_refused` with a broken
    pipe: the helper wrote input to a script that had already exited on bad arguments. The helper
    now ignores that write error; the exit code and error message assertions are unchanged.
- **Evidence.** Focused build with `-warnaserror` clean; focused tests (DbAdminPrune,
  LineEndingCheck, BackupAlert, LocalRehearsal, TestShard, NightlyAlertWorkflow, GateScript,
  CiWorkflow, OperationsRunbook, ProductionPackReadiness, WithAge): 116 passed, 0 failed,
  0 skipped. `TestShardTests` then passed 7 of 7 in three runs. `bash -n scripts/*.sh` clean;
  `scripts/check-line-endings.sh` exit 0; both changed workflows parsed as YAML. The key-rotation
  rehearsal and the host timers were not run (they need Docker builds and a Linux host).
- **Not run, needs GitHub.** The release-evidence workflow was not run: `gh` is not installed here
  and nothing was pushed. A manual `dry_run` run, a tagged release, the first CodeQL and Dependabot
  runs, the branch-protection required checks and `REQUIRE_SIGNED_RELEASE_TAG` are for the owner.
- **Gate:** `scripts/verify-all.sh suite secrets` exited 0: **1457 tests passed, 0 failed,
  0 skipped**; the dependency audit is clean; 516 commits scanned, no leaks found. Wall time
  1028 s. Log: `artifacts/verify-all-20261225T005401Z-1774.log`.
### 2026-12-29 (review round 2: rotation proof, measured shard weights, outbox erasure, host and gate checks)

- **RAG rotation proof fixed.** The `rag` image is chiseled and has no shell, so `rehearsal_http_status rag`
  always came back empty. `scripts/rehearsal-lib.sh` gains `rehearsal_http_status_from`, and the rotation
  rehearsal now asks `rag:8080` from the `web` container for `/health` and `/diagnostics`.
  `LocalRehearsalTests` refuses `rehearsal_http_status rag` in the script. The drill itself was not run
  here: it builds images and needs a Linux host.
- **Shard weights regenerated correctly.** The old extraction read `[2 s]` as `2 ms` and skipped
  `[1 m 27 s]`. New `scripts/measure-test-classes.sh` reads `< 1 ms`, `ms`, `s`, `m` and `m s` and refuses
  any other format; the committed file was regenerated from the 2026-12-25 suite log (146 rows;
  `MutationGateTests` 368,475 ms, `WebWizardTests` 46,866, `BrowserChatTests` 70,000,
  `NightlyAlertWorkflowTests` 13,533). `TestShardTests` covers the generator's formats and the file header.
- **Outbox privacy gap closed.** `CustomerEraser.EraseAsync` redacts `notification_outbox` rows addressed to
  the customer (address, name, subject, body, last error) in the same transaction and reports the count.
  `notification_outbox` (sent or failed only) is the seventh prune table with a 90-day window; pending rows
  are never pruned. `prune --notification-outbox` selects it. `NotificationOutboxProcessor` marks `Sent`
  only while it still holds its lease.
- **`prune --check` exits 3, not 1.** Exit 1 stays for a usage or database error, so the retention timer no
  longer tells an operator to run `prune --apply` on a broken host. `tools/DbAdmin/PruneRunner.cs` moves the
  command out of top-level Program; a live-database test proves exit 3 with no sweep row, apply records one
  sweep row, and a clean check exits 0.
- **One Alertmanager payload.** New `scripts/alert-payload-lib.sh` owns the URL rules, the payload shape
  and the fingerprint; `alert-webhook.sh` and `nightly-alert.sh` both call it. The fingerprint comes from
  the alert title/unit, so two alerts get different fingerprints and firing/resolved for one title share
  one. `find_issue` reads every page of open issues, not only the first 100.
- **Gate parity and line endings.** CI `test-shard` runs `./scripts/check-line-endings.sh`, and a test
  requires it in CI and in `verify-all.sh suite`. The script drops the unused `awk` requirement, fails
  with exit 2 when `git ls-files` fails, and new tests cover the pinned `i/lf` + `w/crlf` working copy and
  the `w/-text` working copy.
- **Host preflight and age proofs.** `scripts/trial-preflight.sh` refuses an other-readable `rclone.conf`
  or `backup.age.key` when present (`RCLONE_CONFIG_DIR`, `BACKUP_AGE_IDENTITY`). The three age v1.4.0
  `.proof` files were downloaded and their SHA-256 values recorded in `scripts/with-age.sh`; no `minisign`
  binary was on the host, so the proof signatures themselves were not cryptographically verified.
- **Evidence.** Focused build with `-warnaserror` clean; focused tests (changed areas 79, gate/runbook classes
  59) passed; `bash -n scripts/*.sh` clean; both changed workflows parsed as YAML; `check-line-endings.sh`
  exit 0 (566 tracked files).
- **Gate:** `scripts/verify-all.sh suite secrets` exited 0: **1464 tests passed, 0 failed, 0 skipped**;
  dependency audit clean; 517 commits scanned, no leaks. Wall time 4401 s (long: another project's gate ran
  at the same time). Log: `artifacts/verify-all-20261229T022650Z-22823.log`.
- **Key-rotation rehearsal run on this host.** `scripts/rehearse-key-rotation.sh` exited 0 with Docker on the local pack: all five rotations passed, including the rag check asked from the `web` container (new `RAG_ADMIN_KEY` 200, old key 404). The run took about 13 minutes under heavy host load from another project. The first start was cut by a tool time limit and left four stopped containers; they were removed.
### 2026-12-29 (follow-ups: outbox alerts, outbox erasure by customer, age proofs, gate shards)

- **Outbox alerts.** `RmaMetrics` has two new gauges: `rma_notifications_outbox_failed` and
  `rma_notifications_outbox_oldest_pending_seconds`. `OperationsGaugeProbe` (was
  `ReviewQueueGaugeProbe`) polls the review queue and the outbox health (`NotificationOutboxHealthAsync`).
  `deploy/prometheus/rules.yml` now has 11 alert rules, including `RmaNotificationOutboxStuck`
  (oldest pending over 1 h for 15 min) and `RmaNotificationOutboxFailed` (a failed message in 1 h,
  for 5 min), each with fire and quiet cases in `rules_test.yml`. `scripts/verify-alerts.sh` passed.
- **Outbox erasure by customer.** `notification_outbox` has a nullable `customer_id` column (migration
  `AddNotificationOutboxCustomerId`, index `ix_notification_outbox_customer`), filled by the workflow
  and operator notifications. `CustomerEraser` redacts rows that match the customer id, the current
  email or a secondary email. `CustomerErasureTests` covers all three and a row of another customer.
- **Drill pass staleness.** `docs/operations.md` says how a green scheduled restore-drill run
  refreshes a stale pass in this file: record the run URL in the row.
- **Age proof signatures verified.** The age v1.4.0 `.proof` files are Sigsum transparency proofs, not
  minisign signatures. `scripts/verify-age-proof.sh` downloads the three archives and their proofs
  and runs `sigsum-verify` v0.13.1 with the two keys age publishes (`sigsum-generic-2025-1`). It
  passed for all three archives in a Go container. `restore-drill-scheduled.yml` installs
  `sigsum-verify` and runs the script.
- **Faster local gate (optional shards).** `verify-all.sh` accepts `RMA_GATE_SHARDS` (default 1):
  with a number above 1 it splits the test classes with `test-shard.sh` and the weights file, runs
  the shards in parallel and fails if any shard fails. `ci.yml` writes `Test shard N of M: <secs> s`
  to the run page. `scripts/test-shard-weights.tsv` was regenerated from the 2026-12-29 serial gate
  log. `mutation/trials/operations-service.txt` row lines were updated after `Operations.cs` moved;
  `scripts/mutation-trials.sh --check` passes.
- **Owner request note.** The email draft was folded into `docs/owner-request.md` as a send-ready
  note with a Subject line; the untracked `docs/owner-request-email.md` was deleted.
- **Evidence.** Focused tests passed for the changed areas; `scripts/verify-alerts.sh` exit 0;
  `bash -n scripts/verify-all.sh` exit 0; `check-line-endings.sh` exit 0. Serial gate
  `scripts/verify-all.sh suite secrets` exited 0: **1466 tests passed, 0 failed, 0 skipped**;
  dependency audit clean; no leaks found. Wall time 1233 s. Log:
  `artifacts/verify-all-20261229T061146Z-6608.log`. Two-shard measurement
  `RMA_GATE_SHARDS=2 scripts/verify-all.sh suite secrets` exited 0: all gates passed, wall time
  1078 s (155 s shorter, about 13%). Log: `artifacts/verify-all-20261229T063414Z-1872.log`. The shard
  count echo printed `0 test class(es)` in that run (display only; the filter was correct); it was
  fixed after the run.
- **Not done, needs the owner.** Item 2: run `release-evidence.yml` on a real `v*` tag, and set the
  GitHub repository settings (CodeQL, Dependabot, required checks, `REQUIRE_SIGNED_RELEASE_TAG`).
  `gh` is not installed here.
### 2026-12-29 (follow-ups: shard diagnostics, outbox runbook, age proof fail-closed, measurements)

- **Shard gate diagnostics.** With `RMA_GATE_SHARDS` above 1, `scripts/verify-all.sh` now prints the
  combined shard log (`cat test.log`) before any failure exit. The temporary copy is deleted on
  exit, so a failed shard with no output above left nothing to diagnose. `GateScriptTests` covers
  the shard branch.
- **Outbox alerts runbook.** `docs/operations.md` has a new section, `## When the outbox is stuck or
  a message fails`, with steps for both outbox rules: check the web service and log, read the
  gauges and `weekly-digest`, fix the cause, then restart or re-queue. Both rules and their
  `rules_test.yml` cases point at that section; a `PrometheusAlertTests` case asserts the heading
  and the links. `scripts/verify-alerts.sh` now also checks that both outbox alerts route to the
  operator receiver with `amtool config routes test`.
- **Outbox rows written before `customer_id`.** The runbook names the limit: those rows have no
  id and erasure matches them only by the customer's current or secondary address. A row sent to an
  address the customer has since removed must be read and deleted by hand before the erasure is
  closed. `OperationsRunbookTests` covers the wording.
- **Age proof check fails closed.** `scripts/verify-age-proof.sh` now appends a byte to a copy of
  each archive and requires `sigsum-verify` to reject it. `WithAgeTests` proves both directions with
  a fake verifier (a matching archive passes; a verifier that accepts the tampered copy fails the
  script). A real run in `golang:1.25` exited 0: all three age v1.4.0 archives matched and all
  three tampered copies were refused. `GateScriptTests` pins the workflow step and verifier version.
- **Owner handover.** `scripts/handover-status.sh` reports 6 owner checks open (0 with values set)
  and 9 of 9 local drills with a recorded pass. `docs/owner-request.md` is ready to send. It was
  not sent: the owner's mailbox is one of the open checks, so the repository has no address to
  send to, and the six checks stay open.
- **Measurements.** Focused tests for the changed classes (GateScript, OperationsRunbook,
  PrometheusAlert, WithAge) passed 46 of 46 in Docker with PostgreSQL; `bash -n` clean;
  `scripts/verify-alerts.sh` exit 0; `check-line-endings.sh` exit 0.
- **3-shard gate.** `RMA_GATE_SHARDS=3 scripts/verify-all.sh suite secrets` exited 0: **1472 tests
  passed** (64 + 630 + 778), 0 failed, 0 skipped; dependency audit clean; no leaks found. Wall time
  3564 s. Log: `artifacts/verify-all-20261229T160026Z-684.log`. The wall time is not a fair shard
  comparison: shard 1 held only `MutationGateTests` and took 51.9 min, because the mutation
  selector test ran `scripts/mutation-touched.sh` many times and each call was slow on this host's
  bind mount (about 45 s per call; a single grep over the 145 test files took 2.4 s). The earlier
  2-shard run was 1078 s and the serial run 1233 s on a faster host window.
- **4-shard run and quiet weight measurement not done.** The 4-shard run was not started in this
  session: the single-class shard would repeat the same long tail. `scripts/test-shard-weights.tsv`
  was not replaced from the 3-shard log because that log is noisy: its class times are 6 to 9 times
  the committed values (for example `MutationGateTests` 3,071,178 ms against 355,307 ms and
  `WebWizardTests` 431,000 ms against 52,042 ms). CI shard times were not watched because this
  machine has no GitHub run access.
- **4-shard gate.** `RMA_GATE_SHARDS=4 scripts/verify-all.sh suite secrets` exited 0 on the third
  attempt: **1472 tests passed** (64 + 430 + 462 + 516), 0 failed, 0 skipped; dependency audit
  clean; no leaks found. Wall time **1610 s**. Log:
  `artifacts/verify-all-20261229T221755Z-26252.log`. The two earlier 4-shard attempts ran on a
  busy host (another project's gate was running; the host has 8 GB of memory) and failed on host
  limits, not on code: the first (exit 1, wall 2361 s, log
  `artifacts/verify-all-20261229T210715Z-604.log`) had one browser page-load timeout
  (`BrowserChatTests.Every_wizard_page_meets_the_accessibility_baseline_in_the_browser`: 30 s
  `Page.GotoAsync` timeout), and the second (exit 1, wall 1815 s, log
  `artifacts/verify-all-20261229T214707Z-19464.log`) had two `WebWizardTests` failures with
  `System.IO.IOException` (cannot allocate memory) while the knowledge base loaded. All three
  runs had 1472 tests in the same four shards (1 class, 46 classes, 48 classes, 51 classes).
  `scripts/test-shard-weights.tsv` was not changed: the run was a timing measurement only.
- **Shard weights re-measured on a quiet host.** A serial suite run on a quiet host window (no
  other gate or build running) exited 0: 1472 tests passed, wall 2750 s, log
  `artifacts/verify-all-20261229T224612Z-26802.log`. `scripts/measure-test-classes.sh` on that log
  gave 146 rows and replaced `scripts/test-shard-weights.tsv`. Against the committed file (1466-test
  serial run, 1233 s, log `artifacts/verify-all-20261229T061146Z-6608.log`) the class order
  matches: Spearman rank correlation 0.92, the four largest classes are the same
  (`MutationGateTests`, `BrowserChatTests`, `WebWizardTests`, `OwnerHandoverTests`), and the 4-shard
  split keeps the same shape (one class alone, the other 145 spread over three shards). The
  absolute scale does not match: total class time is 1633.9 s against 640.8 s (2.55x), the
  geometric mean of the per-class ratios is 1.78x, and 72 of 146 classes are within 1-2x. The
  classes that wait on this host's disk and CPU moved most: `WebWizardTests` 52042 -> 232589 ms
  (4.47x), `OwnerHandoverTests` 22858 -> 138517 (6.06x), `RagAdminEndpointTests` 7248 -> 46612
  (6.43x), `VectorStoreLiveTests` 5788 -> 38000 (6.57x), `BrowserChatTests` 67000 -> 245000
  (3.66x), `MutationGateTests` 355307 -> 730599 (2.06x); `TrustedProxyTests` 9056 -> 1713 (0.19x)
  and `TriageRefusalTests` 8869 -> 5807 (0.65x) fell. The passing 4-shard log was not used for the
  weights: its total was 3.7x the committed values because four shards ran at once. Focused tests
  for `TestShardTests` and `GateScriptTests` passed 31 of 31; `check-line-endings.sh` exit 0.
- **Owner request as email draft.** `docs/owner-request.md` now reads as a ready-to-send email draft
  built from `scripts/handover-status.sh`: all six owner checks open with no values set, and 9 of 9
  local drills with a recorded pass. Each open check lists in one line what the owner must supply
  and links its runbook section. The draft was not sent: the owner mailbox is one of the open
  checks, so the repository has no address to send to, and all six checks stay open.
  `OwnerHandoverTests` (owner request links, every relative docs link, every named script ships)
  passed 3 of 3; `check-line-endings.sh` exit 0.
- **Correction to the 4-shard bullet above.** The claim that the first two 4-shard attempts failed
  on a busy host is partly inferred: the other project's gate started at 13:24, 17 minutes after the
  first attempt began. The observed facts are: attempt 1 had one 30 s page-load timeout and attempt
  2 had two `System.IO.IOException` (cannot allocate memory) failures; the host has 8 GB of memory
  and another gate ran during part of that time. "Same shape" for the shard split also hides that
  the assignment and loads changed (1/46/48/51 with loads 355k vs ~95k became 1/48/48/49 with
  loads 731k vs ~301k) when the weights were later replaced.
- **Shard weights decision.** The weights measured on the quiet serial window
  (`verify-all-20261229T224612Z-26802.log`) stay in `scripts/test-shard-weights.tsv`. The old values
  can be regenerated from `artifacts/verify-all-20261229T061146Z-6608.log` with
  `scripts/measure-test-classes.sh`. Old against new total 640849 -> 1633859 ms (2.55x).
- **MutationGateTests split.** The five selector facts moved to a new
  `tests/AIEnabledRma.Tests/MutationSelectorTests.cs` class, so the two classes can run in
  parallel (59 tests stay in `MutationGateTests`, 5 move). A focused run of both classes in Docker
  passed 64 of 64 and measured 69624 ms and 1599538 ms; the old weight row 730599 ms was divided
  between the two (69624 + 660975 = 730599) so the stored total is unchanged. With the split the
  4-shard partition is 1/48/48/50 classes with loads 660975 ms vs 324296/324293/324295 ms.
- **Owner request email and generator.** `docs/owner-request.md` is now a plain-text email draft
  after a short repository header: the body has no Markdown links, no backticks and no hard-coded
  live state, one pointer to the runbook section, and the alert webhook is named in
  `/etc/aienabledrma/alert.env`. `scripts/handover-status.sh --email` prints the draft from the live
  state (still-open checks with their value state; a short line when all six are closed; exit 2 with
  `--next`, `--closed-only`, `--format json` or `--strict`). `docs/operations.md` names the option.
  Two `OwnerHandoverTests` facts cover the plain draft and the `--email` output.
- **Browser page-load timeout.** Both `GotoAsync("/RmaWizard/Start")` calls in `BrowserChatTests`
  now use `PageGotoOptions { Timeout = 120_000 }`; the 30 s default timed out under four parallel
  shards on a busy host.
- **Trim.** A first pass added a `scripts/compare-shard-weights.sh` helper, a slowdown warning in
  `scripts/verify-all.sh` with a CI summary line, and a `find` -> `nullglob` tweak in
  `scripts/mutation-touched.sh`. These were removed to keep the change to the review gaps and the
  gate tail only: the two weight totals are still recorded here.
- **Gate runs after the follow-ups.** The 4-shard gate (`RMA_GATE_SHARDS=4 ./scripts/verify-all.sh suite secrets`)
  exited 1 after 5236 s (log `artifacts/verify-all-20261230T151748Z-10005.log`). Shards 1 to 3 passed
  (5, 350 and 546 tests). Shard 4 passed 564 tests and failed 11 `PublishLayoutTests` because the
  shared publish fixture did not finish within 10 minutes: a host limit under 4 parallel shards.
  The serial gate (`./scripts/verify-all.sh suite secrets`) then exited 0 after 4084 s with 1476
  tests (log `artifacts/verify-all-20261230T164529Z-73196.log`). The 4-shard partition is still
  not green on this host.
- **Push note.** Branch `follow-ups-9` holds the follow-up commits. The owner-side handover steps
  stay blocked: `scripts/handover-status.sh` shows 6 owner checks open and 9 of 9 local drills
  passed. No email was sent.
- **Selector scan and re-measure.** `scripts/mutation-touched.sh` now builds its test-file map at most
  once per call, and only when the changed path matched neither a glob nor the gate. The map uses one
  bash glob over `tests/*/*.cs` (no `find` fork, no `bin`/`obj` walk) and one `grep` pass that names
  every filter entry at once, rather than one pass per entry. Output on 54 sample paths matched the
  old script. A focused Docker run of `MutationSelectorTests` passed 5 of 5 in 576 s (build 4 m 21 s,
  test time 4.2 min) against about 50 min before. The weight row is now 226053 ms instead of
  660975 ms.
- **Code review fixes.** `progress.md` is stored as LF again (was 6896 CRLF lines) and pinned
  `text eol=lf` in `.gitattributes`; `scripts/check-line-endings.sh` now reports text-suffix files
  that git reads as binary, with a new `LineEndingCheckTests` fact. `RmaNotificationOutboxFailed`
  uses `delta(rma_notifications_outbox_failed[1h]) > 0` (the value is a gauge; `increase` fired
  after a prune lowered it), with a falling-series case in `deploy/prometheus/rules_test.yml`.
  `PruneArguments` prints the table count from `Tables.Count` ("all 7 tables") and a test pins it.
  The http loopback alert URL is allowed only when `RMA_ALERT_ALLOW_LOOPBACK_HTTP=1`; the script
  tests set it and `BackupAlertTests` pins refusal without it. The `CustomerEraser` comment now
  matches the pre-migration limit the runbook states. `MutationGateTests` and
  `MutationSelectorTests` share `MutationScript.cs` instead of two copies of five helpers, and the
  selector test reads each test file once. `docs/owner-request.md` no longer says "Six checks
  need"; a test forbids it. `PublishLayoutFixture` timeout is 20 minutes
  (`RMA_PUBLISH_TIMEOUT_MINUTES` overrides it). Pushing the serial gate from a Linux runner is
  still blocked: this machine has no GitHub CLI or credentials, and the workflow runs on main,
  pull requests or a manual dispatch.
- **Review fixes verified and measured.** Focused Docker run covered 128 tests: 127 passed first, the one
  failure was `BackupAlertTests` expecting the https message for a refused loopback URL;
  `scripts/alert-webhook.sh` now gates its own loopback branch on `RMA_ALERT_ALLOW_LOOPBACK_HTTP=1`
  too, and its rerun passed 11 of 11. `scripts/verify-alerts.sh` passed with the new `delta` rule
  and the falling-series case. `MutationSelectorTests` test time fell from 4.2 min to about 54 s
  (the slow fact 3 m 31 s -> 39 s). The weight row is now 54038 ms (was 226053 ms). A 4-shard
  gate run follows.
- **4-shard gate green.** After the review fixes, `RMA_GATE_SHARDS=4 ./scripts/verify-all.sh suite secrets`
  exited 0 in 918 s (log `artifacts/verify-all-20261230T200251Z-762.log`). Shards 1 to 4 held
  29/34/42/42 classes and passed 235/371/481/388 tests. The shared publish finished inside the new
  20-minute timeout. This is the first green 4-shard run on this host.

### 2026-12-30 (follow-ups round 3: default shards, proof job, alert URL rules, Linux checkout check)

- **Default shards and per-shard databases.** `scripts/verify-all.sh suite` now defaults to 4 shards
  when Docker reports at least 4 CPUs and 4 GiB of memory, and to 1 otherwise; `RMA_GATE_SHARDS`
  overrides it with any positive integer. Each shard gets its own PostgreSQL server container
  (`rma-verify-all-pg-<n>`), as each CI shard gets its own service container, and the cleanup trap
  removes all of them. `scripts/test-shard-weights.tsv` was regenerated from the green 4-shard log
  `artifacts/verify-all-20261230T200251Z-762.log` with `scripts/measure-test-classes.sh`.
- **Gate green with defaults.** `./scripts/verify-all.sh suite secrets` exited 0 in 1388 s (log
  `artifacts/verify-all-20261230T214601Z-1830.log`). It chose 4 shards (23/41/41/42 test classes)
  and passed 215, 550, 360 and 351 tests; the secret scan found no leaks.
- **Owner request wording.** `docs/owner-request.md` and `scripts/handover-status.sh --email` now
  share the closing wording, and the static request carries no script name inside its email draft;
  `docs/operations.md` points to `--email`. The closed message reads `All 6 owner checks are closed.`
  from the check count in `docs/operations.md` instead of a hard-coded word.
- **Age proof job.** `.github/workflows/restore-drill-scheduled.yml` now verifies the age proofs in
  a separate `verify-age-proofs` job before the restore-drill job, so a proof failure names that
  step.
- **Alert URL rules share one library.** `scripts/render-alertmanager-config.sh` sources
  `scripts/alert-payload-lib.sh` (`alert_url_allowed`, `alert_url_host`) and drops its own copy of
  the example host list; it refuses example hosts and non-https URLs, including loopback http.
- **Line endings and binary files.** `scripts/verify-auth.sh` and `progress.md` no longer carry
  literal CR bytes; the CR in `verify-auth.sh` is written as `$'\r'`. `scripts/check-line-endings.sh`
  reports any pinned file that git reads as binary, in the index or the working copy.
- **Linux checkout check.** New `scripts/verify-linux-checkout.sh` clones HEAD with Linux git
  defaults inside the SDK container and runs `check-line-endings.sh`, `bash -n` on every command
  script, `handover-status.sh --closed-only`, locked restore and the `-warnaserror` build.
- **Review leftovers.** Fixed the `NightlyAlertWorkflowTests` indentation; focused Docker runs
  passed 36 of 36 `OwnerHandoverTests` after `scripts/close-owner-check.sh` sourced
  `scripts/handover-lib.sh`; `scripts/verify-alerts.sh` passed.
- **Drills refreshed.** `scripts/with-age.sh scripts/restore-drill.sh` passed all 18 checks in
  232 s on this Windows/Docker host (staging mode note only, because chmod does not restrict on
  MINGW). `scripts/release-rehearsal.sh` passed all checks in 883 s: two deploys of one commit, kept
  first-release images, two rollbacks, and `/health/ready` 200 after rollback.
- **Still blocked.** A pull request from `follow-ups-9` to `main` needs GitHub credentials; this
  machine has no `gh` CLI and no GitHub login. The progress index/archive idea is not done: it
  needs a decision on the append-only `progress.md` convention. `scripts/handover-status.sh` still
  lists 6 owner checks open; no email was sent.

### 2026-12-31 (review fixes: pinned binary index, count owner, shard readiness and cleanup)

- **Pinned binary index.** `scripts/check-line-endings.sh` now reports a pinned file when the
  index copy reads as binary (`i/-text`), even with a clean LF working copy. `LineEndingCheckTests`
  covers the index-only case and the clean rerun.
- **One owner for the owner check count.** `scripts/handover-lib.sh` has
  `handover_owner_check_count`, and its title rule accepts any check number. `handover-status.sh`,
  `close-owner-check.sh` and `handover-report.sh` use the helper; `close-owner-check.sh` accepts
  checks from 1 to the listed count.
- **Gate database readiness and cleanup.** `scripts/verify-all.sh` waits with `pg_isready` for each
  shard database before tests start. It removes every `rma-verify-all-pg-<n>` container on exit and
  before a new run, including a container from a killed run.
- **Alert URL one owner.** `scripts/render-alertmanager-config.sh` uses `alert_url_allowed` for the
  scheme and example rule; `scripts/alert-payload-lib.sh` names the renderer as a user.
  `scripts/verify-alerts.sh` exited 0.
- **Docs and tests.** `docs/owner-request.md` says the live email shares the closing wording, not
  "prints the same draft". `docs/operations.md` states `progress.md` is append-only with no
  separate index or archive file; that closes the archive question with no script change.
  `README.md` and `docs/mcp.md` name `scripts/verify-linux-checkout.sh`, which now uses its own
  NuGet volume. `scripts/test-shard-weights.tsv` is regenerated by
  `scripts/measure-test-classes.sh` with the generator's exact header. New `GateScriptTests`
  checks the shard default, the bad override, readiness and cleanup; `OwnerHandoverTests` checks
  the static record count.
- **Checks.** Focused Docker runs covered the changed test classes; `LineEndingCheckTests` passed
  4 of 4 after the index-only case was added. The default `./scripts/verify-all.sh suite secrets`
  run exited 0 in 888 s (log `artifacts/verify-all-20261231T042326Z-1788.log`): 4 shards passed
  215, 550, 361 and 351 tests, the secret scan found no leaks and no shard container was left.
  An earlier 4-shard run that day (log `artifacts/verify-all-20261231T020426Z-51670.log`) failed
  one `PiiRedactorTests` regex timeout while another gate used the host CPU; the rerun passed.
- **Still blocked.** A pull request from `follow-ups-9` to `main` still needs GitHub credentials;
  this machine has no `gh` CLI and no GitHub login. Six owner checks stay open; no email was sent.


### 2026-12-31 (review follow-ups: integer guards, one owner count, renderer reasons, gate lock)

- **Positive integers only.** `scripts/validation-lib.sh` has `is_positive_integer`.
  `scripts/verify-all.sh` and `scripts/close-owner-check.sh` use it, so `0`, `00` and `07` are
  refused as usage errors. `GateScriptTests` and `OwnerHandoverTests` cover the leading-zero cases.
- **One owner for the owner checklist.** `scripts/owner-checklist.sh` now takes the check titles,
  the count and the `--only` range from `scripts/handover-lib.sh`. A check added to
  `docs/operations.md` without a checklist routine stays OPEN with a message. `OwnerHandoverTests`
  adds check 7 in a temporary copy and checks that the checklist and `scripts/handover-status.sh`
  list it.
- **Count-free docs.** `docs/operations.md` and `README.md` no longer say "six" for the owner
  checks. The README weights note names the suite log in the file header instead of a date.
  `TestShardTests` checks that the committed TSV header equals the generator header exactly.
- **Renderer refusals.** `scripts/alert-payload-lib.sh` adds `alert_url_refusal_reason` with one
  reason per case: not an https URL, a URL with no host, an example host, a placeholder host or a
  rehearsal host. `scripts/render-alertmanager-config.sh` prints only the host, never the full URL.
  `AlertRoutingTests` runs the renderer on each bad URL and on a good one. `scripts/verify-alerts.sh`
  exited 0.
- **Gate readiness and lock.** `scripts/verify-all.sh` probes `pg_isready` over loopback TCP and
  checks all shards in each round. A run holds `artifacts/verify-all.lock`; a live lock stops a
  second run before it touches any container, and a dead lock is taken over. `GateScriptTests`
  covers the lock, the stale lock and the exit codes. `scripts/verify-linux-checkout.sh` warns when
  the working tree has uncommitted changes because it reads HEAD only.
- **Small cleanup.** `scripts/check-line-endings.sh` has one flattened pinned-file rule.
  `README.md` and `docs/mcp.md` document the 4-shard default and `RMA_GATE_SHARDS`; `GateScriptTests`
  checks both files name the variable.
- **Checks.** Focused Docker run: 78 of 78 tests passed in 174 s (the changed test classes).
  `./scripts/verify-all.sh suite secrets` exited 0 in 823 s (log
  `artifacts/verify-all-20261231T062010Z-934.log`): 4 shards passed 216, 551, 361 and 351 tests,
  the secret scan found no leaks, the lock was removed and no shard container was left.


### 2026-12-31 (review cycles: host lock library, gap guard, refusal reasons, cleanup order)

- **Host-wide gate lock.** The lock now lives in `scripts/gate-lock-lib.sh` and defaults to
  `/tmp/rma-verify-all.lock`, outside every checkout and independent of `TMPDIR`; `RMA_VERIFY_ALL_LOCK`
  moves it for tests and every run on the machine must use the same value. The lock clears an empty
  or non-numeric owner folder, takes over a dead PID or a recycled PID whose `/proc` start time
  differs, and stays held in `scripts/verify-all.sh` cleanup until the shard containers, network and
  copied tree are gone. `GateScriptTests` covers live, dead, empty, malformed, recycled and
  cleanup-held cases.
- **Contiguous owner checks.** `scripts/handover-lib.sh` parses the Owner handover headings once and
  refuses a numbering gap with exit 2; `owner-checklist.sh`, `close-owner-check.sh`,
  `handover-status.sh` and `handover-report.sh` all stop on a gap. `OwnerHandoverTests` adds a gap
  case and the added-check case.
- **Renderer refusals.** `scripts/render-alertmanager-config.sh` takes every refusal and the no-host
  message from `alert_url_refusal_reason`, prints only the host and one reason, and its header lists
  the reasons. `AlertRoutingTests` covers non-https, example, placeholder, rehearsal and no-host
  URLs plus a good one.
- **Docs and small fixes.** `README.md` and `docs/mcp.md` document the shard default, the lock and
  `RMA_VERIFY_ALL_LOCK`; `docs/operations.md` states the contiguous numbering rule. README wraps at
  the page width, and the pinned-file rule in `scripts/check-line-endings.sh` is one flattened
  branch.
- **Checks and review cycles.** Focused Docker runs passed 79 of 79 tests. The final
  `./scripts/verify-all.sh suite secrets` exited 0 in 1084 s (log
  `artifacts/verify-all-20261231T072342Z-399.log`): 4 shards passed 216, 552, 361 and 351 tests, the
  secret scan found no leaks, the lock was removed and no shard container was left. Review cycles 1
  to 3 found and fixed the lock location, empty lock recovery, `/proc` fallback coverage, cleanup
  release order and repeated test setup; cycle 4 found no code defect.


### 2026-12-31 (review cycle 6: renderer test assertion)

- `tests/AIEnabledRma.Tests/AlertRoutingTests.cs` checks that the renderer names
  `alert_url_refusal_reason` and not the removed `alert_url_allowed` mention, and the comment in
  `scripts/render-alertmanager-config.sh` names the same helper.
- Focused Docker run: 29 of 29 tests passed (`AlertRoutingTests`, `GateScriptTests`);
  `scripts/verify-alerts.sh` exited 0.


### 2026-12-31 (follow-ups: lock-scoped names, no-/proc test, gate cleanup docs)

- **Lock-scoped container names.** A run with a non-default `RMA_VERIFY_ALL_LOCK` now adds a short
  hash suffix from the lock path to its container and network names (`gate_lock_name_suffix` in
  `scripts/gate-lock-lib.sh`). The default lock keeps `rma-verify-all` and `rma-verify-all-pg`.
  Two runs with different lock values can no longer remove each other's containers.
- **No-`/proc` fallback test.** `RMA_GATE_PROC_ROOT` changes the proc lookup folder for tests.
  `GateScriptTests` now exercises the fallback on every host: a live PID with a different start
  marker still holds the lock when the proc lookup is absent. `TestRepo` clears the variable.
- **Test cleanup.** The fake Docker setup and lock fixture in `GateScriptTests` moved into
  `GateFixture`, `WriteFakeDocker` and `InitGateRepo`. The test also records fake Docker calls and
  checks that the scoped network, shard container name and network removal match.
- **Docs.** `README.md`, `docs/mcp.md` and `docs/operations.md` describe scoped names, how to check
  a reported lock owner, clean up leftover shard containers and networks, and why the lock stays
  held until cleanup finishes.
- **Checks.** Focused Docker run passed 29 of 29 tests (`GateScriptTests`, `LineEndingCheckTests`);
  `scripts/check-line-endings.sh` passed after staging.

- **CI environment leak.** `TestRepo.RunScript` now clears the GitHub Actions provenance variables
  (`GITHUB_ACTIONS`, `GITHUB_REPOSITORY`, `GITHUB_SERVER_URL`, `GITHUB_RUN_ID`,
  `GITHUB_RUN_ATTEMPT`, `GITHUB_EVENT_NAME`, `GITHUB_REF`), so a test that checks local manifest
  defaults does not inherit the runner's pull-request values. With those variables set, focused
  `ReleaseEvidenceTests` passed 15 of 15.

### 2026-12-31 (mutation budgets: domain-policy and domain-webhooks)

- **Why the optional shards failed.** The budgets in `mutation/baseline.json` for `domain-policy`
  (95 mutants, 1 survivor) and `domain-webhooks` (18 mutants, 1 survivor) were measured with
  Stryker 5.1.0 before the provider-id filing/merge code and the shared warranty guard/matcher
  changes. At the pinned 5.2.0, CI run `53003833401` (at `1dd147d`) and run `52998298000` (at
  `23f11ab`) agree mutant for mutant: policy 100 tested with 4 survivors, webhooks 66 tested with
  25 survivors.
- **Tests added.** `RmaPolicyEvaluatorTests` adds a suffix whole-word check and a direct
  `WarrantySelector.SelectGoverning` null guard test. `WebhookEventLedgerTests` adds the
  blank-provider, advisory-lock, first-link and provider merge tests for money/currency and
  explanation rules. It also adds a cancelled duplicate delivery test: it cancels the token after
  the duplicate insert returns zero rows and requires the cancellation rather than a handled
  answer. That test kills the explicit `RollbackAsync`; the other new tests kill the former policy
  and webhook survivors. The tests share the migrated database template, seed and review item
  helpers, and a theory covers each merge field. The review pass removed six redundant per-test
  migrations, because the shared template is already migrated, and moved the database setup
  behind one helper.
- **Budget.** `mutation/baseline.json` records the two local Stryker rounds that agree mutant for
  mutant: policy 100 mutants with 2 equivalent survivors; webhooks 66 mutants with no survivors.
  `MutationGateTests` uses one helper for both budgets, checking the counts, `noCoverage`, the
  README Stryker version and budget wording, and the project-specific phrases. The README run
  references at `1dd147d` are replaced with the local run date; `scripts/mutation-summary.sh`
  prints the baseline counts, survivor keys and a README sentence template from two agreeing
  reports. It
  reads both reports once through `mutation-report.pl summary` and notes that its timeout count
  comes from the first report.
- **Checks.** Two local Stryker rounds of `domain-policy` and `domain-webhooks` produced agreeing
  reports (logs `artifacts/mutation-run1.log` and `artifacts/mutation-run2.log`; reports in
  `artifacts/mutation-run1` and `artifacts/mutation-run2`): webhooks 66 tested, 66 detected,
  none surviving; policy 100 tested, 98 detected, 2 surviving (`RmaPolicyEvaluator.cs:222:9` and
  `RmaPolicyEvaluator.cs:300:18`), none unexecuted. After the webhook test cleanup, two more local
  rounds (`artifacts/mutation-rerun1` and `artifacts/mutation-rerun2`; logs
  `artifacts/mutation-rerun1.log` and `artifacts/mutation-rerun2.log`) agree with each other and
  with the earlier rounds on all 66 and 100 mutants. Focused Docker run: `MutationGateTests` and
  `WebhookEventLedgerTests` 87 passed against a throwaway PostgreSQL container.
  `scripts/check-line-endings.sh` passed, with `scripts/mutation-summary.sh` staged as mode
  `100755`; the full local gate `./scripts/verify-all.sh suite secrets` passed (exit 0 in 1238 s,
  log `artifacts/verify-all-20270101T052241Z-1737.log`), shards 216, 574, 361 and 351 tests
  (1,502 total, none skipped), EF model check and dependency audit clean, and the secret scan
  found no leaks in 548 commits.
- **Later gate attempt.** After the review commit, `./scripts/verify-all.sh suite secrets` exited 1
  in 4,559 s (log `artifacts/verify-all-20270101T161714Z-35138.log`): shards 2-4 passed with 575,
  361 and 351 tests, while shard 1 had 212 passed and 4 `BrowserChatTests` timeouts waiting for
  `/health/ready` under host load. The follow-up `auth` run exited 1 in 329 s because the recreated
  Keycloak container stayed unhealthy during slow startup (log
  `artifacts/verify-all-20270101T173433Z-82421.log`), so `images` and `restore` did not run. The
  earlier full pass above is the last complete pass.

### 2026-12-31 (merged main tip gate: suite and secrets)

- Ran `./scripts/verify-all.sh suite secrets` on the merged main tip `5b9edab` ("Merge pull
  request #28 from follow-ups-9") after the host load from another project's gate dropped.
- **Result: exit 0 in 798 s** (log `artifacts/verify-all-20261231T234058Z-411.log`). All four
  test shards passed: 216, 552, 361 and 351 tests (1,480 total, none skipped). The EF model
  check and dependency audit passed with no vulnerable packages. The secret scan found no
  leaks after scanning 547 commits. The lock, shard containers, network and copied tree were
  removed.

### 2027-01-01 (full gate on fix/mutation-survivors)

- **Run.** Ran `./scripts/verify-all.sh suite secrets auth images restore` on branch
  `fix/mutation-survivors` at `3afd150` with a clean worktree and the local stack healthy. The
  command exited 1 in 1,607 s (log `artifacts/verify-all-20270101T204802Z-1000.log`).
- **Steps that passed.**
  - `suite`: the line-ending and script-mode check passed (574 tracked files); the build had 0
    warnings; the EF model check found no pending changes; all four test shards passed with 216,
    575, 361 and 351 tests (1,503 total, none skipped); the dependency audit found no vulnerable
    packages.
  - `secrets`: gitleaks scanned 550 commits and found no leaks.
  - `auth`: the realm import, client-credentials, refusal, operator sign-in, preflight and PKCE
    checks all passed.
  - `images`: the three images built and passed their boot checks with the `3afd150` label, the
    production pack resolved, every alert rule fired, and the proxy check passed both HTTPS routes.
- **Step that failed: `restore`.** The drill stopped at its first check because `age` and
  `age-keygen` were not on PATH. This is a missing host tool, not a code defect; the script prints
  the `scripts/with-age.sh` command that supplies it.
- **Restore rerun with the wrapper.** `./scripts/with-age.sh ./scripts/verify-all.sh restore`
  downloaded age v1.4.0 (windows-amd64), verified its SHA-256, and passed (exit 0 in 152 s, log
  `artifacts/verify-all-20270101T211520Z-891.log`): all 18 restore-drill checks passed, including
  the encrypted off-host fetch, restore into a scratch database, migration and row-count
  comparison. The wrapper deleted the download after the run.
- **Cleanup.** After both runs, no gate or restore containers and no gate lock were left behind.

### 2027-01-01 (review fixes and full gate attempt on fix/mutation-survivors)

- **Review fixes.** `scripts/mutation-summary.sh` now prints "at the pinned Stryker <version>" in its
  README template and says "1 survivor" when one survivor is allowed. `README.md` shows the
  optional `[measured-date]` argument. `MutationGateTests` checks the printed survivor keys, the
  Stryker phrase and the singular wording, and adds
  `The_summary_readme_template_passes_the_budget_wording_check` to pin the zero-survivor sentence
  (commit `1e6f49a`).
- **Focused run.** `MutationGateTests` passed 65 of 65 in a throwaway SDK container against its own
  PostgreSQL container. The summary script output on `artifacts/mutation-rerun1` and
  `artifacts/mutation-rerun2` matches the README paragraphs for `domain-webhooks` and
  `domain-policy`. `scripts/check-line-endings.sh` passed (574 tracked files).
- **Full gate attempt.** `./scripts/with-age.sh ./scripts/verify-all.sh suite secrets auth images
  restore` exited 1 in 3,687 s (log `artifacts/verify-all-20270101T215317Z-22157.log`) while other
  projects' containers kept host CPU near 100% (`ibegames-gate-26971`, `omniretail-e2e-pg-45974`,
  `omniretail-db`). The suite failed in two shards: shard 1 had 212 passed and 4
  `BrowserChatTests` timeouts (`/health/ready` did not answer within 90 seconds, or the test
  exceeded its 300000 ms limit); shard 3 had 350 passed and 11 `PublishLayoutTests` failures
  because the shared publish of Web, Rag and Mcp did not finish within 20 minutes. Shard 2 passed
  576 tests and shard 4 passed 351 tests (1,504 total, 1,489 passed, 15 failed). Because the suite
  failed first, `secrets`, `auth`, `images` and `restore` did not run in this attempt. The earlier
  full pass on `3afd150` in the entry above remains the last complete pass; the changes after it
  are a helper template, README wording and tests.
- **Cleanup.** No gate containers or gate lock were left behind, and the age download was deleted.

### 2027-01-02 (full gate pass on fix/mutation-survivors)

- **Full gate.** `./scripts/with-age.sh ./scripts/verify-all.sh suite secrets auth images
  restore` exited 0 in 2,489 s (started 2027-01-02T02:33:17Z; log
  `artifacts/verify-all-20270102T023326Z-68335.log`). The run used the working tree at base commit
  `1018854` with the uncommitted review fixes to `scripts/mutation-summary.sh` and
  `tests/AIEnabledRma.Tests/MutationGateTests.cs`. Host CPU load fell from 82% to 58% before the
  run started, and the other projects' containers were gone.
- **suite.** All four shards passed: shard 1 passed 216, shard 2 passed 576, shard 3 passed 361,
  shard 4 passed 351 (1,504 total, 0 failed, 0 skipped). The build, EF model check, line-ending
  check and dependency audit also passed.
- **secrets.** gitleaks scanned 553 commits (9.46 MB) and found no leaks.
- **auth.** All checks passed (realm import, both flows and the refused tokens).
- **images.** All checks passed (image builds, labels at `1018854`, corpus hosts, production web).
- **restore.** All 18 restore-drill checks passed, using the age supplied by `scripts/with-age.sh`.
- **Cleanup.** No gate containers or gate lock were left behind, and the age download was deleted.
  The local `aienabledrma-keycloak` container was left healthy.

### 2027-01-02 (follow-ups after the full gate)

- **Verified changes committed and pushed.** Commit `d546f37` carries the shared budget wording helper,
  the consecutive-runs template wording and the recorded full gate pass; pushed to
  `origin/fix/mutation-survivors`.
- **Gate tree record.** `scripts/verify-all.sh` now prints the commit, the tree state (clean or
  dirty with its changed path count) and a checksum of the working-tree files at the start of every
  run, so a log can no longer name a commit that did not contain the code it tested.
- **Gate timing and load.** Each step prints the host load (`/proc/loadavg` on Linux, CPU load on
  Windows) and the time the previous step took; the log ends with the last step time and wall time.
  `BrowserChatTests` waits 180 s for `/health/ready` by default (was 90 s) and
  `PublishLayoutFixture` waits 30 minutes by default (was 20); `RMA_BROWSER_START_TIMEOUT_SECONDS` and
  `RMA_PUBLISH_TIMEOUT_MINUTES` override them. Those two waits were what failed under CPU load on
  2027-01-01.
- **Auth gate runs in its own stack.** `scripts/verify-auth.sh` defaults to
  `COMPOSE_PROJECT_NAME=aienabledrma-auth-gate`, `POSTGRES_DATA_DIR=./data/pgdata-auth-gate` and ports
  18080/15080/15432, so it no longer recreates or stops the development stack. Verified with
  `./scripts/verify-auth.sh`: exit 0, 84 checks passed, all in the auth-gate project; the development
  `aienabledrma-keycloak` container stayed up and healthy. The auth-gate containers and data
  directory were removed after the run.
- **Budget wording for every shard.** A new test,
  `Every_budget_paragraph_matches_its_baseline_counts_and_survivor_wording`, reads the README
  paragraph of all nine `mutation/baseline.json` projects and checks the mutant count, survivor
  wording and no-test-executed phrase. The stricter template check remains on `domain-policy` and
  `domain-webhooks`.
- **Local compose healthchecks.** `keycloak` now checks the imported realm's discovery document
  returns 200 instead of only opening TCP port 8080; `mcp-http` has a `/health` healthcheck. Compose
  config validates, and the Keycloak probe command returned 200 on the running container.
- **Owner-blocked items still blocked.** The real-provider eval, the Dataverse tenant import and the
  Stripe test-mode run need owner accounts, keys or tenant data that are not on this host; they were
  not run.
- **Name-pass default decided.** `README.md` records the 2027-01-02 decision to keep
  `Privacy:NamePass:Enabled` off by default, based on the measured 6 of 6 cue-less names masked,
  zero extra placeholders on seven statements with no person, one extra completion per triage and
  the 986 MB model the pack does not carry. No live model run was done this round; the local Ollama
  container has no model pulled.
- **Fast pre-push check.** `scripts/pre-push.sh [base]` runs line endings, shell syntax,
  `git diff --check`, a locked SDK build and the tests the diff reaches, using
  `scripts/mutation-touched.sh` for the mutation mapping; browser, publish-layout, scale and live
  database tests stay in the full gate. Verified with `bash scripts/pre-push.sh HEAD~1`: exit 0,
  build succeeded, 99 tests passed.
- **Progress index and log cleanup.** `progress.md` has an index; `scripts/prune-artifacts.sh` lists
  old gate logs and removes them with `--delete`, keeping the newest 10 and every log named in
  `progress.md`. A dry run listed 17 logs to remove and 46 to keep; nothing was deleted.
- **Checks.** Focused Docker run of `MutationGateTests`, `GateScriptTests`,
  `DevelopmentComposeTests`, `AuthRunbookTests`, `RealmGateClientTests`,
  `ProductionPackReadinessTests`, `KeycloakBrowserClientTests` and `ComposeImagePinTests`:
  127 passed, 0 failed, 0 skipped (exit 0). `scripts/check-line-endings.sh` passed (576 tracked
  files) and `git diff --check` passed. The full gate was not rerun after these changes.

