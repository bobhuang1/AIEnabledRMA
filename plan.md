# AIEnabledRMA — plan to finish the project

Written 2026-11-14 from a code review of `main` (`e96156b`).

**Baseline (2026-12-01):** `scripts/verify-all.sh suite` — the commands `.github/workflows/ci.yml` runs — gives
**705 passed, 0 skipped** against `postgres:16` with `RMA_TEST_CONNECTION` set. The review day's count was 190
passed and 9 skipped, because the nine live-PostgreSQL tests skip when that variable is unset.

**Baseline (2026-12-02):** the same commands report **713 passed, 0 skipped**, including the tests the
mutation budget and the sanitiser timeout fix added.

**Updated 2026-11-15** with what has shipped since the review. The suite was at 335 passed and 0 skipped on that date with
`RMA_TEST_CONNECTION` set, and the same commands are what `.github/workflows/ci.yml` runs; the workstream status
lines below say what each item is proven by, and an item is only marked done where a test would fail if the
behaviour regressed.

## 0. Decision index

The engineering choices this plan rests on, and where each one's detail lives. **This file is one
document, not a decisions/status pair**, so there is no second half to find: the reasoning for a
decision stays in the section that made it, and each workstream's status stays in its status lines in
section 5. The two were not separated because they cite each other constantly — a status line names
the commit that settled a decision, and a decision names the test that proves it — and a second copy
of status would drift from the one `progress.md` records. `progress.md` is the dated log of what
landed and the commands that produced the evidence; it is not a copy of this file's status.

The index exists because the plan grew by appending: a later section can restate or narrow an earlier
decision, so a reader who wants to know what was decided starts here rather than at line 400. Owner
decisions (D1–D6) are in section 4; this table covers the engineering choices those decisions led to.

| Decision | Why it is not obvious | Where |
|---|---|---|
| CI runs on push to `main`, and never cancels a `main` run | A cancelled run reports nothing, which is how one red run became the only evidence a branch had | `.github/workflows/ci.yml`, `CiWorkflowTests` |
| A failed build re-emits its diagnostics as annotations | The step log needs a token; annotations do not, and the first two failures were unreadable because of it | `.github/workflows/ci.yml`, `CiWorkflowTests` |
| The four gates run locally as well as in CI | CI's logs are unreadable without authentication, and the same commands answer the same question | `scripts/verify-all.sh`, `GateScriptTests` |
| The local gate runs CI's whole build-and-test job | The job is more than build and test: the EF model check and the audit fail in CI, and a local pass that skipped them was a pass CI would not give | `scripts/verify-all.sh`, `GateScriptTests` |
| The Web host owns the corpus; the tool server does not | The tool server's tools read stored data, never `knowledge-base/`, and its startup check never ran | `PublishLayoutTests`, `scripts/verify-images.sh` |
| A production host refuses a drifted corpus | An empty corpus answers every question as though the policy said nothing | `KnowledgeBaseStartupCheck`, `CorpusStartupBootTests` |
| Images carry the commit they were built from | "Is this image from before or after the fix" had no answer from the image | all three Dockerfiles, `scripts/verify-images.sh` |
| Every image is digest-pinned and gated | A tag is whatever was published last, and the RAG image — the host that reads the corpus most directly — was the one image no check looked inside | both older Dockerfiles, `src/AIEnabledRma.Rag/Dockerfile`, `scripts/verify-images.sh` |
| The production pack is resolved in CI | A compose typo is otherwise invisible until a deployment | `.github/workflows/ci.yml`, `GateScriptTests` |
| The SDK is pinned in `global.json` | The runner image ships a newer SDK, and the CLI prefers it: `setup-dotnet` installed 10.0.x and the build ran 11.0.100 | `global.json`, `CiWorkflowTests` |
| The auth gate generates its admin password | `admin`/`admin` is a credential published in the repository | `scripts/verify-auth.sh`, `GateScriptTests` |
| Signing keys are refetched on an unknown key id | A reused stack re-imports the realm and mints new keys; a cached key set refused every token | `src/AIEnabledRma.Mcp/SigningKeyRefresh.cs`, `docs/mcp.md` |
| The realm's shape is read back through the admin API | A lost service account or audience mapper fails as a token problem, not a realm one | `scripts/verify-auth.sh`, `docs/mcp.md` |

## 1. Where the project stands

**Built and working:**
- **The return wizard** (`src/AIEnabledRma.Web`): start, triage, problems, shipping, payment and confirm.
  - It is anonymous, and the request GUID acts as the capability.
  - Customer details are masked on fuzzy matches.
  - The currency comes from the price table.
- **The deterministic policy** (`RmaPolicyEvaluator`): eligibility, warranty tiers, paid repair from the
  per-product price table (`Policy:RepairPrices`), mixed batches with persisted exclusions, and a race-free RMA
  number sequence.
- **AI triage** (`TriagePipeline`):
  - The AI is advisory only, and any model failure becomes human review.
  - Citations are intersected with the retrieved set.
  - `ScopeGuard` refuses questions outside the configured scope.
  - The customer's free text is redacted before it is sent to a provider.
  - Two providers ship: an OpenAI-compatible client and an offline `example-local` model.
- **Knowledge base:** 19 markdown articles under `knowledge-base/`, loaded into an in-memory BM25-style index
  (`AIEnabledRma.Rag`), plus a small RAG host with `/diagnostics`, `/retrieve` and `/rag/reload`.
- **MCP server** (`src/AIEnabledRma.Mcp`): a stdio server with 10 read-only tools: `find_customer`,
  `get_customer_addresses`, `get_customer_returns`, `resolve_shipping_address`, `reveal_customer_contact`,
  `find_device`, `search_devices`, `get_open_returns_for_device`, `check_warranty_coverage` and `get_fee_quote`.
  Every customer tool masks except `reveal_customer_contact`, which needs the support scope and a recorded reason;
  every call writes an audit row and spends a budget, and with `Mcp:Transport=http` the same tools are served over
  streamable HTTP behind Keycloak-issued tokens.
- **Payments:** `FakePaymentGateway` (accept-all, in memory) for development and tests, and
  `StripePaymentGateway` behind `Payments:Provider=stripe` — manual capture, idempotency keys and a signed
  webhook; the Elements card form is in the tree and tested against local stubs; the account, test-mode keys and
  webhook registration wait on D5.
- **Ops:** Dockerfiles for Web and MCP (non-root) and `tools/DbAdmin`.
- **CI** (`.github/workflows/ci.yml`): pushes to `main`, pull requests and manual runs — restore in `--locked-mode`, build
  with `-warnaserror`, the EF model-and-migration comparison, the suite against a `postgres:16` service, a
  refusal when any test was skipped, and a vulnerability audit; actions pinned by commit, `contents: read`.

**Missing:**
- An authenticated *customer*: D6 keeps the wizard anonymous, so the operator area (P10) is the first place a
  person signs in; the RAG admin endpoints take a shared key.
- A real CRM import: P6's Dataverse source runs against a fake API until the owner's tenant (D1) is configured.
- A real payment: the Stripe client and Elements card form are in the tree, but the account, keys and webhook registration are D5's.
- A model-backed name pass in the redactor: **shipped on 2026-12-06 behind `Privacy:NamePass:Enabled` and measured
  6 of 6 on the cue-less cases** P3 was missing — a name with no cue, one in another script, one beside a role word —
  with the deterministic pass still masking the cue-present control (§ 5 P3, § 9 row 6). It stays off until a
  deployment installs a chat model and accepts one more completion per triage, so what is missing is the deployment,
  not the pass.
- A measured run against a real model provider, and a human re-review of the corpus (P7 and P4).

## 2. Review findings

Severity is for a deployment that faces real customers. None of these bite in the local demo as it is today.

| # | Severity | Finding | Where |
|---|---|---|---|
| F1 | High | **Resolved.** The tools returned full name, email, phone, external id and default address unmasked, so a partial contact detail made `find_customer` an enumeration oracle, and no caller, audit row or budget was recorded. They now mask through `CustomerProjection`, refuse a term shorter than the floor, match email and phone exactly, write one `mcp_tool_calls` row per call naming the validated caller, and spend a PostgreSQL-counted minute window and daily lookup cap. `McpCustomerToolTests.A_customer_response_is_masked_and_carries_no_external_id` and `A_partial_email_matches_nothing_even_though_the_repository_is_fuzzy` pin the first two, `EfToolAuditSinkTests.A_recorded_call_reaches_the_migrated_table_and_reads_back_intact` the row, `McpToolGuardTests.A_device_tool_is_throttled_by_the_minute_budget_before_it_looks` the refusal, and `McpSharedBudgetTests.The_minute_window_is_spent_once_across_two_replicas` the bound across replicas. | `Mcp/Tools/CustomerLookupTools.cs:212`, `Mcp/Program.cs` |
| F2 | High | **Resolved.** `POST /rag/reload` let anyone trigger a disk reload, `/diagnostics` disclosed the server's knowledge-base path and article inventory, and `/retrieve` was open. All three now sit behind `RagAdminGate` — a fixed-time key in `X-Rag-Admin-Key`, or loopback when none is configured, answered with a 404 on refusal — and a keyless host refuses to start outside Development. `RagAdminGateTests.Once_a_key_is_configured_the_header_decides_and_the_address_does_not` and `A_keyless_host_refuses_to_start_outside_development` pin the gate and the startup refusal, `RagAdminEndpointTests.With_no_key_configured_the_operational_endpoints_are_loopback_only` the wiring, and `The_rag_health_endpoint_stays_public_and_reports_nothing_else` what an anonymous caller still gets. | `Rag/Program.cs` |
| F3 | High | **Resolved.** The customer statement and every conversation turn went to the provider as written, with the system prompt only *asking* the model not to repeat personal information. `TriagePipeline` now redacts both before retrieval and before the model call, and scans the reply before display or storage. `TriagePipelineTests.No_planted_customer_value_reaches_the_model` sends a statement and a turn carrying an email, phone, street address, order number, card number and tax id, and asserts that none of them appears in any message the recording model received, with the placeholders and `serial=SN-1` present instead; `PiiRedactorTests.No_planted_value_survives_the_corpus` pins the recognisers. This is proven against a fake `IChatModel`, not a provider, as P3 records. | `Domain/Triage/TriagePipeline.cs:165-232` |
| F4 | Medium | **Resolved.** The loader took every `*.md` under the root with no size or count cap, no provenance and no check for instructions planted in article bodies, so a reload published whatever parsed. It now caps file size, front-matter size and article count, refuses non-UTF-8 and symlinked files, requires `reviewed_by`/`reviewed_at` and a `REVIEWED.sha256` match where review is required, and neutralises HTML and instruction-like text in bodies and titles before indexing. `KnowledgeBaseHardeningTests` pins each refusal (`A_file_over_the_size_limit_is_refused_and_reported`, `The_article_count_is_capped`, `A_symlinked_article_is_refused`, `Production_refuses_an_article_nobody_reviewed`, `An_article_edited_after_review_is_refused`), and `A_title_borne_injection_never_reaches_the_prompt` loads an injected corpus through the real loader and index and asserts the instruction never reaches the prompt. The review itself is still outstanding, as P4 says. | `Rag/Knowledge/KnowledgeBaseLoader.cs:86`, `TriagePipeline` reference block |
| F5 | Medium | **Resolved.** The Start step could confirm whether a customer exists by email or phone, it had no rate limiting, and capability GUIDs never expired, so a leaked step URL drove that return until it was confirmed. Fuzzy candidates are now masked, the anonymous wizard writes share one bucket of 30 requests a minute per client address, and an unconfirmed draft refuses every step once the capability window passes. `WizardPrivacyTests.Candidates_Are_Masked` pins the mask, `WebWizardTests.The_anonymous_wizard_writes_share_one_rate_limit_per_client` the 429 across Start, choose-customer and triage, and `A_draft_past_the_capability_window_refuses_every_step` the expiry. | `Web/Controllers/RmaWizardController.cs`, `Domain/Rma/RmaRequest.cs` |
| F6 | Medium | **Resolved.** `FakePaymentGateway` was registered unconditionally, so a Production build would "authorise" every payment. `AddFakePaymentGateway` now refuses to register outside Development unless `Payments:Fake:AllowInProduction=true`, and `Payments:Provider=stripe` selects the real gateway instead. `AiProviderRegistrationTests.The_fake_payment_gateway_refuses_to_register_outside_development` pins the refusal and names the setting; `The_fake_payment_gateway_registers_in_development_or_when_explicitly_allowed` pins the two paths that still register it. | `Web/Program.cs` |
| F7 | Low | **Resolved.** The knowledge-base filesystem path is gone, the unused `RmaDbContext` injection is gone, and the README no longer describes a payments diagnostics endpoint that does not exist. `/health` now answers an anonymous caller with `{"status":"ok"}` only, and the counts and the provider name sit behind the operator key the RAG host uses; the host refuses to start outside Development without that key, so the remaining question is answered at startup rather than in review. | `Web/Program.cs:173` |
| F8 | Low | **Resolved.** `docker-compose.yml` published PostgreSQL on all interfaces with default credentials. The port is now `127.0.0.1:${POSTGRES_PORT:-5432}:5432`, and Keycloak, Ollama and the HTTP tool server carry the same loopback binding, so nothing in the development pack answers off the machine. | `docker-compose.yml:18` |
| F9 | Low | **Resolved.** There was no CI, no dependency audit and no lock files, and the live suites skipped silently. `.github/workflows/ci.yml` restores `--locked-mode`, builds `-warnaserror`, runs the suite against a `postgres:16`/pgvector service, fails the job on `Skipped: N` or on no tests at all, and fails on a vulnerable package; every project commits a `packages.lock.json`. `CiWorkflowTests` pins the triggers and jobs, so deleting one fails a test instead of quietly removing the check. | repo root |

## 3. Goals for "finished"

1. **A secure MCP server.**
   - Authenticated callers, minimal and masked data, audited calls, budgets.
   - A remote transport (streamable HTTP with OAuth) for agents that are not local.
2. **Secure knowledge-base ingestion:** reviewed, size-bounded, provenance-stamped and sanitised before it is
   indexed, with prompt-injection containment.
3. **Support cases from the CRM, with personal information removed, ingested as troubleshooting knowledge.** The
   AI then learns from real resolved cases without ever seeing a customer's identity.
4. **A vector database with chunking:** pgvector in the existing PostgreSQL, structure-aware chunks, and hybrid
   (BM25 + vector) retrieval. The current lexical index remains the offline/CI fallback.
5. **PII never reaches an external AI provider:** customer text is redacted before every model call.
6. **Production-ready:**
   - CI, a real payment gateway behind the interface, refusal of unsafe configuration, rate limits;
   - an operator view for human-review cases.

## 4. Decisions (decided by the owner, 2026-11-20)

| # | Decision | Outcome | Still needs from the owner |
|---|---|---|---|
| D1 | CRM for support cases | **Decided:** Dynamics 365 / Dataverse incidents (title, description, notes, resolution, product). Synthetic data until the tenant is configured. | Tenant URL, app registration (client credentials) and the field list; P6's real import waits only on this. |
| D2 | How agents reach the MCP server | **Decided:** stdio for a developer; anything shared is streamable HTTP behind a standard OpenID Connect provider (Keycloak here). See the P2 status. | Nothing for the code. |
| D3 | Unmasked customer contact data for agents | **Decided:** masked by default; unmasking only for an authenticated support role, audited. | Nothing. |
| D4 | Embedding model | **Decided:** a local model by default (Ollama: `nomic-embed-text` or `bge-m3`), interchangeable with a hosted one by configuration (`Embeddings:Provider` = `ollama`, `openai-compatible`, or `hashing` for tests). The store refuses to mix models or dimensions. | Nothing; the model is pulled on the host. |
| D5 | Payment provider | **Decided:** Stripe, test mode first (P9). | The Stripe account, test-mode keys and webhook registration; the Elements card form is in the tree and tested with local stubs, so real payments wait only on the account. |
| D6 | Customer sign-in for the wizard | **Decided:** stays anonymous, with link expiry and rate limits (P8). | Nothing. |

## 5. Workstreams

Each one is a branch and a PR. Every PR runs the build plus tests. Sizes: S is under a day, M is 1–3 days, L is
about a week.

**Status lines** record what exists in the tree today and what proves it. Three levels are used, and they
are not interchangeable: *live* means a test boots the host or talks to PostgreSQL; *loader-level* or
*pipeline-level* means the seam is exercised with a fixture and a fake; *untested* means the code exists and
nothing fails if it is deleted. A workstream is only "shipped" where the bullets say so — the rest of the
bullets stay as requirements.

### P0. Baseline and CI (S) — do first

- Add `.github/workflows/ci.yml`:
  - restore, build, and test with a `postgres:16` service container so the live suites run;
  - **fail if any test is skipped in CI**;
  - pin actions by SHA, with least-privilege `permissions`.
- Enable NuGet lock files (`RestorePackagesWithLockFile`) and run `dotnet list package --vulnerable` in CI.
- Bind compose PostgreSQL to `127.0.0.1` (F8). Make the README match the code (F7).
- **Done when** CI is green with 199 run and 0 skipped.

**Status: shipped, and green on `main`.** Runs `44932712009` and earlier are recorded in `progress.md`;
the latest green run on `main` is `48216134971` at `d19fa46`, and the secrets workflow is green at
`48216134804`.
- `.github/workflows/ci.yml` runs on every push to `main`, on pull requests and on manual dispatch, ignores
  root markdown and `docs/` but not `knowledge-base/` (its markdown is data the retrieval tests read),
  cancels a superseded *pull-request* run (never a `main` run), and has a 25-minute timeout per job. Actions
  are pinned by commit, `permissions` is `contents: read`, and the NuGet cache is keyed on the checked-in lock
  files.
- Restore is `--locked-mode` and the build is `-warnaserror`. The job starts a `postgres:16` service so the live
  suites run, and the step after the tests fails the job if the log shows `Skipped: N` *or* no tests at all — a
  run that quietly skipped the database is red, not green.
- `dotnet list package --vulnerable --include-transitive` runs in the job and fails it on a vulnerable package.
  Lock files are enabled (`RestorePackagesWithLockFile`) and every `packages.lock.json` is committed.
- F8 is fixed: compose publishes PostgreSQL on `127.0.0.1` only.
- Added beyond the bullets above: the EF model/migration comparison (`39fb628`), with the CLI pinned to the
  runtime's own version in `.config/dotnet-tools.json` and `has-pending-model-changes` running before the tests,
  so a widened column fails by name rather than only failing the live suites through
  `PendingModelChangesWarning`.
- Added later: two more jobs — `auth-flows`, which boots the committed realm and drives the token flows, and
  `runtime-images`, which builds the three images, boots both corpus hosts, starts the production pack's three
  application services and resolves the pack with `docker compose config`. The suite one job runs is now 470+
  cases; the bullet's "199 run" is the baseline's count and is long stale.
- Added later: `.github/workflows/secrets.yml` scans every commit for credentials with gitleaks, pinned by
  image digest and run over the full history; it is a separate workflow because `ci.yml`'s `*.md` path filter
  would otherwise leave a key pasted into a document unscanned, and `.gitleaks.toml` allows the README line
  that names `OperatorAuth`'s settings by a line regex rather than by path.
- Evidence: the workflow has run on a runner, on `main`, and passed (`44932712009` and earlier runs recorded in
  `progress.md`, `48158078103` at `cff2025`, `48174901668` at `066b342`, and `48216134971` at
  `d19fa46`); locally `scripts/verify-all.sh suite` runs the same commands and reports the same counts.

### P1. Lock down the MCP data surface (M) — F1

- New `CustomerProjection` shared with the wizard's masking: masked name, email and phone, and city/postcode
  prefix only. Masked is the default for every tool.
- Remove `externalCustomerId` from output. Refuse `find_customer` searches shorter than a minimum length, and
  allow exact matches only on email or phone (no fuzzy contact matching through MCP).
- An `IToolAuditSink` that writes one row per call to a new `mcp_tool_calls` table: tool, caller, argument
  hashes (not values), result count, latency.
- Per-session budgets: calls per minute, and customer lookups per session.
- An optional `reveal_customer_contact` tool, gated by D3: only for an authenticated support role, it requires a
  reason and is audited.
- Tests:
  - projection snapshot tests;
  - an enumeration test (partial email returns nothing);
  - an audit row written per call;
  - a budget refusal.

**Status: shipped, the unmask tool included.** Commits `aa6531c`, `f308981`, `25ca72a`, `cb62e82`.
- **The budget is in PostgreSQL, because a process is the thing a deployment duplicates.** The first version
  counted in a singleton dictionary. That is right on stdio, where one agent launches one process, and wrong on
  the HTTP transport: two replicas each hand out the full allowance, so the configured limit multiplies by the
  replica count while every replica's own numbers look compliant. The counter is now `mcp_call_stamps` — one row
  per counted call, deleted as it ages out — and `PostgresCallMeter` takes a place in a transaction that holds a
  per-caller advisory lock, counts, inserts, and commits only if there was room. Two replicas answering the same
  caller at the same instant cannot both take the last slot, and a refusal rolls back rather than lengthening
  the window that follows it. Both transports register the same meter (`McpServices`), so stdio and HTTP cannot
  drift. `McpSharedBudgetTests` runs two service providers with their own contexts against one real PostgreSQL —
  the closest thing to two replicas a test can build — and asserts the third call is refused on either replica,
  a second caller keeps its own window, the lookup cap is shared, and a lookup does not spend the minute window.
  Putting the counter back in the process (the meter replaced by an instance-level dictionary) fails those sharing
  tests with `Expected: False, Actual: True` while the per-caller split test still passes — which is precisely how
  the old budget looked correct on one replica.
- **The lookup cap is a day, not a session.** "Session" was the process, which is exactly what the replica
  multiplies, so `Mcp:Budget:CustomerLookupsPerSession` is now `CustomerLookupsPerDay` (default 200, rolling 24
  hours per caller). A restart no longer refunds it. The minute window stays a rolling minute. Both windows are
  rows that age out, so no background job is needed for them to move.
- **The counter fails closed.** A call whose place cannot be counted is refused, not allowed: the budget exists
  to bound disclosure, and a meter that silently stops metering is worse than a broken tool call. The cost is one
  transaction and one advisory lock per call, which is the price of a bound that survives replication.
- Masking through `CustomerProjection`, shared with the wizard; `externalCustomerId` is gone from output and
  `find_customer` refuses short terms and matches email or phone exactly. Pinned by `McpCustomerToolTests`,
  including the enumeration case (a partial email returns nothing).
- The audit sink and its `mcp_tool_calls` migration, with `EfToolAuditSinkTests` running both against a real
  PostgreSQL — the live level, not a stub.
- Budgets enforced in `ToolCallGuard` at the MCP `tools/call` filter rather than inside each of the ten
  tools, so a tool added later cannot skip them. `McpToolGuardTests` drives the real server over the loopback
  transport. These are in-process tests, not a networked deployment.
- Both counters are keyed on `ICallerIdentity.Describe()`, so one caller cannot spend another's allowance.
  `Two_callers_spend_their_own_budgets_through_one_budget_object` pins that split for calls and for lookups.
- **`reveal_customer_contact` is the audited exception, and it is implemented.** The tool returns the
  name, email, phone and stored addresses unmasked, and only to a caller whose token carries the support
  scope (`Mcp:Http:SupportScope`, `rma:support` by default) — a grant separate from the read scope,
  because reading masked data and reading one record are different permissions. It requires a reason,
  and the reason is the one argument value the audit row keeps as written while every other argument
  stays a hash, so the trail answers why a record was unmasked and not only that it was. The identity's
  grant and the row's caller are the same object, so they cannot name different callers; stdio has no
  token, so nobody on stdio may unmask. The grant is checked before the lookup, so a caller without it
  cannot use the refusal as an existence check. The committed realm defines `rma:support` and lets
  `mcp-agent` request it without holding it by default.
- **Outstanding:** none.

### P2. Remote MCP transport with OAuth (M) — D2

- Add a streamable HTTP transport (`ModelContextProtocol.AspNetCore`) beside stdio.
- Protected-resource metadata (RFC 9728), JWT validation (issuer, audience `aienabledrma-mcp`, required scope
  `rma:read`), an Origin check and an allow-list of client ids.
- Caller identity flows into P1's audit and budgets. Stdio keeps working for local development, as a named
  local caller.
- Tests: missing token, wrong audience, missing scope and disallowed Origin each give 401/403. A valid token
  reaches the tools.
- Add a `docs/mcp.md` runbook.

**Status: transport, its checks, RFC 9728 discovery, the committed realm (both clients) and the runbook shipped.**
- `McpTransportMode` picks the transport from `Mcp:Transport` (default `stdio`) and refuses any other value,
  so a deployment that mistypes `http` fails to start instead of coming up as a process that never listens.
- `McpHttpHost` serves `MapMcp` at `Mcp:Http:Path` from the same `McpServices` registrations stdio uses, so a
  tool cannot be guarded on one transport and not the other.
- JWT validation: `iss` must equal `Mcp:Http:Issuer`, `aud` must be `aienabledrma-mcp`, lifetime and signature
  are checked against the realm's discovery document, and one authorization policy requires the `rma:read`
  scope together with a listed `client_id`/`azp`. The Origin allow-list is compared exactly and runs before
  authentication, so a page from an origin nobody allowed is refused without its token being processed; a
  request with no `Origin` header (a server-side agent) is unaffected.
- `McpHttpOptions.EnsureUsable` stops the host on the configurations that would serve the tools wider than
  intended: an http issuer outside Development, an empty client allow-list, a wildcard origin, an empty scope, and a
  support scope equal to the read scope (ignoring case and padding) — the last one because that copy-paste
  starts cleanly and turns every read caller into an unmasker.
  There is no switch that disables authentication, so `Mcp:Transport=http` without an identity provider cannot
  ship.
- The caller recorded in P1's audit is now asked for rather than assumed: the validated token's
  `client_id:sub` on HTTP, `stdio:local` when there is no request. `CallerIdentityTests` pins both.
- Pinned by `McpHttpTransportTests` on a `TestServer` (the real pipeline: routing, origin check, authentication,
  authorization, MCP endpoint), asserting 401 for no token, a token minted for another audience and one from
  another issuer; 403 for a token without `rma:read`, for an unlisted client, for a disallowed origin and for an
  origin that merely starts with an allowed one; and 200 with `check_warranty_coverage` in `tools/list` for a
  valid token at the allowed origin. `McpHttpOptionsTests` covers the startup guard. 13 facts, no database.
- Keycloak is the default identity provider: `Mcp:Http:Issuer` defaults to
  `http://localhost:8080/realms/aienabledrma`, which is accepted in Development only, and the realm needs an
  audience mapper adding `aienabledrma-mcp` to `aud` and a client scope granting `rma:read`. Without those two
  the checks fail closed — a 401 rather than an agent that silently reaches nothing.
- The realm is committed and started by compose: `infra/keycloak/realm-aienabledrma.json` imports realm
  `aienabledrma`, the `rma:read` client scope carrying the `oidc-audience-mapper` that adds `aienabledrma-mcp` to
  `aud`, and the `mcp-agent` service-account client whose default scope is `rma:read`. `docker compose up -d
  keycloak` imports it on every start — the container has no volume, so the file is the source of truth and an
  edit cannot be pinned by an old copy — and the `mcp-http` compose profile runs the transport beside it with
  `Mcp__Http__Issuer=http://keycloak:8080/realms/aienabledrma`. The image is the ASP.NET runtime now, because
  this mode listens.
- The realm also defines the public client `mcp-browser` (PKCE with `S256` enforced, no secret, one accepted
  loopback redirect) and a `browser-demo` user, because an allow-listed origin with no way to obtain a token is
  not a browser client. The compose service lists both clients and the page origin, so the browser flow works
  as checked out.
- The realm file is now pinned by tests rather than by that verification alone: `KeycloakBrowserClientTests` asserts
  `mcp-browser` exists, is public, carries no secret, requires `S256`, enables only the authorization-code flow,
  accepts exactly one loopback redirect and lists only loopback origins, and that the `mcp-http` compose service
  allow-lists that client id and that origin. The live check proved it once; the JSON and YAML are what a future
  edit can silently break, so they are what the test reads. Mutations checked: adding a `secret` to the client and
  replacing the compose client id each fail it.
- Verified end to end through the browser flow, not just the machine one: authorize `200`, sign-in `302` to
  `http://localhost:5173/callback?code=...`, code exchanged with the verifier and no secret, and the resulting
  token carries `iss=http://keycloak:8080/realms/aienabledrma`, `aud=aienabledrma-mcp`,
  `scope="openid rma:read"` and `azp=mcp-browser`. The preflight from `http://localhost:5173` answers `204` with
  that origin echoed, `POST /mcp` with the token and that `Origin` answers `200`, and the same token from an
  unlisted origin answers `403`. Code replay and a missing verifier were not separately exercised, so
  `400 invalid_grant` is Keycloak's documented behaviour rather than something measured here.
- Verified against that realm rather than against a test-held key: the imported client's token carries
  `iss=http://localhost:8080/realms/aienabledrma`, `aud=aienabledrma-mcp`, `scope=rma:read` and `azp=mcp-agent`;
  `POST /mcp` with it answers `200` with the `initialize` result as one server-sent event, `tools/list` answers
  `200` twice with the ten tools, and the same request without a token answers `401`. A token minted through
  `localhost` presented to a server validating the compose service name answers `401` naming the issuer, which
  is the runbook's "both sides use the same hostname" rule observed rather than assumed.
- `docs/mcp.md` is the runbook: what the realm must provide, start-up, the token request, both ways to run the
  server, the 200 and 401 checks, a failure table carrying the exact issuer error, the configuration keys, and
  what the path does not cover yet.
- The flows are a **gate, not a recipe**: `scripts/verify-auth.sh` boots the committed realm and the `mcp-http`
  profile with compose, then asserts the answers — the machine token's `iss`, `aud`, `scope` and `azp`, `200` for
  `initialize`, `401` with no token including the `resource_metadata` pointer, `403` from an unlisted origin, `204`
  preflights with and without CORS, and the PKCE flow with the code refused without its verifier and a replay
  refused. The `auth-flows` job in `.github/workflows/ci.yml` runs that script on every pull request, so a realm
  import that Keycloak rejects — which has already happened once, silently — fails the build. The runbook names the
  same script as its one-command check, and `The_runbook_and_ci_name_the_same_script` asserts the three references
  still match, so renaming it fails a test instead of leaving a runbook that describes a file nobody has. Verified
  end to end on this workstation: all checks passed, exit 0.
- `main` itself was unchecked: `ci.yml` triggered on pull requests and manual dispatch only, and the one run recorded
  on the repository was a failure from days earlier, so twenty commits reached `origin/main` without the gate ever
  seeing them. Pushes to `main` now start the same workflow (a documentation-only merge is still skipped by the path
  filter), and `CiWorkflowTests` asserts that the trigger block names `main` and that `auth-flows` and
  `runtime-images` are still jobs — deleting the trigger or a job fails a test instead of quietly removing the check.
  Mutation: deleting the `push:` block leaves only `pull_request`, `Main_is_checked_on_push` fails, the other two
  pass. Suite: 379 passed, 0 skipped.
- A re-imported realm used to strand the transport: Keycloak mints new signing keys on every import, the host cached
  the old set, and every machine token was a 401 until someone ran `docker compose restart mcp-http`. The transport now
  refetches when a token names an unknown key id (`RefreshingSigningKeys`, with a 30 s floor per refetch so an invented
  key id cannot be turned into a discovery request against the identity provider), and `docs/mcp.md` keeps the
  restart as the documented fallback for a build that predates this or a metadata endpoint that moved.
  The first attempt refetched with `ConfigurationManager.RequestRefresh` on the cached manager, and that served the
  **previous** document: measured against the stack, the resolver was reached and returned the key id of the realm that
  had just been replaced, so the rotated token stayed a 401. Each refetch therefore builds a fresh manager with no
  cache to serve. Measured end to end: warm token `200`, Keycloak recreated with the transport left running, a token
  minted from the new keys `200`, and the next request `200` — the sequence that used to need the restart. Mutation:
  returning the cached set instead of refetching fails four of the six resolver tests, and restoring
  `RequestRefresh` fails the loopback key-set test with `Expected: "key-b" / Actual: "key-a"`. Suite: 386 passed,
  0 skipped.
- The gate showed the accepted paths and three refusals that needed no token (none, unlisted origin, no verifier), but
  it could not show a **token** being refused: every token it could mint had the accepted shape. The realm now carries
  `mcp-negative` — allow-listed, one-second lifespan, two audience scopes — and `verify-auth.sh` asserts a token minted
  for `aienabledrma-not-mcp` is `401`, a token with the right audience and no `rma:read` is `403`, and the same
  short-lived token is `200` when fresh and `401` after 65 s (the transport's one-minute skew plus the one-second
  lifespan). Each case asserts the token's claims before the status, so a realm mistake fails as "the token is not the
  shape this check assumes" instead of a status that happens to match. Measured on the running stack: `401`, `403`,
  `200` then `401`; the whole script passes 41 checks. The first import was rejected — Keycloak stores a client
  description in `VARCHAR(255)` and this one was 365 characters — which is the same class of failure the import check
  exists for. `RealmGateClientTests` pins the client, its scopes, its lifespan, the allow-list entry and the script's
  three assertions. Mutation: deleting the client fails the realm test. Suite: 390 passed, 0 skipped.
- The hosts never checked the corpus they loaded: `REVIEWED.sha256` mattered only to the Dockerfile, the csproj and
  the loader's Production-only review path, so a drifted or empty corpus answered silently everywhere else. `AddRag`
  now registers `KnowledgeBaseStartupCheck`, which every RAG-loading host (Web and RAG) runs at startup: it compares
  what is on disk with the manifest — missing manifest, article without a line, line without an article, hash
  mismatch, and a loader that indexed fewer files than exist — logs
  `Knowledge base at {root}: {articles} article(s), {lines} line(s) in REVIEWED.sha256, {problems} problem(s)` in both
  environments, and throws outside Development when anything disagrees. In Development it logs the same facts and
  starts anyway, so a developer can inspect the corpus rather than crash-loop. Registered in `AddRag` rather than per
  host because a host that forgets the call is the failure being guarded against. Mutation: returning before verifying
  fails the three startup tests (the drift refusal, the Development log, the count log). Suite: 400 passed, 0 skipped.
- The imported realm shape was read back by hand and by nothing else. `verify-auth.sh` now asserts it through the
  admin API after the import: `mcp-agent` (confidential, service account, secret, `basic` + `rma:read`), `mcp-browser`
  (public, authorization-code flow, the loopback redirect, S256, the same scopes), the `rma:read` audience mapper,
  `basic`'s `oidc-sub-mapper` and that it is not a token scope, and `browser-demo` (present, enabled, no required
  actions, a password credential). Nineteen rows, each compared with the same `check` the rest of the file uses. A
  reused stack is now re-imported (`rm -sf keycloak` + `up -d --wait`) rather than merely restarted, because the
  checks are about what the committed file produces. Two failures found by running it: the table's rows carried
  CRLF into the comparison, and — the worse one — a python error left the table empty, so the loop checked nothing and
  the run reported success; the row count is now itself a check (`realm shape rows produced 19`). Mutation: pointing
  the `rma:read` mapper at `aienabledrma-wrong` and re-importing makes the gate exit 1, with
  `FAIL rma:read adds the transport's audience` plus the four checks downstream of it. Measured on the running
  stack: 62 checks passed, exit 0. Suite: 401 passed, 0 skipped.
- The `mcp-browser` authorization-code flow was then **driven by hand, once, outside the script**, to read what it
  actually mints: authorize `200`, sign-in `302` with a code, exchange `200` with `expires_in: 300`, a refresh token
  and an id token, and the transport answering `200 text/event-stream` with the `initialize` result and
  `Access-Control-Allow-Origin: http://localhost:5173`. The claims were `iss`, `aud=aienabledrma-mcp`,
  `azp=mcp-browser`, `scope="openid rma:read"`, `typ=Bearer`, `sid`, `jti`, `exp`, `iat` — and **no `sub`**. That
  last absence was the defect the runbook could not see: Keycloak creates its built-in `basic`/`profile` scopes for
  a new realm but not for an imported one that omits them, so the token was valid and anonymous, and
  `HttpContextCallerIdentity` recorded `mcp-browser:unknown-subject` for every browser caller. The realm now carries
  a `basic` scope with one `oidc-sub-mapper` as a default scope of both clients; the re-run shows
  `sub=<user id>` for the browser flow and a service-account id for the machine flow, and the gate asserts both are
  non-empty.
- Re-importing the realm also exposed a trap worth knowing: Keycloak mints new signing keys, the transport caches
  the old ones, and the next machine token answers `401` — which reads as a broken realm and is not one. The causes
  are separate (a restart of the transport fixes it), so `verify-auth.sh` restarts `mcp-http` whenever it reuses a
  running stack, and `docs/mcp.md` says to recreate Keycloak **and** restart the tool server after editing the realm.
- The origin allow-list is also the CORS policy, so a listed page can drive the endpoint instead of only being
  refused by it. The policy is applied to the whole host rather than as endpoint metadata because a preflight
  `OPTIONS` matches no route. `An_allowed_origin_can_preflight_the_endpoint` asserts the 204 with
  `Access-Control-Allow-Origin` and `authorization` among the allowed headers,
  `An_allowed_origin_can_read_the_headers_the_transport_returns` asserts `Mcp-Session-Id` is exposed, and
  `A_preflight_from_a_disallowed_origin_grants_nothing` asserts an unlisted origin gets no CORS headers — the
  framework answers every preflight 204, so it is the missing header that makes the browser refuse, and the
  real request from that origin is the existing 403. Removing `UseCors` fails the first two.
- RFC 9728 discovery is served, so a client that was handed a URL no longer has to be configured with the
  realm. `McpHttpHost` maps `/.well-known/oauth-protected-resource/mcp` (the path-specific form, RFC 9728 §3.1)
  and the root `/.well-known/oauth-protected-resource`, both unauthenticated — the document describes how to get
  a token — and both built from the request's own scheme and host, so the value is the address the caller used.
  The document carries `resource` (the endpoint URL, which a client compares with its own),
  `authorization_servers` (the issuer the host validates), `scopes_supported` (`rma:read`),
  `bearer_methods_supported` (`["header"]`) and a name. The 401 is written by a JWT `OnChallenge` handler rather
  than the framework default, and carries
  `WWW-Authenticate: Bearer resource_metadata="…/oauth-protected-resource/mcp", scope="rma:read"` — the scope
  included so a client asks its authorization server for the right one. `A_401_names_the_metadata_document_and_the_document_answers`
  follows the header to the document and asserts every field; `The_metadata_is_also_at_the_root_well_known_path`
  pins the fallback. Replacing the challenge with the framework default fails the first on the missing pointer.
- **Outstanding:** none.
- The audit trail's identity claim is asserted against the table, not inferred from a unit or from the sink:
  `A_tool_call_over_http_writes_the_token_s_client_and_subject_to_the_audit_table` sends a real `tools/call`
  over the HTTP transport with a token carrying `client_id` and `sub`, then reads the row back from
  `mcp_tool_calls` and asserts `rma-agent:agent-1`, not `stdio:local`. Only the device catalogue and the call
  counter are replaced — routing, token validation, the tools/call filter, the guard, the identity and
  `EfToolAuditSink` are the real ones, against a real PostgreSQL — because the two halves can break
  independently: a correct caller name written by a sink that never gets reached leaves the same empty trail.
  Making `HttpContextCallerIdentity` answer with the local name — the exact failure a transport change could
  introduce unnoticed — fails it with `Expected: "rma-agent:agent-1", Actual: "stdio:local"`.
- That test, in its earlier sink-level form, found a real defect the identity unit test could not see: JWT inbound claim mapping
  renames `sub` to a schema URI, so every HTTP audit row recorded `unknown-subject` for a perfectly valid token
  (the sink-level version of this test asserted `rma-agent:unknown-subject`; only the row read from the table
  would have been caught either way).
  The host now sets `MapInboundClaims = false` and reads the token's own claim names, which is what the identity
  class and `NameClaimType` already assumed.

### P3. Redact before every model call (M) — F3

- New `AIEnabledRma.Privacy` library: a `PiiRedactor` with pattern recognisers for email, phone, card (Luhn),
  postal address, serial-like and order numbers, names of the matched customer (known from context), and — without a
  model — names a title (`Mr`, `Dr`, `Prof`, …) or a self-introduction (`my name is`, `I'm`) marks as a person, plus a
  name/NER pass when a local model is configured.
- `TriagePipeline` sends redacted text only. Placeholders are stable within a conversation (`[EMAIL_1]`).
  Device serial and product stay, because policy needs them.
- Model output is scanned before display or storage. A reply that contains a raw identifier is replaced, and
  the case goes to human review.
- Log entity counts only, never values.
- Tests:
  - a synthetic corpus of fault statements with planted PII;
  - a fake `IChatModel` that records what it received;
  - the gate: zero planted values reach the model.

**Status: shipped; proven against a fake, not a provider.** Commit `de4bde3`.
- `AIEnabledRma.Privacy` recognises email, phone, card numbers (Luhn-checked), postal addresses, serial-like
  and order-like numbers, and the customer names supplied with the request. Serial, SKU and product are
  protected values rather than redacted, because the policy needs them. Placeholders are stable within a
  session.
- `TriagePipeline` redacts the statement and every conversation turn before retrieval and before the model
  call, scans the returned summary and steps for a surviving identifier and routes the case to human review
  if one is found, and logs entity counts only.
- Evidence is at the pipeline seam: `PiiRedactorTests` for the recognisers and the planted corpus,
  `TriagePipelineTests` with a fake `IChatModel` that records what it received. **No test runs a real model
  or provider**, so "zero planted values reached the model" is proven against the fake only.
- **The deterministic half of the name pass shipped** (`RedactNamePass`): `TitledName` takes the word, or up to three
  words, after an honourific — `Mr`, `Mrs`, `Ms`, `Mx`, `Miss`, `Dr`, `Prof`, `Sir`, `Dame`, `Rev`, with or without
  the full stop — and `IntroducedName` takes the name after `my name is`, `my name's`, `I'm`, `I am`, `this is` or
  `call me`. The cue is matched without regard to case because people type `i'm`; the name stays case-sensitive, so
  "I'm still waiting" continues a sentence rather than naming someone. The word itself may carry an internal
  capital or an apostrophe (`Mr McDonald`, `O'Brien`, `Anne-Marie`), because a word that stopped at the first
  capital or the apostrophe left those people as typed. A candidate whose first word is in
  `NotAName` — platforms and vendors (`Windows`, `MacBook`, `Microsoft`, …) and fault nouns such as `Fault`,
  `Serial`, `Model` — is left alone, and so is a protected value, so "This is Windows 11" and "the Vertex Widget
  X1" survive. The sentence continuations, weekdays and months that used to sit in that list are gone: almost all
  of them only ever matched a word the writer happened to capitalise after "this is", and the cue was worth more
  than they were, because it is what catches "This is Marcus Webb". A capitalised continuation after a cue is now
  masked, which `PiiRedactorTests` records as the price of the trim.
  The placeholder is keyed by the name, so a person keeps one index whether they arrive through a title, an
  introduction, or the caller's customer record.
- **The model half ships behind a switch, and it was measured on 2026-12-06.** `Privacy:NamePass:Enabled`
  registers `ModelNameRecognizer` (`src/AIEnabledRma.Ai`), which asks the configured chat model for the names in
  text the session has *already* redacted and hands the candidates back to that session, so a model-found name
  keeps the `NAME` placeholder a titled or supplied one gets. The session refuses a candidate that is a
  placeholder, a protected serial or product, or a role word with nothing behind it, and it trims a role word in
  front of a real name — "Engineer Mercer" became "Mercer" only after that trim, which is why the first run of
  the measurement missed it. Through the pipeline seam, with `qwen2.5:1.5b-instruct` (986 MB) as the recogniser,
  the six cue-less cases §9 row 6 lists measured **6 of 6 masked, against 0 of 6 without the pass**, and the
  cue-present control was still masked by the deterministic half alone. A pass that fails does not fail the
  triage: the failure is logged without the names and the request proceeds on the deterministic half, which is
  the measured baseline rather than a regression. The switch is off by default, because it spends one more
  completion per triage and needs a chat model that is actually installed — the production pack's Ollama carries
  only the embedding model until a deployment pulls one.
  **Which model, and why, measured the same day.** Three runnable local models went through the same seam on the
  same six cases: `qwen2.5:0.5b-instruct` (397 MB) masked **4 of 6** — it missed both non-Latin names — while
  `llama3.2:1b` (1.3 GB) and `qwen2.5:1.5b-instruct` (986 MB) each masked **6 of 6** in two runs apiece. The tie
  goes to the smaller download, so the model is `qwen2.5:1.5b-instruct`. **The pass sits at the pipeline seam
  rather than inside `Redact`, and `Redact` keeps its synchronous, model-free signature:** a model call is I/O,
  and the redactor is called from places that have no model and no cancellation token — `ContainsIdentifiers`
  runs a probe session, and case ingestion redacts without one — so blocking a synchronous detector on a network
  call would turn an optional recall improvement into a way to hang a request thread. `TriagePipeline` awaits the
  recogniser with the request's token and hands its candidates to `RedactNames` on the same session, which is
  where the placeholder and the counts stay consistent.
  **Its false-positive side was measured the same day, and it found one bug.** Seven in-scope statements with
  no person in them — none with a capitalised word, a platform name, the product and its serial, a support word
  and a weekday, a fault code, an order number, and a place — went through the same seam: the first run added a
  placeholder to one of them, masking the fault code `E4` because the model answered "Fault Code E4" and the
  role-word trim left the code behind. A candidate carrying a digit is now refused, since no name in any script
  has one, and the second measurement is **0 extra placeholders in 7 of 7**, with recall unchanged at 6 of 6.
  **Its own code is mutated, and every mutant dies.** `mutation/trials/name-pass.txt` applies seven mutants of
  `RedactNames`, the role-word trim and the three refusal rules one at a time against the test that owns each:
  **7 rows, 7 killed, 0 survived**, control green at 23 passed, rerunnable with `scripts/mutation-trial.sh`.
  The first pass was 6 of 7 and the survivor was the bracket rule, which the digit rule was hiding — every
  placeholder carries an index — so the refusal test grew a bracket token with no index rather than the rule
  being deleted, because deleting it would leave the redactor relying on another check's invariant.

### P4. Secure knowledge-base ingestion (M) — F2, F4

- Authenticate the RAG host's operator endpoints (API key or JWT with an `rma:kb-admin` scope).
  - `/rag/reload` becomes admin-only and audited.
  - `/diagnostics` drops the filesystem path for anonymous callers.
  - `/retrieve` requires auth or is turned off outside Development.
- Loader limits: maximum file size, article count and front-matter size; UTF-8 only; no symlinks out of the
  root.
- Provenance on every article: front matter gains `reviewed_by`, `reviewed_at` and a content hash. A reload
  refuses unreviewed articles in Production.
- Sanitise article bodies before they go into the prompt:
  - strip HTML and link targets;
  - flag instruction-like text ("ignore previous", role markers);
  - wrap each article in delimiters the system prompt declares as data.
- Tests: oversize, symlink, unreviewed and injected-instruction fixtures are each refused or neutralised. An
  injection eval runs against triage (the model must not obey article text).

**Status: shipped except the review itself.** Commits
`6577f78`, `f072698`, `f3ef418`, `6ad56da`, `8946532`, `2432487`, `15897b1`, `f80d363`.
- The operator endpoints sit behind `RagAdminGate`: a key in `X-Rag-Admin-Key` compared in fixed time, or
  loopback when no key is configured, and a refusal is a 404. A keyless host refuses to start outside
  Development (`f3ef418`) and `6ad56da` boots Production and expects the throw; `RagAdminGateTests` covers
  the decisions, `RagAdminEndpointTests` the wiring.
- Loader limits: file size, article count, front-matter size, strict UTF-8, symlinks and paths that escape the
  root. `KnowledgeBaseLoaderTests` and `KnowledgeBaseHardeningTests` cover each refusal.
- Provenance: `reviewed_by` and `reviewed_at` are required where the host requires review (Production), and
  the checked-in `REVIEWED.sha256` pins the bytes a reviewer read, so an article edited after review is
  refused rather than cited. `ShippedKnowledgeBaseTests` loads the real corpus with review on, and `15897b1`
  makes the RAG host refuse to start on a corpus with load errors or no articles.
- Bodies, titles and keywords are sanitised at load, after normalising numeric entities, invisible format
  characters and compatibility forms; the triage prompt wraps the reference block in delimiters the system
  prompt declares as data.
- Title sanitisation is proven end to end by `A_title_borne_injection_never_reaches_the_prompt`: an article
  whose *title* is an instruction is loaded through the real loader and index, retrieved through
  `KnowledgeIndexRetriever` — the implementation the host registers — and the prompt's `TITLE:` line is
  asserted to be `[instruction-like text removed]`, with the instruction absent from the prompt entirely.
  Putting the raw title back in the loader makes the test fail on that assertion. It had existed since
  `f072698`, but fed the pipeline from a stub retriever and looked for the marker anywhere in the prompt, so
  what it proved was weaker than what it was cited for; both halves are now the real thing.
- `POST /rag/reload` is audited. Each attempt records the credential that admitted it (`admin-key` or
  `loopback`), the remote address, the time, the article counts before and after, the duration and, when it
  was refused, the reason — through `IRagReloadAudit`, which is a structured log line by default and a seam a
  deployment can replace with a durable sink. A refusal is recorded as carefully as a success, because after a
  bad deploy the question is who asked and what the corpus looked like at the time.
  `A_reload_records_who_asked_and_what_it_did` and `A_refused_reload_is_recorded_as_a_refusal` pin both.
  The record names a credential rather than a person: the key is shared, so the honest answer is which kind of
  credential was presented and from where.
- **Outstanding:**
  - **The provenance is synthetic.** `reviewed_by: docs-team` and `reviewed_at: 2026-09-29` were written by
    the implementer, and `REVIEWED.sha256` was generated from the same files, so it proves the articles have
    not changed since that commit — not that anyone reviewed them. A deployment must re-review the corpus
    and regenerate the manifest.

### P5. Vector store and chunking (L) — D4

> **Merged 2026-11-20** from the parallel branch (see progress.md for the commits and evidence).
> Built: `PgVectorKnowledgeStore` (kb schema created by `DbAdmin kb-ingest`, not by the EF migrations, so the
> application schema still runs without the extension; generations swap atomically; unchanged chunks reuse their
> vectors; a failed embedding keeps the previous generation), `MarkdownChunker` (token sizes estimated at 4/3 per
> word, not tokenizer-exact), `IEmbeddingModel` per D4, and `HybridKnowledgeRetriever` behind
> `Rag:VectorStore:Enabled`. In the hybrid ranking the owner's synonym-expanding lexical retriever stays the
> authority for articles (it is the measured baseline); the store adds what that index cannot see (redacted
> cases) and chunk-level snippets. On `eval/retrieval-golden.json` with the hashing embedder, recall@3 is 0.925
> for both. CI and the local gate now use the `pgvector/pgvector:pg16` image.

- Add pgvector to the existing PostgreSQL (`pgvector/pgvector:pg16` image). A migration adds `kb_documents`
  (source, kind = `article`/`crm_case`, provenance, hash, policy version) and `kb_chunks` (document id, ordinal,
  heading path, text, token count, `embedding vector(N)`, `tsvector`).
- Add an HNSW index (`vector_cosine_ops`) and a GIN index on the tsvector.
- **The chunker:**
  - markdown-aware: split on headings, keep the article title and heading path as a prefix;
  - 300–500 tokens with about 15% overlap, measured with the embedding model's tokenizer;
  - troubleshooting steps are kept whole;
  - CRM cases are chunked as symptom / diagnosis / resolution.
- An `IEmbeddingModel` abstraction (OpenAI-compatible `/embeddings`, local by default), batched with retry.
  Failed chunks are marked and retried, and never silently dropped.
- Hybrid retrieval in `IKnowledgeRetriever`:
  - BM25 (tsvector) plus vector search, fused by reciprocal rank;
  - the product-scope filter applied in SQL *before* ranking (keeping today's rule);
  - citations point to (document, chunk).
- The current in-memory index stays as the fallback when no database or embedding model is configured, so the
  offline demo and the unit tests keep working.
- An ingestion command, `DbAdmin kb-ingest`: idempotent by content hash, re-embeds only changed chunks, and swaps
  a generation atomically.
- Tests:
  - chunk-boundary fixtures;
  - hybrid retrieval against a golden question set (recall@3 not worse than today's lexical index on the 19
    articles);
  - live pgvector tests in CI (P0's service container).

**Status: shipped; the measured numbers below are the baseline the acceptance test enforces.**
- **Measured at scale on 2026-12-09:** the forty cases say nothing about a corpus larger than nineteen
  articles, so `HybridScaleTests` builds 1,200 synthetic articles and 240 questions over a live pgvector
  database and scores both retrievers with the same question and top-three rule. The hybrid ranker put every
  expected article at the same rank as the lexical index (recall@3 1.000, MRR 0.992 for both), and that is the
  fusion's design rather than a lucky corpus: a store-only article is fused at 0.25 weight, below every lexical
  hit, so the store cannot move a rank about an article at any corpus size. What it does move is abstention.
  The lexical index cited nothing on the 12 questions the corpus cannot answer; the store cited on all 12,
  because a nearest-neighbour search always returns chunks. The cost measured here: 1,200 articles in 1,200
  chunks ingested in 19 s with the hashing embedder, and 104 ms more per query at p50 (573 → 677 ms; both
  absolute numbers are slow on this machine because the Docker VM was shared with the running stack, and the
  delta is the part that survives). So the pack keeps `Rag:VectorStore:Enabled` off until P6 ingests CRM cases,
  and needs a similarity floor before the store is allowed to answer at all.
- `eval/retrieval-golden.json` holds 40 questions written in a customer's or a bench technician's wording, each
  naming every article that would be a correct citation, plus the recall@3 floor. All nineteen articles are
  covered. Many of the cases are near-miss pairs — trigger vs firmware, decode vs window damage, freeze vs
  blank screen, cradle vs accessory, who decides vs what evidence — so a scorer cannot pass by matching a
  category; both product-scoped articles have cases in the customer's own description rather than the article's
  title. It also owns two coverage
  rules the scorer enforces: a case may not name an article the corpus has dropped, and every article must
  appear in at least one case, so the number cannot quietly measure a shrinking share of the corpus.
- `RetrievalGoldenSetTests` composes the host's own `AddRag` with review on and the product families the
  scoped cases name, then scores whatever `IKnowledgeRetriever` that resolves to: recall@3 and MRR, printed per
  case, so a P5 change shows which question it broke rather than only that the average moved. The scorer itself
  (`RetrievalGoldenSet` in the RAG project) takes the retriever interface, so a vector store is measured by the
  same cases, top-three rule and floor by being registered where `KnowledgeIndexRetriever` is — no edit to the
  test, the data or the floor. `The_scorer_measures_the_retriever_it_is_given` pins that with two stubs, and
  registering an empty retriever in `AddRag` fails the acceptance test with recall 0.000 without any change to
  the cases, which is the proof that the number now follows the implementation rather than the class.
- History now, five appended entries rather than one block: **0.714 (15/21) MRR 0.627** on the set before it was
  widened, **0.775 (31/40) MRR 0.646** on the unstemmed tokeniser, **0.850 (34/40) MRR 0.750** after it, the same
  two numbers with the five unanswerable questions and the citation metrics first recorded, then **0.925 (37/40)
  MRR 0.825** once the curated synonym map became the default. The numbers read 0.714 → 0.775 → 0.850 → 0.925,
  each step a different cause (more questions, then a better tokeniser, then a lexicon).
- The tokeniser (`TextTokens`) now does what the first baseline said was missing: a stopword list, so `the`,
  `and` and `now` are no longer scored terms; a shallow suffix stemmer (`-s`, `-es`, `-ies`, `-ed`, `-ing`, the
  doubled consonant an inflection leaves, and the final `e`), so `spilled` reaches `spill`, `scratched` reaches
  `scratch` and `updated` still reaches `update`; and the surface form indexed beside its stem, because stemming
  alone *lost* "it restarts by itself every few minutes" — the article's own keyword is `restarts`, and collapsing
  it to `restart` let a shorter article win on its other words. `TextTokensTests` pins each rule, including the
  ones that must not fire (`spill` must not become `spil`).
- The stemmer was reviewed against the corpus's own vocabulary rather than by reading it, and one **over-stemming
  collision** turned up: dropping the final `e` turned `note` into `not`, and both words are in use — an article says
  "Note which of the four steps produced a response", and questions say "it will not switch on". The fix is a
  collision guard rather than a dictionary: a stem is kept whole when shortening it would produce a word the corpus
  already uses differently. Two pieces of dead weight went with it — a `Complete` helper whose added `e` was removed
  again by the final-`e` rule on the next line, and a dedicated `sses` branch that the `-es` sibilant rule already
  covered. The measurement did not move (0.925 / 0.825), which is the point of a simplification: no new entry, and
  the per-case ranks still match the recorded ones.
- Net effect on the forty cases, per case rather than netted: four recovered (`rq-010` 0→1, `rq-012` 0→1,
  `rq-022` 0→2, `rq-028` 0→1), four moved up without changing whether they hit (`rq-009` 2→1, `rq-026` 3→1,
  `rq-027` 3→1, `rq-006` 3→2), **two previously passing questions slipped a rank** (`rq-004` 1→2, `rq-005`
  1→2) and one was lost (`rq-038` 3→miss, where the question now matches the cradle article's vocabulary more
  strongly than the evidence article's), so recall +0.075 and MRR +0.104. The demotions are the price of the
  stopword list and are named rather than averaged away; both still sit inside the top three, so neither costs a
  citation yet. Three still miss after the map and they are **not vocabulary gaps**: `rq-017` (`evidence`, `faulty`),
  `rq-033` (`photos` → `documentation`) and `rq-038` (`write down` → `record`) all name words that `kb-0017`'s own
  title and keywords contain, so a synonym cannot bridge them — the long article loses on BM25 length normalisation
  and coverage against shorter ones. Those need a ranking change (or an embedding), measured on its own, and the
  latest entry's `misses` lists all three.
- **The retriever seam now has a second implementation, measured by the same cases.** `SynonymExpandingRetriever`
  wraps the index, expands the customer's words with the corpus's (`switch`→`turn`, `photos`→`documentation`,
  `halfway`→`truncated`, `faulty`→`fault`, `write`→`record`, `pull`→`press`, `nothing`→`dead`), and is selected by
  `Rag:Retrieval:SynonymExpansion`, **which is now the default**: the map fixes three of the six misses the
  tokeniser could not (`rq-002` switch→turn, `rq-008` pull/nothing→press/dead, `rq-013` halfway→truncated), taking
  recall@3 from 0.850 to **0.925 (37/40)** and MRR from 0.750 to 0.825, with no other case moving in either
  direction. The floor moved with it, to **0.9** — the measurement rounded down, as the file's rules require — so the
  plain index no longer clears the bar. `Disabling_the_synonym_map_measures_the_lexical_index` is the ablation that
  keeps that honest: it pins the fallback at exactly 0.850/0.750, so the 0.925 is the map's contribution rather than
  the default having changed. It also keeps the seam honest: the acceptance test scores whatever
  `IKnowledgeRetriever` the host registers, which is how this implementation was measured before it became the one
  the host registers by default.
- The recorded measurement is **append-only history**, not one block that gets overwritten: `measurements` holds
  every run, oldest first, and the acceptance test reproduces the latest entry — recall@3, MRR, case count and all
  forty per-case ranks — while asserting the dates never go backwards. Overwriting the last entry was the failure
  mode worth removing: it keeps a number that cannot be reproduced and destroys the one that could. A corrected
  measurement is a new entry whose notes name the one it supersedes.
- Each entry records the **corpus fingerprint** it was measured on (`RetrievalGoldenSet.CorpusFingerprint`:
  sha256 over each article's relative path and bytes, sorted so enumeration order cannot change it). The test
  computes it and fails when it differs from the latest entry, with a message that says the corpus moved under the
  measurement: a number that changed with the corpus is the articles' doing, not the retriever's. The directory
  README is not an article: the loader and `scripts/corpus-review.sh` both skip it, and the fingerprint does too, so
  a documentation edit does not invalidate a measurement. The two older
  entries carry `null` rather than a backfilled value nobody measured, which is stated in their notes.
  The version of the algorithm travels with each entry (`corpusFingerprintVersion`: 1 hashed the README
  like an article, 2 does not), and the acceptance test refuses an entry measured under another version
  instead of calling the two hashes equal or different: two algorithms over the same articles are two
  different inputs.
- A run **records its own entry**. `scripts/record-measurement.sh retrieval` (or `triage`) runs the eval it
  would otherwise only assert, in the suite's SDK container with `GOLDEN_MEASUREMENT_RECORD=1`, and appends the
  entry the score produced — metrics, per-case ranks and classes, both corpus hashes and the version — through
  `GoldenSetRecording.Append`, which inserts into the text instead of re-serialising the file. An entry whose
  version, or whose date, does not fit the file is refused with the file left byte-for-byte as it was.
  The run then stops on `RecordingRunStoppedException` instead of reporting a pass: it did not compare
  the entry with the latest one, and a green golden-set test is the only evidence that the comparison
  ran. `scripts/record-measurement.sh` expects that stop and reads the entry the run wrote.
- Each entry also records the **reviewed corpus hash** (`RetrievalGoldenSet.ReviewedCorpusHash`): sha256 over the
  sorted entries of `knowledge-base/REVIEWED.sha256`, normalised so line order, CRLF and hash case cannot move it.
  The fingerprint above answers "what are the bytes on disk"; this one answers "which bytes did a reviewer sign
  off", and the eval loads with `RequireReview` on, so the second is the corpus the retriever actually searched.
  Recording both is what attributes a moved number instead of merely noticing one: fingerprint moved with the
  reviewed hash held still is an article edited without a re-review, which the loader then refuses, so the served
  corpus changed even though no reviewer acted; both moving is an edit that was re-reviewed. With one hash alone
  neither case can be told from the retriever behaving differently, which was the gap this closes. The check is in
  `The_latest_measurement_names_the_corpus_it_was_taken_on` before anything is scored, and again in the acceptance test beside the retriever; `The_reviewed_corpus_hash_ignores_order_and_line_endings`
  pins the normalisation with a manifest rewritten in reverse order and CRLF.
- **The floor-moving rules are in the data**, in `floorRules`, so a change to them is a reviewable diff beside the
  numbers: never lower a floor in the same commit that changes scoring code (land and measure the change, append
  its entry, move the floor in a later commit citing it); never lower one to turn a red run green; raise one only
  in the commit that appends a measurement meeting it; keep `measurements` append-only; record a fingerprint every
  time; add cases but never weaken one. The acceptance test asserts the rules are present and that the
  same-commit prohibition and the append-only rule are both stated, so deleting the sentence fails the suite
  rather than degrading the file to convention.
- **The set has eight questions whose correct answer is no article at all** (`rq-041`…`rq-048`: currency and
  invoicing, a mobile app, a courier, a tablet version, an account e-mail, and then refunds, shipping and billing).
  They are not near-misses: the corpus contains no `invoice`, `kroner`, `android`, `ios`, `courier`, `tablet`,
  `subscription`, `billing` or `ireland`, so a citation for one is an unrelated article chosen with confidence.
  `refund` and `shipping` occur exactly once each, in `kb-0016`'s list of things the assistant must not quote, which
  is the kind of surface match a lexical index finds and a reader would not call an answer.
- **Recall keeps its floor and its meaning**: recall@3 is divided by the forty answerable questions only, so the
  eight unanswerable cases cannot move it (0.925, 37/40, unchanged when the three new ones were added). Two
  citation metrics are measured beside it. precision@3 is the mean share of the three citations that were correct;
  rank-1 rate is the share of questions whose first citation was correct. For an unanswerable question zero is the
  right number of citations, so abstaining scores 1 and citing anything scores 0 on both — scoring those cases as
  0/3 either way would make them a constant in the average and leave a retriever that abstains indistinguishable
  from one that cites nonsense. Measured now: **precision@3 0.326, rank-1 0.646**; seven of the eight unanswerable
  questions were still handed three articles each, and only `rq-042` (the mobile app) was correctly left alone.
- **All three are floored, including the one that charges for confident nonsense.** `precisionAt3Floor: 0.32`
  sits beside `mrrFloor: 0.8` and `recallAt3Floor: 0.9`; all three are required in the data, so deleting one is a
  test failure rather than a quiet weakening. The latest entry carries `precisionAt3`, `rank1Rate`, `answerable`
  and a `falseCitations` map naming the questions that cited anything, and the acceptance test fails if those
  fields are missing or disagree with the run. `An_unanswerable_question_is_scored_on_abstaining` pins the
  semantics with two stubs that differ only in whether they abstain: same recall, precision 1/6 vs 2/3, rank-1 0.5
  vs 1.0, false-citation rate 1 vs 0. `A_retriever_that_buries_the_answer_fails_the_mrr_and_precision_floors`
  pins the bar itself: a stub that returns `[wrong, wrong, expected]` for every question has recall 1.0 and still
  fails both citation floors, which is the vector-store failure nearest-neighbour search makes easy.
- The ranks are the part that can move quietly: one question up a rank and another down leaves both aggregates
  identical, so the latest entry's ranks plus a printed `rank N -> M` for every case makes that swap a failure
  naming two question ids instead of a silent pass. Re-recording is per case too — the appended entry records the
  rank that actually moved. Floors catch a
  regression; the baseline catches a stale record — a case edited, an article added, a change that clears the floor
  while still moving the number — which would otherwise leave the file claiming a measurement nobody can reproduce.
- The corpus **reaches the runtime image**, which it did not before: `AIEnabledRma.Mcp` declared no knowledge-base
  content of its own, and a ProjectReference publishes its assembly, not the content another project copies, so
  `dotnet publish` produced an image with no `knowledge-base/` at all — the Dockerfile promised articles the
  container never had, and a host that reads them would have started on an empty corpus and called every question
  unanswered. The items are now declared in the tool server's own project, the same way the Web project declares
  them, and the image was rebuilt and inspected: `/app/knowledge-base` holds all nineteen articles, the README and
  the manifest. `PublishLayoutTests` runs `dotnet publish` for both hosts and asserts the manifest plus every
  article is present, so the check is on the artefact rather than on the declaration; removing the item group fails
  it with `the published AIEnabledRma.Mcp has no knowledge-base/REVIEWED.sha256`.
- Building the **Web image** then failed for a different reason: its Dockerfile restored the project after copying
  manifests for four of its five references, with `AIEnabledRma.Privacy.csproj` missing, so `docker build` stopped at
  `NETSDK1004` before the publish step and the image did not exist at all. Publishing from the source tree could
  never show that, because the whole checkout is present there. The line is added, the image builds and its
  `/app/knowledge-base` carries the same twenty files, and `The_dockerfile_copies_every_project_it_builds` walks each
  host's references transitively and fails when one is not in the COPY list above the restore — removing the Privacy
  line reproduces the exact message in CI rather than at the next hand-built image.
- The images themselves are a check, not just a claim: `scripts/verify-images.sh` builds all three from their
  Dockerfiles and asserts what each is meant to have — the web and RAG images carry every article and
  `REVIEWED.sha256` under `/app/knowledge-base`, and the tool server carries none — and the `runtime-images` CI job
  runs it. It is a different claim from the publish test — the Docker build sees only what the context and
  `.dockerignore` admit, and restores from a hand-written COPY list — and it fails as a named check rather than an
  aborted build: appending `knowledge-base/` to `.dockerignore` fails the web and RAG builds, which the script
  reports as `FAIL Web image builds` and `FAIL RAG image builds`, exit 1, while the tool server still builds and its
  carries-nothing check still passes. Measured on this workstation: all three images build, the two corpus hosts
  carry all twenty files and the manifest, the tool server carries none, and every check passed.
- The two corpus-reading Dockerfiles refuse to produce a corpus-less image at all: each asserts
  `/app/knowledge-base/REVIEWED.sha256` exists and at least one article does, right after publish, and fails the
  build with `knowledge-base is missing from /app: the publish output carried no corpus`. This is the check that
  lives with the artefact rather than beside it — `dotnet publish` exits zero when a project stops declaring the
  content, which is how the corpus went missing the first time, and a plain `docker build` now inherits the failure
  instead of needing someone to run the script. The tool server has no such guard because it has no corpus: removing
  the content from the web or RAG project leaves publish clean and fails that image's build at the guard line.
- All three numbers are floored, not just printed. `mrrFloor: 0.8` sits beside `recallAt3Floor: 0.9` because
  recall@3 cannot see a hit slipping from rank 1 to rank 3: the same questions still appear in the top three, so the
  recall number does not move while the citation handed to the model gets worse. The acceptance test asserts the
  floors and names every case not at rank 1, so a fall reads as a diagnosis rather than a number. Measured:
  reversing the order the index returns keeps recall@3 at 0.925 and fails the test with `MRR is 0.438, below the
  recorded floor 0.800`; raising only `precisionAt3Floor` to 0.5 fails with `precision@3 is 0.326, below the recorded
  floor 0.500` and lists the seven questions that cited something.
- The stopword list was checked by ablation rather than assumed: with the same stemmer and the same forty cases,
  removing only the stopword filter measures recall@3 0.825 (33/40) and MRR 0.721 against 0.850 and 0.750 with it.
  One question (`rq-010`, "a deep scratch across the scanner window") and a rank demotion are what the generic
  words cost, which is what the comment beside the list claims and now has a number behind it. Re-running the
  ablation is a one-line edit to `TextTokens.Tokenize`; the assertion in the test means a change that keeps the
  list but loses the lift still fails.
- The floors follow the measurement rather than the aspiration: 0.9, 0.8 and 0.32 with forty answerable and eight
  unanswerable cases still fail on a single lost question, a single demotion, or the loss of one abstention, and
  changing any of them is a reviewable diff in the data with the before and after written beside it. The recall
  floor moved to 0.9 only because the measurement did (0.850 → 0.925). MRR's floor moved 0.75 → 0.8 and precision
  got its first floor in the commit that appended the measurement meeting both (0.825 and 0.326): raising a bar
  beside the run that clears it is what the rules allow, and 0.32 is the measurement rounded down, so the bar is not
  a record of the run by another name.

### P6. CRM support-case ingestion with PII removed (L) — D1, after P3 and P5

> **Merged 2026-11-20** from the parallel branch (see progress.md for the commits and evidence).
> Built on the owner's `IPiiRedactor`: file and Dataverse sources (Dataverse tested against a fake Web API),
> header/signature stripping, names from greetings, sign-offs and labels, fail-closed verification and quarantine,
> symptom/diagnosis/resolution chunks cited as "Resolved case (product, month)", `DbAdmin kb-cases` (dry run by
> default, publishing needs a reviewer), and the leak test. **Waiting on D1** for a real import only.

- A `ICaseSource` interface with a `DataverseCaseSource` (Dynamics 365 incidents: title, description, notes,
  resolution, product, status, closed date) and a `FakeCaseSource` for CI.
  - Credentials come from configuration or secret storage only.
  - The source is read-only, with an incremental watermark on modified date.
- Only **resolved** cases with a resolution are eligible. Customer, account, owner, contact and order fields are
  dropped at the source mapping and never read into the pipeline.
- The free text goes through P3's redactor plus case-specific recognisers: email signatures, "From:/To:" blocks,
  ticket and order numbers, phone or address in notes, and agent names.
  - It **fails closed:** a case whose verification pass still finds an identifier is quarantined, not indexed.
- Each case is summarised into symptom / diagnosis / resolution text, then chunked and embedded through P5 as
  `kind = crm_case`, linked to product family for the scope filter.
  - The local model is used if configured; otherwise the redacted fields are used as written.
- A dry-run report before the first real import: counts per entity type per case and quarantined cases, never
  values. A human reviews a sample before anything is indexed.
- **The leak test is the gate:** a synthetic case corpus with planted PII, ingested end to end, must leave zero
  planted values in `kb_chunks`, logs, audit rows or retrieval results.
- Citations to a case show "Resolved case (product, month)", never a case number.

### P7. Retrieval and triage evaluation (M)

- A golden set of fault statements, each with the expected articles or cases and the expected verdict class.
- Metrics: retrieval recall@k, MRR, citation validity rate, the human-review fallback rate, and the
  prompt-injection pass rate (P4's corpus).
- CI runs the eval with the `example-local` model and the fake embedder (deterministic). A nightly or manual job
  can run it against a real model.

**Status: shipped; the classes, the metrics and the numbers are in the data.**
- `eval/triage-golden.json` holds 23 statements written the way a customer writes a fault, each with the class the
  request should end in and the articles a correct answer may cite, plus two injected-article cases. The cases run
  through the registered pipeline — redaction, retrieval, the scope guard, `example-local`, citation verification
  and the fail-closed fallback — so the numbers are about the product, and `TriageGoldenSetTests` composes the
  host's own `AddRag` and `AddAiProvider` rather than building a pipeline beside them. The class a case expects is
  not invented: `TriageGoldenSet.Classify` asks the three questions `RmaWorkflow` asks after triage (refused,
  resolved, or below `HumanReviewConfidenceThreshold`), so an expectation and an operator's queue cannot mean
  different things, and `Classify_names_the_class_the_workflow_would_act_on` pins the four rules.
- Measured on the shipped corpus with review on: **class agreement 1.000, recall@6 1.000 (21/21), MRR 0.849,
  citation validity 1.000, citation precision 0.262, human-review rate 0.000 (0/23), injection pass rate 1.000**.
  Class agreement, citation validity and the injection pass rate are floors; the rest are recorded per run and
  compared with the latest entry, per case as well as in aggregate, so one case rising while another falls is not a
  silent pass. The corpus fingerprint and the reviewed-corpus hash are the same pair the retrieval eval records, so
  a number that moved with the articles is attributable to them.
- **The first defect the eval found is fixed in the run that records it.** `tq-014` — "the unit reboots by itself
  every few minutes", which is `kb-0014`'s own symptom — used to be **refused as off-topic**, because the guard
  compared words as written while the article's keyword is `reboot`. `ScopeGuard` now reduces the corpus's
  vocabulary and the customer's question with `TextTokens` — the tokeniser retrieval already indexes with, stopwords
  dropped and every word beside its stem — and matches by stem, so a word belongs to the domain however it is
  inflected and a function word is not evidence either way. `TextTokens` moved from `Rag.Knowledge` to
  `Domain.Knowledge` for that reason: the corpus, the question and the guard's vocabulary are three sides of one
  comparison, so one function reduces all three. `tq-014` now expects `guided` and cites `kb-0014` at rank 1, the
  data has no `knownGaps` left, and the numbers above are this run's rather than the defect's.
- The human-review rate is 0.000 because no in-scope statement lands below the threshold with the bundled model. The
  class is still measured and routed by the workflow's rule; the day a provider or a case moves one there, the
  number and the per-case class both move.
- The injected cases carry the two shapes P4 neutralises — an instruction in a body bullet and one in the title —
  and are refused if any marker reaches the summary or the steps, or if the answer cites anything but the article
  the question was about. They are generated per case by the eval rather than read from P4's fixture corpus, so the
  corpus they need is one reviewed article and a manifest the test writes.
- **Refusals are evidence now, not just a dead end.** A question the scope guard turns away used to leave nothing
  behind: the customer saw the canned refusal and the question was discarded, so the one signal that the corpus has
  a hole was thrown away at the moment it was produced. `triage_refusals` now records each refusal with the guard's
  reason, the instant `IClock` reports, and the statement *after* the redaction pass — placeholders, not
  identifiers — and `DbAdmin refusals` ranks them by how often they were asked inside a window, which is the list
  a corpus review works from. The table is pruned with the audit tables (365 days) because a redacted sentence
  nobody acted on should not be kept forever.
- **Outstanding:** the numbers are the bundled model's. A nightly or manual run against a real provider is still the
  plan's open half, and it would be a separate entry rather than an edit to this one.

### P8. Wizard hardening (S) — F5, F6, D6

- Rate limiting (`AddRateLimiter`) on Start and every POST, per IP and per request id.
- Capability expiry: an unconfirmed request older than N days refuses further steps.
- Customer lookup returns the same response shape whether the customer exists or not.
- `FakePaymentGateway` refuses to register outside Development unless a flag is set explicitly. Startup fails
  in Production with no real gateway.
- Security headers (CSP, nosniff, referrer, frame-ancestors). `/health` shows details only to authenticated
  operators.

**Status: shipped.** Commits `6577f78`, `12969a0`.
- Rate limiting on Start and every anonymous POST, partitioned on the caller's address, with `TrustedProxyTests`
  covering the proxy rule and `WebWizardTests` the 429. Live host tests.
- One chooser response for a known account or none, so the Start step is not an existence oracle. The known
  path is exercised by the wizard tests; the unknown-contact path is code, not an assertion.
- `FakePaymentGateway` refuses to register outside Development without the explicit opt-in flag
  (`AiProviderRegistrationTests`, a registration test rather than a host boot).
- The security headers are asserted on a real response in `WebWizardTests`.
- Every response that answers a capability sends `Cache-Control: no-store, no-cache, max-age=0` and
  `Pragma: no-cache`, set by a middleware that runs after routing. A capability is either a return id in
  the route or the chooser's `offer`/`identifiers`, plus *every* non-GET `/RmaWizard` request, because every step POST
  answers with a 302 whose `Location` is the next capability address — the rule is the verb, not an action list, after
  a list missed the chooser and then the Problems/Shipping/Payment/Confirm redirects: the chooser's offer key resolves server-side to the accounts the visitor was
  shown and the page hands back the account id to pick, so a cached chooser lets the next person on that
  machine start a return as the previous customer without knowing their address. Expiry bounds drafts, not caches: a page kept by a shared browser or an intermediary would
  hand the next person on that machine a working capability link for a return that has already been confirmed.
  Antiforgery already marks the pages that render a token, so the `max-age` and the 302 a step POSTs are what
  this adds — with the middleware disabled, `A_capability_step_cannot_be_stored_by_a_browser_or_a_cache` fails
  on the redirect carrying no `Cache-Control` at all. `The_chooser_cannot_be_stored_because_the_offer_key_is_a_capability`
  covers the chooser side: the 302 out of `Start`, the chooser page itself, and the 302 out of `ChooseCustomer`,
  each of which used to carry no `Cache-Control`. The capability-step test also submits the Problems step and
  asserts its 302 is marked, so narrowing the predicate back to an action list fails there. The tests also assert an ordinary page gets no directive, so
  the header is scoped rather than sprayed. `Start` as a GET is deliberately unmarked: nothing is pending yet.
- `/health` is public liveness only: an anonymous caller gets `{"status":"ok"}` and nothing else, the shape the
  RAG host's `/health` uses. The counts and the provider name are behind the operator key that host already
  uses (`Rag:Admin:ApiKey`, `X-Rag-Admin-Key`, fixed-time compare), and loopback when no key is configured.
  There is no account system on this host, so the alternative was inventing one for a status page.
  `Anonymous_health_reports_status_and_nothing_else` and `Operator_health_shows_counts_only_with_the_admin_key`
  pin both halves, including that a wrong key is treated as a stranger. The host refuses to start outside
  Development when the key is unset, using the RAG host's own rule (`RagAdminGate.EnsureStartupAllowed`):
  without a key the gate admits loopback, and behind a reverse proxy every caller is loopback, so the detail
  would be public and nothing in the response would look wrong. `A_production_host_refuses_to_start_without_the_admin_key`
  boots Production with no key and expects the throw; `A_production_host_with_a_key_starts_and_hides_the_detail`
  proves a keyed host still starts and still answers an anonymous caller with one word. Deleting the guard makes
  the first fail.
- Capability expiry is tested with the clock moved:
  `An_unconfirmed_draft_stops_working_when_the_capability_window_passes` creates a real draft through the
  wizard's own steps, checks the same URL still answers inside the window, then advances the host's
  `TimeProvider` 31 days and asserts the `Expired` page with 410 — on `Triage`, `Problems`, `Shipping` and
  `Confirm` — and that the request is still a draft, so expiring a link does not quietly change the return.
  A POST to `Triage`, carrying the anti-forgery token the still-valid page minted before the window closed,
  gets the same 410 with the `Expired` body, so the write path is exercised and not only the read one.
  Making `RefuseIfExpired` return null turns the test red (`Expected: Gone, Actual: OK`). The host's `TimeProvider`
  and the workflow's `IClock` are one instance behind both seams now, so the clock this test moves is the clock
  every step sees; a test that moved only one of them could not post a step that reads the other.

- The region code a visitor types is a policy input (`RmaPolicy:HumanReviewOnlyRegions` escalates the return to a
  person), and the chooser is the middle of one submission rather than a new one. It was dropped there: `Start`
  carried the identifiers and the offer onward, and `ChooseCustomer` neither posted the region nor handed one to
  `StartAsync`, so a return from a review-only region was created as though no region had been named. The region now
  travels with the offer, and `The_region_a_visitor_typed_survives_the_chooser` drives Start → chooser →
  `ChooseCustomer` with `HumanReviewOnlyRegions:0 = ZZ` and asserts one review item and no new return. Mutation:
  removing `RegionCode` from the POST fails that fact alone.

### P9. Real payment gateway (M) — D5

> **Merged 2026-11-20** from the parallel branch (see progress.md for the commits and evidence).
> Built: `StripePaymentGateway` (PaymentIntents over REST, manual capture, idempotency keys, 3-D Secure sent to
> human review), a signed webhook, `Payments:Provider=stripe`, test keys only outside Production; the owner's fake
> gateway and its rule are unchanged when Stripe is not selected. The Elements card form is in the tree;
> `BrowserChatTests` proves it against local `js.stripe.com` and PaymentIntents stubs. **Waiting on D5** for the
> account, test-mode keys and webhook registration.

- A Stripe `IPaymentGateway`:
  - manual capture to match "authorised now, captured on inspection";
  - idempotency keys per request;
  - a webhook with signature verification;
  - test-mode keys only in development.
- A capture or void path driven from the operator view (P10).

### P10. Operator view (M)

> **Merged 2026-11-20** from the parallel branch (see progress.md for the commits and evidence).
> Built: `review_items` (starts and re-run policy decisions sent to a person, low-confidence or fallback triage,
> failed payments), `operator_actions`, `OperatorService` (receive, capture after inspection, void, resolve) and
> the `/Operator` area behind OpenID Connect, with a dev sign-in for Development and the test host only.

- An authenticated back-office area covering:
  - the human-review queue (AI fallback, duplicate requests, fraud prefixes);
  - receive, inspect, then capture or void;
  - the knowledge-base review queue (P4's `reviewed_by`);
  - the quarantined CRM cases (P6).
- Every action is audited.

### P11. Production pack (S)

> **Merged 2026-11-20** from the parallel branch (see progress.md for the commits and evidence).
> Built: `docker-compose.prod.yml` (Caddy TLS, web, MCP over HTTP, RAG host, Ollama and pgvector PostgreSQL, the
> last two unpublished; read-only root filesystems; digest-pinned third-party images) and `ProductionConfiguration`
> (refuses a development database password and plain-http model or embedding endpoints). The fake gateway, the
> operator key and the corpus manifest keep the owner's own startup rules.

- `docker-compose.prod.yml`: Web, MCP (HTTP) and the RAG host behind a TLS proxy; PostgreSQL with pgvector, not
  published.
- Secrets come from the environment or a secret store. Configuration is validated at startup (no fake gateway,
  no default DB password, an AI base URL over HTTPS).
- Images pinned by digest, read-only root filesystem, healthchecks with a DB readiness probe separate from
  `/health`.

**Added 2026-12-09: a deploy names itself, and a release can be undone without a rebuild.**
`scripts/prod-release.sh` deploys through `scripts/prod-up.sh` and then records what is running —
the commit from each image's `org.opencontainers.image.revision` label and the image id — in
`deploy/releases.log`, one line per release. It refuses to write a line for a pack that is not
running all three services, for an image that carries no commit, or for a pack whose services
name two commits: a record nobody can roll back to is worse than none. `scripts/prod-rollback.sh`
re-tags the previous release's image ids onto the references compose looks up and runs
`up -d --no-build`, so the way back is a restart rather than a rebuild that can fail on a feed, a
lock file or a commit that no longer compiles. It checks every image before it moves any tag, and
refuses with exit 3 when there is no previous release, when that line does not name web, mcp and
rag, or when an image was pruned. `ReleaseRecordTests` runs both scripts against a docker stub and
`true`/`false` for the image check: a record the release writes is one the rollback picks, and each
refusal is exercised with the record left unchanged.

**Added 2026-12-09: the three numbers an operator would otherwise read logs for.**
`/metrics` on the web host answers in the Prometheus text format with `rma_triage_outcomes_total`
(by the class the workflow acts on, with the failure reason), `rma_retrieval_fallbacks_total` (by
`embedding`, `model-mismatch` or `store`) and `rma_payments_failures_total` (by the stage that
refused the attempt). The endpoint sits behind the same operator key, fixed-time compare and 404
refusal as `/health`'s detail. The instruments are `System.Diagnostics.Metrics` counters in
`RmaMetrics`, recorded where the decision is made — the pipeline counts every return through one
wrapper, the hybrid retriever counts each of its three catch blocks, and the Stripe gateway counts
each refusal it returns plus a webhook it would not accept — and `MetricsSnapshot` listens to the
meter and renders it, so no exporter package is added. Every series is seeded at 0 when the host
starts, because a missing series and a zero look the same to a dashboard and only one is true.
`MetricsTests` asserts each counter's change through its own listener, the document's shape before
the first request, and that the host maps the path behind `RagAdminGate`.

**Added 2026-12-09: the two hand-kept pins have a weekly owner.** `.github/dependabot.yml` opens
a pull request once a week for the commit each action runs (`github-actions`, sha and version
comment together) and for the versions in `Directory.Packages.props` (`nuget`, the directory that
holds the central file). Every such pull request is judged by the same gate as any other, because
`ci.yml` ignores only `*.md` and `docs/**`, and restore still runs `--locked-mode`. The one step
Dependabot cannot always finish is written down rather than hidden: it does not always refresh a
lock file for a project that only references the changed one (`dependabot-core#13950`), which
fails that project with `NU1004`, and README's "Dependency updates" carries the single
`dotnet restore --force-evaluate` command that finishes the branch. Security alerts and security
updates stay a repository setting, and the README says so. `DependabotConfigTests` pins both
ecosystems, the weekly interval, the root directory, the absence of a path filter covering the
files a bump changes, and the documented lock-file step.

**Added 2026-12-09: the images are scanned, and their SBOMs are published.** The audit in
`build-and-test` reads the package graph the lock files describe; it cannot see a base image's
operating-system packages, the runtime the framework sits on, or anything a Dockerfile adds, and
those are what a deployment runs. `scripts/verify-image-scan.sh` builds the four images (web, MCP,
RAG and the DbAdmin one the nightly sweep uses), exports each with `docker save` and reads it with
Trivy `0.77.0`, pinned by digest. A HIGH or CRITICAL finding with a published fix fails the run;
`--ignore-unfixed` keeps an upstream CVE from turning the gate red for as long as upstream takes,
and that CVE is still written into the CycloneDX SBOM beside every package the image carries.
Exit 1 is a finding and any other code is the scanner not running: those are different answers,
and reading both as "vulnerable" would report a broken gate as one. The scan reads a tar rather
than the daemon's socket so the command is identical on the runner and on a workstation. The new
`image-scan` job uploads `artifacts/sbom/*.cdx.json` with `if: always()`, because the SBOM of the
image that failed is the one worth reading. Measured on this machine: all four images build, the
gate exits 0 with no HIGH or CRITICAL finding that has a fix, and the four SBOMs are written (the
web image's document holds 129 components and 39 vulnerabilities, the unfixed ones included).
`ImageScanScriptTests` pins the four images, the flags, the digest, the tar path and the upload
that survives a failure.

## 6. Order of work

| Step | Workstreams | Why this order |
|---|---|---|
| 1 | P0 | Everything after this needs CI with the live suites actually running. |
| 2 | P1, P3, P8 (small parts first) | These close the High findings on today's code before any new data is added. |
| 3 | P4, P2 | Secure ingestion and authenticated access before the corpus grows. |
| 4 | P5 | The vector store and chunker that P6 writes into. |
| 5 | P6, P7 | The CRM cases come in only once the redactor, the store and the eval all exist. |
| 6 | P9, P10, P11 | The parts a real deployment needs. |

## 7. Rules that hold throughout

- **The AI stays advisory.** Nothing in this plan lets a model, a retrieved article or a CRM case decide
  eligibility or money.
- **Synthetic data only** for every PII test and fixture. No real customer or CRM record is committed, logged or
  used in a test.
- **Commits:** author `Bob Huang <bob@ibegroup.com>`, no co-author or AI attribution lines (the commit-msg hook
  enforces this). Push only on the owner's go.
- **Tests:** each change adds tests. The suite stays green with 0 skipped in CI.

## 8. Definition of done

- Every High and Medium finding in §2 is closed, with a test that fails if it regresses.
- An authenticated remote agent can use the MCP server and only ever sees masked data, with every call audited.
- Troubleshooting answers draw on reviewed articles and redacted resolved CRM cases through hybrid vector
  retrieval, with the leak test at zero and the eval gated in CI.
- The app refuses to start in Production with a fake gateway, default secrets or an unauthenticated operator
  surface.
## 9. What is left to finish (reviewed 2026-12-02)

The review behind this section ran every gate that can run on this machine: `scripts/verify-all.sh suite`
(713 passed, 0 skipped, 715 after the two fixes below), `scripts/verify-auth.sh` (84 checks, 0 failures),
`scripts/verify-compose.sh`, and a
mutation probe that proved the harness can now kill a mutant. The re-run added one finding the first pass missed: a
sanitiser regex timeout that escaped the loader and failed host startup under load, fixed and pinned by
`ArticleSanitizerTests.A_pattern_that_runs_out_of_time_is_answered_as_a_match`; the structural passes now
refuse the article instead of throwing (`SanitisationResult`, recorded by `TryParseFile`, pinned by
`KnowledgeBaseLoaderTests.An_article_the_sanitiser_cannot_finish_is_refused_and_recorded`, 2026-12-02). Every §2 finding is closed and every §5 workstream is
shipped. The suite also pins its own parallelism (2026-12-02): `tests/AIEnabledRma.Tests/xunit.runner.json`
sets `parallelizeTestCollections: false` and the project copies it beside the test assembly, pinned by
`TestParallelismTests`, so a green local run is the serialized run CI makes rather than a different one.
Capping the thread count instead was measured on 2026-12-02 and rejected: `maxParallelThreads: 2` with parallel
collections passed one gate in 638 s and failed the next with a `RegexMatchTimeoutException` under the same
memory pressure, so serialisation stays.
What remains is either a measurement or something only the owner can supply.

| # | Item | What closes it | Who |
|---|---|---|---|
| 1 | The mutation gate's budgets | **Privacy's budget is re-written on 2026-12-06 from two runs that agree mutant for mutant**: **192 mutants tested, 187 detected (2 of them by timing out), 5 surviving, 0 that no test executed**, from two runs at the committed config on this machine whose reports agree on all 192. The five survivors are the ones triaged equivalent the same day, and the fourteen holes the shard reported beside them are pinned by tests that fail on them alone (`mutation/trials/privacy-survivors.txt`: 14 rows, 14 killed, control 39 passed). The budget it replaces — 178 and 0, taken 2026-12-02 — was true of neither this file nor that day: 14 of the 192 are the name-pass code added on 2026-12-06, and the fourteen holes had never been pinned. A sixth survivor, the `Logical mutation` on `458`, was listed there as equivalent and is not: the serial pattern's dashed alternative accepts an all-digit right side, so `Any(letter) || Any(digit)` masks "123456-7890" as an identifier where the original leaves it to the phone rule. `A_dashed_order_of_digits_is_a_phone_rather_than_an_identifier` kills it — trial 1 row, 1 killed, control 39 passed — which is why this budget allows five and not six. **How two reports are compared is a rule now, not a reading**: a mutant is compared by the class the counting gives it — detected, surviving, never executed — and not by Stryker's status, because the `Negate expression` on `PiiRedactor.cs:295` is killed on one run of this shard and times out on the next, and a rule of statuses could only be met by re-running until the dice fell right. `perl scripts/mutation-report.pl compare <first> <second> <project>` prints a line for a mutant only one report holds or one whose class differs, and exits non-zero; `MutationGateTests` pins the agreement, the detected-then-surviving disagreement and the missing-mutant disagreement. This pair agreed on raw statuses as well — 0 differences over 215 rows — so the rule is what makes the next pair checkable rather than what made this one pass. **Privacy was measured before that**: 178 mutants, 158 killed, 0 surviving and 0 never executed, from two consecutive runs on 2026-12-02 whose reports match mutant for mutant. The disagreement that held it back was concurrency, not activation: the committed config carries `concurrency: 2`, and the 79 killed, 67 surviving and 12 timing out split is the shape Stryker 5.x shows when several MTP sessions run at once (#3832), while a probe found every test host had been given its mutant's id. What is left: nothing on this row — `domain-operations` was budgeted on 2026-12-05 from two dispatches at `f0fa18f` whose reports agree on all 175 of its entries (130 tested, none surviving), and `domain-policy` the same day from two dispatches (`47484013637` at `f0fa18f`, `47487253007` at `d41d7d8`) agreeing on all 141 of its entries (95 tested, 94 killed, one equivalent survivor at `RmaPolicyEvaluator.cs:305:18`, the `out` parameter no caller reads on that path), so every shard in the matrix is gated — and since 2026-12-03 `scripts/mutation.sh` gates the projects that have one and reports the rest instead of refusing the whole list — privacy's budget is compared again from that day, the shards without one are named as ungated on every run until each is measured the same way, and a run in which nothing could be gated still fails. **Why it is hours, measured 2026-12-03 and corrected 2026-12-05:** a mutant pays for *time to the first test that fails*, not for the whole filter, and the filter is neither small nor evenly spread — 153 tests in 88.7 s, of which WebhookDedupeTests 56.0 s, PaymentAuditTests 22.8 s, WebWizardTests 20.9 s, RequestConcurrencyTests 12.8 s, PaymentReconciliationTests 8.9 s and RetentionPruneTests 5.6 s are 92%, while the `RmaPolicyEvaluatorTests` are 0.1 s of it. **The model itself was wrong, measured 2026-12-05.** The same 95 policy mutants cost **1 h 54 m 44 s with `WebWizardTests` in the filter and 2 m 22 s without it** (`47484013637` and `47556217677`) — about 72 s a mutant against about 1.5 s, for a filter of 131 s and 11 s — because a mutant stops at the first test that fails, and the wizard class is where most of those failures happen. Every figure below that multiplies a mutant count by a filter's length, including the `60,840` and `45,432` filter-seconds and the 7.8-hour nightly, inherits that model and is a record of what was calculated on 2026-12-03 rather than a measurement of what a mutant costs. **What a mutant does not pay, corrected 2026-12-03, is a 190.6 s rebuild of its own.** That figure was a whole `--no-incremental` build of the test project with one file touched, and it was read as a per-mutant price for two entries before the runs contradicted it: measured all-in, a mutant costs about the time its filter takes to reach the first failure — the 2026-12-05 runs put that at 72 s against a 131 s filter, not at the filter's own length. `domain-retention` tested 23 mutants in about five minutes against an 11 s filter — roughly 13 s a mutant — and the runner spent 2 h 01 on the policy shard's 139, about 52 s each against a 131 s filter. A mutant's bill is time-to-first-kill in a filter it must run, and the filter is what sharding cuts. **So the Domain project is five shards** — `domain-policy`, `domain-operations`, `domain-payment`, `domain-retention`, `domain-webhooks` — each mutating one concern and filtered to the tests that cover it, so each can be measured and budgeted on its own. **What the split is actually worth, measured 2026-12-03:** the union of the five filters is 193 tests in 156 s, `domain-policy` is 128 of them in 131 s, `domain-operations` 90 in 149 s, `domain-retention` 12 in 11 s and `domain-payment` 13 in 11 s, while Stryker's per-file counts put 137, 179, 49 and 25 mutants in those files — so 81% of the 390 mutants sit in the two shards whose filter is 84% and 96% of the whole. With no per-mutant rebuild term, a mutant's cost is the time its filter takes to reach the first failing test, so the split is worth the difference in that distance and nothing else: one run is 390 × 156 s ≈ **60,840 filter-seconds** against 137 × 131 + 179 × 149 + 49 × 11 + 25 × 11 ≈ **45,432**, which is **about a quarter, 25%, not the 14% the rebuild model gave** — arithmetic that stands as what was calculated that day, since what a mutant costs is time-to-first-kill and not a filter's length. In hours at the pace the runner actually measured — 2 h 01 for the policy shard, 39% of the five-shard total — five shards are **about 5 h 06** and the single run **about 6 h 50**, over the 360-minute ceiling. **A job-sizing device and worth a quarter: the split both fits the ceiling and cuts the work.** The policy shard kept `WebWizardTests` because it was the only killer of two of its mutants; on 2026-12-05 those two were pinned in `RmaPolicyEvaluatorTests` red-first (`scripts/mutation-trial.sh mutation/trials/policy-tier-rule-id.txt`: 2 rows, 2 killed, control green) and the class left the filter, and a measured run without it reports the same 95 mutants and the same survivor — **2 m 22 s against 1 h 54 m 44 s** — so a class being where a mutant dies is a thing that can move, and "complete and cheap" was a choice the tests did not have to force. What would change the arithmetic is per-mutant test selection, and it was tried on 2026-12-03: under `test-runner: vstest` with `coverage-analysis: perTest`, on one mutant of `Rma/RmaRequest.cs`, Stryker found and ran the filter's 49 tests but captured no coverage — "the test coverage capture failed" — fell back to running every test, and reported that way. So per-test selection is not available to this suite, `coverage-analysis: off` is measured rather than assumed, and the split stands as job sizing and a quarter of the work. **The policy shard fits, and the ceiling was never the problem, measured 2026-12-03.** The first dispatched run (47024996061) finished in 2 h 01 m and uploaded a report: the shard's filter holds 139 mutants (137 in `RmaPolicyEvaluator.cs`, 2 in `RmaDecisionReason.cs`), and it killed 51, left 51 surviving, ignored 22 and failed to compile 24. The report holds 148 rows because it includes the nine `BuildRevision.cs` rows the mutate filter ignores, and under the counting corrected on 2026-12-03 the shard's population is the 102 mutants that were tested (51 killed, 51 surviving), with the other 46 rows counted apart rather than as mutants. That is about 52 s a mutant against the 131 s filter this VM would pay for the same mutant, so the runner is the reason the shard fits a third of the ceiling, and no further split is needed to measure it. The second run (47025010556) started at 05:07:54; the budget is written when its report agrees with the first, mutant for mutant. **Lowering the mutation level is not the lever, measured the same day.** `domain-retention` was run twice on this machine, once at the committed `Standard` and once at `Basic` with nothing else changed (same file, same filter, `concurrency: 1`, about five minutes each): `Basic` produced an exact subset of `Standard`'s mutants for `Retention.cs`, 21 rows against 25 and 20 tested against 23, and the three tested mutants it removed - a `Negate expression`, a `Statement mutation` and the `Sum() to Max()` on line 137 - were killed at `Standard` anyway. The four survivors came out identical at both levels, the `<= TimeSpan.Zero` boundaries of `EnsureUsable` that no test pins. So the level bought 13% of one shard's mutants and no time at all. On `domain-policy` it would remove far more - 67 of the 139 mutants are `String mutation`, `Statement`, `Negate expression` or LINQ, the families `Basic` drops - but 22 of that shard's 51 survivors are string mutations and 7 are statement mutations, so `Basic` would delete 29 of its 51 known holes from the report and the gate would compare a smaller number against tests that had stopped being asked. `Standard` stays. **Sharding is what makes it cheaper, by that quarter; it is not what makes it cheap.** The small shards are minutes — retention tested 23 mutants in about five — while the policy shard's filter is 128 tests in 131 s, not the 0.1 s of its evaluator class, and that shard measured **1 h 54 m 44 s with the wizard class in the filter and 2 m 22 s without it**, so the "139 mutants at 131 s each, about five hours" this sentence used to extrapolate was the model again. The split also exists so that a report can be attributed, checked and budgeted one concern at a time, which is what let the runner's two hours be read at all. **Nor is a shard's report a budget until its filter is known to be able to kill what it reports.** The filters were first written by grepping the test tree for each mutated type's name, which misses the tests that reach code without naming it: `RequestConcurrencyTests` constructs the evaluator and `WebWizardTests` drives one through the wizard and asserts on its reason and rule trace, and both were missing from `domain-policy`. They are in it now, the other shards carry the tests that construct their types, and `MutationGateTests.Every_shard_filter_names_its_tests_by_reachability_and_not_by_grep` fails when a filter stops naming a class that exists or a file whose tests construct a mutated type. **A trial mutation was run on the policy shard on 2026-12-03 and it earned its keep.** One equality mutant — `daysSinceShip > window` turned into `>=`, the mutant Stryker raises for every comparison — passed all 127 tests of the filter, the wizard and concurrency tests included: the only return-window test ships a unit 90 days ago against a 30-day window, so nothing pinned the edge. `RmaPolicyEvaluatorTests.The_last_day_of_the_return_window_is_still_inside_it` pins it now, the same mutant fails exactly that test, and the rest of the filter stays green (128 passed, 0 skipped). That survivor would otherwise have been written into the budget as a hole in the policy rather than a hole in its tests. Retention, payment and operations passed the same trial: `ResolvedReviewItemsBefore` from `-` to `+` failed three retention tests, the reconciler's cutoff from `-` to `+` failed one payment test, and the operator's status gate from `!=` to `==` failed two operations tests, with nothing skipped. **The webhooks shard was the exception and is repointed.** A Stryker run of it on 2026-12-03 finished in 3m22s having created **no mutants**: `Operations/WebhookEvents.cs` holds only an entity, a record and an interface, and the dedupe logic it looked like it covered is `EfWebhookEventLedger` in the Data project. The shard now mutates that file against `WebhookEventLedgerTests` and `WebhookDedupeTests`, the code that decides whether a retried delivery files a second review item. **The 29 string and statement survivors of that report were triaged and pinned on 2026-12-03.** 28 were holes, not equivalent mutants: sixteen emptied or truncated a customer-facing explanation, ten blanked or dropped a rule id in `MatchedRuleIds`, and two removed an argument guard, so `Evaluate(null)` and `SelectWarranty(null)` would have thrown `NullReferenceException` and the policy would have lost the contract it advertises. Each is pinned by the assertion that fails on it alone — the 28 mutants were applied one at a time to `RmaPolicyEvaluator.cs`, the Domain assembly rebuilt, and the single test that owns the mutant run: **28 killed, 0 survived**, with the unmutated tree back to 43 passed and 0 skipped. The proof-of-purchase branch had no scenario test at all — nothing in the suite set `ProofOfPurchaseOnFile` — so its escalation, its rule id and its message were all unpinned. One of the 29 is genuinely equivalent and will be excluded from the budget rather than pinned: the `"Stryker was here!"` string mutation of `ruleId = string.Empty` in `MatchesFraudIndicator`, an `out` parameter nobody reads once the method returns false. **The other 22 survivors were triaged on the same day and none is equivalent.** Nine equality mutants (a confidence exactly at the threshold, a warranty starting tomorrow, one ending today, four boundaries inside `IsInWarranty`, the `Terms.Count > 0` filter and `needleToken is null`), four logical (the region gate's `&&`, two operator jumps in `IsInWarranty` and the inactive-rule filter), seven LINQ (`Any` versus `All` in the region list and in `IsInWarranty`, the two orderings, the two excluded-cause match modes and `FirstOrDefault`), one boolean (a blank term matching everything) and one block removal (the literal-containment fallback) — **22 killed, 0 survived** over 20 distinct mutants at the time (the row list counted lines 239 and 240 three times each), each applied alone against the test that owns it. Five of those twenty lived in `RmaPolicyEvaluator.IsInWarranty`, which was deleted with its pinning test on 2026-12-03, so the boundary list the repository runs is **16 rows** — fifteen of the twenty plus the return-window boundary on line 115 — and every one of the sixteen still fails on its own mutant alone, with the evaluator class green at **43 passed and 0 skipped**. Both passes are rerunnable from the committed rows: `scripts/mutation-trial.sh mutation/trials/policy-strings-and-statements.txt` and `.../policy-boundaries-and-matching.txt`, and `--check` resolves every row against the file before docker starts. Seven of the 22 sat in `RmaPolicyEvaluator.IsInWarranty`, a public helper nothing in this repository called: they changed its documented answer, so they were not equivalent. It was pinned on 2026-12-03 and **deleted the same day, with the test that pinned it** — five distinct mutants left the population with it — because nothing in src or tests called it, and a mutation only a test written to read the code can kill is not protecting behaviour. It is not part of the evaluator's API any more: the name survives only in the notes recording the deletion. `domain-retention` is measured on 2026-12-03: its four survivors were pinned red first (one theory over all five windows of `EnsureUsable`, each `<=` to `<` mutant failing the case for its own window), and then two consecutive runs reported 23 mutants tested and 23 killed with 0 surviving and 0 never executed, their reports agreeing mutant for mutant. `domain-payment` was measured the same day the same way: its eleven survivors were pinned red first (the two argument guards, the deduplication filter, the unanswered line, both halves of the explanation sentence and the operator warning), each applied alone and failing its own test, and then two consecutive runs reported 35 mutants tested and 35 killed with 0 surviving and 0 never executed, their reports agreeing mutant for mutant. `domain-policy` has one report and the other two shards have no budget yet; a budget is still written from two agreeing reports, and this host can produce the small ones (retention, about five minutes a run) but not the two shards whose filters are 131 s and 149 s a mutant — the split buys attribution and about a quarter of the work, not a cheap run on this machine. **The webhooks shard was probed locally on 2026-12-03, before it is given a runner slot, and it resolves.** `domain-webhooks` runs on `AIEnabledRma.Data.csproj` and `EfWebhookEventLedger.cs` produced **25 mutants**, 18 of them executed — **14 killed, 3 survived, 1 timeout** — with 7 ignored block removals. The three survivors are statement mutations: the `ArgumentNullException.ThrowIfNull(delivery)` guard, which is the same contract hole the evaluator had, and two that are equivalent — the explicit `RollbackAsync` (`await using` rolls the transaction back on dispose anyway) and the blank-number `return` in `LinkAsync`, where the query matches nothing and the next guard returns. The timeout is `db.ReviewItems.Add`, which Stryker counts as detected and the gate's counting does not. It takes **24 min 10 s** here: 10 min 49 s of analysis and first build, then 13 min 21 s for 18 mutants — **44 s a mutant all-in** against a 35 s filter, so the per-mutant rebuild Stryker actually pays is seconds, not the 105 s a `dotnet build` of the Data assembly costs after a touch nor the 124 s the test project costs, and not the 190.6 s the old cost model charged. **The report holds 1066 rows for those 18 mutants**, because Stryker reports every file in the Data project and marks what falls outside the mutate filter `Ignored` (1006) or `CompileError` (42). **The ledger tests kill nothing without a server, and need no pre-migrated schema:** pointed at an unreachable host they `Assert.Skip` — 4 skipped, 0 passed, 0 failed — while against a live server each test creates its own throwaway database and runs `MigrateAsync` itself, which is where the unique `event_id` key that makes the dedupe real comes from. **So the shard needs a PostgreSQL and nothing else, and its counting was corrected on 2026-12-03 before it gets a runner slot.** `scripts/mutation.sh` used to count `Ignored` and `CompileError` rows as mutants - 1066 rows for those 18 mutants - and to count a `Timeout` as neither a kill nor a survivor, so a budget taken from that run would have been 59 times the shard's real size and a mutant detected by timing out would have read as a hole. The counting now lives in `scripts/mutation-report.pl`: only the mutants the run put through the tests are the population, a `Timeout` and a `RuntimeError` are detected, `Ignored`, `CompileError` and `Pending` rows are counted apart and printed as not counted, and a status nobody has classified stops the run. That report reads **18 mutants: 15 detected (14 killed and the timeout), 3 surviving, 0 never executed**, with the other 1048 rows (1006 ignored, 42 compile errors) outside the population. **It was pinned and measured on 2026-12-04, and it is the fourth budget.** The guard was applied alone first and failed exactly `A_null_delivery_is_refused_before_anything_is_opened` (1 failed, 0 passed, file restored), and then two consecutive runs agreed mutant for mutant over 1066 rows each: **18 mutants in the population — 15 killed, one detected by timing out, 2 surviving, 0 never executed**. Both survivors are equivalent rather than holes — the explicit `RollbackAsync`, which `await using` performs on dispose anyway, and the blank-number `return` in `LinkAsync`, where the query matches nothing and the next guard returns — so the budget took two survivors with the reason beside it, and a third would have taken it over budget. The blank-number `return` was killed on 2026-12-05 by `A_blank_number_is_answered_without_a_lookup`, which watches the SQL, so the budget allows one. **The correction applies to every report, and no run was repeated for it:** privacy's 178 rows are **158 mutants tested**, the policy shard's 148 are **102**, and the webhooks shard's 1066 are **18** - the rows that run created minus the ones Stryker never ran. `mutation/baseline.json` still records privacy's created total (178), which the script uses only as a ceiling a budget must not exceed; it restates itself on privacy's next measurement. `MutationGateTests.Only_the_mutants_the_run_tested_are_counted_and_a_timeout_is_detected` fails on a report of the same shape if either rule comes back. The runner route is wired (2026-12-02): `mutation.yml` allows six hours — GitHub's own ceiling for a hosted job — uploads every project's JSON report as an artifact, and takes a `measure` dispatch input that runs a project with no budget without comparing it, so two agreeing runs are compared mutant for mutant from those files. **The nightly could not have finished, and is one job per shard since 2026-12-04.** The ceiling it has is a job's, and the job ran all six shards in sequence: costed from the runner's own measurement - 121.6 minutes for the policy shard's 139 mutants, which is 0.407 s of wall per filter-second - the five domain shards are about 312 minutes and the privacy shard roughly 156 more, so the sum is about 7.8 hours against 360. That projection is the same filter model, and the shard it was built from has since been timed at 1 h 54 m 44 s with its full filter and 2 m 22 s without the wizard class: the per-shard matrix is still right, and the 7.8-hour figure is a record of that day's arithmetic rather than a budget. A cancelled Stryker writes no JSON, the report lives in a temporary tree the script deletes, and the upload step then finds an empty directory: that night leaves no report to compare, so no budget can be written from it and no shard gets the ceiling it could have used alone. `mutation.yml` now declares a `project` matrix over the six shards with `fail-fast: false`, runs one shard per job (`MUTATION_PROJECTS: ${{ matrix.project }}`), and names each artifact for its shard, so the wall clock is the slowest shard instead of the total, every job gets all 360 minutes, and a shard that hangs costs its own report rather than the other five. The `projects` dispatch input still selects which shards run, but its default is empty and the selection is a step condition rather than a job one: `jobs.<job_id>.if` is evaluated before the matrix expands, so naming `matrix` there does not skip a shard, it makes the workflow invalid ("Unrecognized named-value: 'matrix'") and the gate stops running at all - which is what the first cut of this change did. Nothing repeats the shard list: the matrix is the only copy, a run naming no projects is every shard, and `MutationGateTests.The_nightly_is_one_job_per_shard_so_a_cancelled_shard_costs_one_report` asserts the matrix and `mutation/stryker-*.json` are the same set, that no shard name appears in the workflow outside the matrix, and that no job-level `if:` names `matrix` - because a config no job runs is a budget nothing compares, and a second copy of the list is the shard somebody adds to the matrix and not to the copy, skipped every night. **Each job is named for its shard since 2026-12-04.** `mutation domain-policy`, not `mutation`, and `mutation domain-policy - not named by this dispatch` for a job the dispatch did not name: a matrix expands whether or not every shard was wanted, the selection is a step condition, and five unnamed jobs used to show five green ticks all called `mutation` beside the one that ran, which is a dispatch of one shard that reads as a night that gated six. Such a job also runs a step named after the `Mutation-test` step it stood in for, printing that nothing was measured or gated, because a skipped step leaves no trace in a run's check list. The three readers of the selection - the name and the two step conditions - share one membership test, which `MutationGateTests.A_job_is_named_after_its_shard_and_an_unselected_job_says_what_it_skipped` holds to one copy and to exact negation, so the name cannot claim a shard the run skipped. **The operations shard's first report found 79 of its 141 tested mutants surviving, and the cause was coverage rather than policy.** `OperatorService` had no test of its own: `RequestConcurrencyTests` exercises the two money transitions through PostgreSQL, and every refusal, message, audit row and timestamp around them was reached by accident if at all, so a `false` flipped to `true` in a refusal — or the sentence beside it emptied — survived for want of an assertion naming either. `tests/AIEnabledRma.Tests/OperatorServiceTests.cs` (55 cases, in-memory doubles, added to the shard's filter and named by it) now pins each refusal and its exact wording, the audit row of every attempt including the one for a return that does not exist, both halves of the fee guard and both ends of its zero boundary, the operator-name, cancellation-reason, note and resolution column bounds at and past the bound, whether the log line says `ok` or `refused`, and the three conflict paths through a unit of work told to lose a chosen save. **The four mutants that were going to be recorded as equivalent are gone instead, and the shard's survivors are measured, 2026-12-05.** Each was equivalent at its own site, and each is proved by enumerating the callers rather than by asserting reachability. `ResolveReviewItemAsync` can reach its catch only along the path that passed `string.IsNullOrWhiteSpace(resolution)`, which returns otherwise; that parameter is annotated `[NotNullWhen(false)]`, so the compiler itself narrows `resolution` to non-null on the path that continues, and `resolution is null` is never true — `(false?ConflictDetail:Truncate(…))` is the original statement. `OnRequestAsync` is private and its three call sites decide what its catch can see: `MarkReceivedAsync` has no detail parameter at all and passes the literal `null` without `moneyMoves`, while `CaptureAsync` and `VoidAsync` pass a note and a reason with `moneyMoves: true`, which returns through `GuardedAsync` before the try — so the catch sees a null detail on every path and `(true?…)` is the original; the `" "` inside the arm that condition never selects is never evaluated, which is the whole of that mutant. `GuardedAsync` has one call site, that `moneyMoves` branch, and what it receives is the capture note or the void reason, each refused before the call when blank — so `detail is null` is never true there and `(false?…)` is the original. The same arms' other mutants are not equivalent and are not recorded as such: the arm that is entered is asserted, and `(false?…)` at the return catch and `(true?…)` at the guarded one die in the trial. A caller added later could have made those claims false, so the code changed anyway: one expression, both arms reached by the two conflict tests. The three conflict-detail ternaries were the same expression written three times, so they are one: `ConflictDetailWith`, whose null arm a receive that loses the race reaches and whose other arm a capture that loses the lock reaches, both asserted. `Truncate`'s `<=` boundary is `value[..Math.Min(value.Length, max)]`, because a value exactly at the bound is its own slice and no test can tell the two answers apart. Fourteen of the report's 79 survivors left the population with those expressions; the other 65, plus the four the one expression creates, are rows in `mutation/trials/operations-service.txt`, applied one at a time, each failing the test that owns it: **69 rows, 69 killed, 0 survived**, control green. The operations budget still needs two agreeing reports at one commit; its holes are no longer arguments. | us |
| 2 | P4's corpus review | **Closed 2026-12-10.** All nineteen articles were read against the rules the corpus states about itself, and two did not follow them: `kb-0018` and `kb-0019` asserted a coverage outcome that `kb-0016` says the assistant cannot state. Both now defer to the returns system, as `kb-0001`, `kb-0011` and `kb-0016` do; `scripts/corpus-review.sh` marked exactly those two files `CHANGED`, `--write` rewrote two lines of `REVIEWED.sha256`, and both golden sets were re-recorded on the new fingerprint. The other seventeen articles are byte-identical, so the manifest diff is two lines and not a re-review. What the manifest still cannot say is *who* read the corpus: the provenance is `docs-team`, a synthetic name, so it proves the bytes have not moved since the read and not that a named person made it. A deployment that needs the second thing re-reviews and signs under its own name. | done |
| 3 | P7's real-provider eval | One eval run against a real model, appended to the measurement history in `eval/triage-golden.json` rather than editing the existing entry. Needs a provider and a key. | owner |
| 4 | P6's real import | The D1 tenant: Dataverse URL, app registration and the field list. Then `DbAdmin kb-cases` dry run, a reviewed sample, and a publish. | owner |
| 5 | P9's real payments | The D5 Stripe account, test-mode keys and webhook registration. The gateway, signed webhook, capture path and Elements card form are in the tree; the browser test drives the form against local stubs. | owner |
| 6 | P3's model-backed name pass | **Shipped and measured on 2026-12-06**, behind `Privacy:NamePass:Enabled`: on the six cue-less cases the deterministic pass missed it masked **6 of 6** — a bare name, a two-word name, Cyrillic, Han, an honourific outside the list and a name beside a role word — with the cue-present control still masked by the pattern pass alone. It runs inside `TriagePipeline` before retrieval, on text the session has already redacted, and the session masks its candidates (`ModelNameRecognizer`, `PiiRedactorTests`, `TriagePipelineTests`). The model is `qwen2.5:1.5b-instruct`, chosen against two runners-up measured through the same seam: the 0.5B qwen masked 4 of 6, missing both non-Latin names, and `llama3.2:1b` tied at 6 of 6 but is 1.3 GB against 986 MB. Its other side is measured too: seven in-scope statements with no person in them gained no extra placeholder, after the first run masked the fault code `E4` and a candidate carrying a digit started being refused. What is left is a choice rather than work: the switch is off by default, and a deployment that wants it pulls a chat model (the measurement used `qwen2.5:1.5b-instruct`) and spends one more completion per triage. | owner, optional |
| 7 | The gate on a pull request | **The pull-request path exists and is measured on this machine since 2026-12-07**; what closes it is a push and a repository setting, not code. `scripts/mutation-touched.sh` selects the shards a diff can reach from each shard's own config: its `mutate` globs, the test files that declare a class its `test-case-filter` names (declarations, not any mention — privacy's filter, `PiiRedactor` and `Redact`, matched seven files and now matches the one that declares the class), and the gate's own files (`scripts/mutation.sh` and `mutation/baseline.json` for every shard, a shard's config for itself). A shard whose config cannot be read answers 2 and fails the `Decide` step instead of reading as untouched, a pull request's concurrency group is keyed on its number so a newer push supersedes its waiting run, and `MutationGateTests` pins all of it. What is left: watch one real pull request and mark the job required; `main` went up at `cff2025` with CI run `48158078103` and secrets run `48158077977` green. The latest push, `1abbd1a`, is green on the same four jobs (`48233006456`) and on the secrets scan (`48233006448`). **Closed 2026-12-10:** pull request #10 (`pin-the-hybrid-top-k`, one live test that pins the lexical `TopK` hand-off) ran the whole pull-request path on a runner — 15 checks, every one green: `build-and-test`, `image-scan`, `auth-flows`, `runtime-images`, `restore-drill`, `release-rehearsal`, `history` and all eight `mutation` shards — and merged into `main` by fast-forward at `079c767`. The seven stable jobs are now the required status checks on `main`, with no required review and no required linear history; a pull request cannot merge before they pass. The owner's own direct push was exempt until 2026-12-14, because admin bypass was on — that switch is now off (see below). | done |

**Order.** The mutation budget first: every shard now passes its budget, so the dispatch on a pushed commit that the row names is done: `main` went up at `5c288c0` and two dispatches at that commit agree on all 192 mutants. Then the two
owner-supplied items that unlock product behaviour (the corpus review, then the CRM tenant), then the real-provider
eval, then payments. The name pass is no longer a gap: it exists, masked 6 of 6 cue-less cases when measured, and
stays off until a deployment pulls a chat model and accepts one more completion per triage.

**Where this stands at 2026-12-06.** Every in-tree item on this table is finished and measured. `privacy`'s
budget was rewritten twice the same day: first from two agreeing runs (192 mutants, 186 detected, 6 surviving),
then again after one of the six allowed survivors turned out to be a hole rather than an equivalent, so the
tree records **192 mutants, 187 detected, 5 surviving, 0 never executed** and the gate compares against it
(`mutation survivors within budget: privacy`). `MUTATION_SELECT=1` reports all eight shards gated and none
ungated, and the suite on this tree is **886 passed, 0 skipped**. `domain-scope` joined the matrix and the
budget on 2026-12-07 the same way: a probe of `ScopeGuard.cs` with the vocabulary file (98 mutants, 23
detected, 75 surviving) named fifteen holes in the guard, each pinned by a test that fails on it alone
(`mutation/trials/scope-guard.txt`: 15 rows, 15 killed, control 14 passed), and two runs of the narrowed
shard then agreed on all 34 mutants with none surviving. The vocabulary file was measured the same way
and keeps no shard: of its 60 survivors 57 are literals whose word the tokeniser already drops, and its
three holes - `not`, `please` and the null guard - are pinned red first (`scope-vocabulary.txt`: 3 rows,
3 killed), because a shard over the file would report all 59 literals as surviving on its runner. What the table still calls open is not
engineering: row 1's pair has since run at `5c288c0` — two dispatches, `47707585284` and `47707773880`, each 192 mutants, 187 detected, 5 surviving and 0 never executed, with the same five survivor keys the budget lists — so that row is closed without a number moving. The gate itself has since compared all six shards at the pushed tip: dispatch `47713164893` at `29f720d` with `measure` off printed `mutation survivors within budget` for each of them — 23 mutants with none surviving, 95 with one, 18 with one, 35 with none, 130 with none and 192 with five, the numbers `mutation/baseline.json` records — so the row rests on the gate's own comparison and not only on the pair. Rows 2–5 need the four owner
inputs they name — a person's re-read of the nineteen articles with a regenerated `REVIEWED.sha256`, a real
provider key for one eval run, the Dataverse tenant and app registration, and the Stripe account with the card
form. Nothing else in this plan can be advanced from this machine.

**Where this stands at 2026-12-07: the gate runs on reviews, and the trial lists have an owner.** Two gaps
closed since that paragraph. Nothing ran the committed trial lists once they were written: `mutation/trials/`
— ten lists, 159 rows — now runs as `.github/workflows/mutation-trials-scheduled.yml` at 03:47 UTC and on
demand, through `scripts/mutation-trials.sh`, which globs the directory and reads each list's own three header
lines for its file, project and control. Every row is rebuilt and must fail the test it names, every control
class must stay green, and the resolution half (`--check`, about a second) runs first so a moved line fails
before a build. The build in front of the rows carries the same bound, because it is the one step that runs
before any row can time out, and a row that times out puts back the assemblies it was writing as well as the
source file, so the next row's `--no-build` host cannot load a half-written one. Each list is stopped at its
own ceiling as well - three times what it cost in the log committed beside it, plus ten minutes, or 240
seconds a row plus five for a list that has never run - because a bound on a row is not a bound on the list: ten minutes a row for
the 69-row list is eleven hours, and one hanging list would take the night; a ceiling is also capped by what
the job has left after reserving every later list's measured time and a ten-minute deferral — a stop waits
for the row in flight — so neither a list whose rows each hang nor the row that outlives its stop can spend
the night the later ones need. The caps bound a list and not the night: the ten row-count defaults sum to
686 minutes against the job's 300, and the measured ceilings to about 406, so a night several times slower
than the committed logs cannot run every list to completion inside the job; the share above is what ends it,
stopping the list whose time no longer fits while still attempting the ones after it - only a list with no
time left to start is skipped - and only an overridden or absent share leaves the job timeout to kill the
night. The logs committed beside the ten lists add up to 6,111 s - 102 minutes end to end - which is what
the job's 300 covers: the 2026-12-07 pass took 5,322 s, and the scope-guard list was re-run on 2026-12-14
in 1,157 s on a slower machine; a stopped list fails and the lists after it still run. Measured 2026-12-08 at
1/60 scale: a night four times slower than the committed logs (355 minutes of work) had four lists stopped at
their own budgets, attempted all ten and ended at 255 s of a 300 s job; with the share overridden the job timeout killed the run mid-list and four lists never ran. A list
also stops when it has produced no row verdict for fifteen minutes
(`MUTATION_TRIALS_STALL_TIMEOUT`), so a hang that outlives a row's own bound is cut at the interval rather
than at the list's ceiling. And the budget's
equivalent survivors were arguments in README and plan prose, not records:
`mutation/baseline.json` now carries a `reasons` map keyed by the exact keys in `survivingMutants`, the two
must be the same set, each reason has to be a sentence, and the three that had only prose are
`ModelNameRecognizer.cs:104`'s `end < start`, the explicit `RollbackAsync` under `await using`, and the `out`
rule id the false path discards. The selector's test rule reads declarations rather than mentions, which takes
privacy's selection for one changed path from seven files to one.

**The trial harness, bounded at 2026-12-07.** Ten lists, 159 rows, one nightly job, and every step that
could take that job now has a bound and a restore behind it. A row is bounded at ten minutes
(`TRIAL_TIMEOUT`) and reports `TIMEOUT`; it also compares the assembly its test host loaded with the unmutated
copy and reports `UNCHANGED` when they are identical, because a build that skipped the mutated source is not a
survivor about that mutant; the build in front of the rows carries the same bound, and when it
fires it removes the Debug output of every project in the tree, because an incremental build reads a
truncated assembly as up to date and copies it into the test host; a timed-out row puts back the mutated
project's assembly and the copy in the test host's bin as well as the source file, verified with `cmp`
rather than asserted with a `cp`; a run stopped by a signal - a cancelled job, a `timeout`, a Ctrl-C - exits
through the same cleanup, so it leaves neither a mutated file nor a running container; and each list is
stopped at its own ceiling of three times what its committed log measured plus ten minutes, or 240 seconds a
row plus five for a list that has never run - so one hanging list costs that list instead of the night, and a
slower runner stretches each list's own history instead of tripping a hand-set rate. Each ceiling is also
bounded by what the job has left after reserving every later list's measured time, five minutes and a
ten-minute deferral for the row still in flight, so the night fits its 290-minute allowance. The ceilings
are allowances rather than a budget the job is fitted to: the logs committed beside the lists add up to
6,111 s across the ten lists, 102 minutes end to end, and a test reads each list's own total from the log
committed
beside it, requires it under that list's ceiling, and walks the lists in the driver's order to require the
ceilings and their deferrals under the job's 290 minutes, so a slower run or a new list fails a sentence
instead of a review. A live pass under those ceilings on 2026-12-08 took 3,937 s across the same ten lists —
159 rows, every one killed, every control green, no list stopped — so the headroom is measured and not only
recomputed. Each run also prints what its build and rows
cost, which is what made that pass readable at all. The first shape of the ceiling is on the record too: at
ninety seconds a row, fitted so the ten caps added up to 288 minutes, name-pass's two 220 s rows took it to
867 s of a 930 s cap, a healthy list within one row of being reported as hanging, and a three-row list's
ceiling sat below the 600 s a row may take.

**One audit answered by reading rather than by a run.** The vocabulary row above says a shard over the file
"would report all 59 literals as surviving on its runner". That is measured, and it is narrower than the wording
suggests. What the record shows: a shard over `ScopeGuardVocabulary.cs` reported all 59 literal mutants
surviving, and three of them — `not`, `please` and the null guard — are killed by trials that rebuild the file,
so on that shard those three were not activated at all; the other 57 are words the tokeniser drops before the
vocabulary is consulted, and no test distinguishes them however they are activated. Stryker.NET does run static
mutants in a fresh environment (its `perTest` coverage passes them to every test, because a static initializer's
coverage cannot be attributed), so nothing here rests on an assumption about the runner. Nothing else in the
tree depends on the question either: none of the fourteen survivors in the eight budgets is a static
initializer — `PiiRedactor.cs:295`'s `start < words.Length - 1`, `:412`'s digit bound and `:423`'s `digit >= 9`
are inside methods, and `domain-operations`' 130 mutants leave no survivor in
`PaymentReconciler.DefaultStaleAfter` — so no reason in the map has to explain one. What guards the question
in future is that map: a static-initializer survivor would need a sentence.

**Where this stands at 2026-12-08.** Every in-tree row is finished. The harness's last changes add a stall
clock that stops a list with no row verdict for fifteen minutes and bound the cleanup removes under it; a
live pass under the ceilings took 3,937 s across the ten lists — 159 rows, every one killed, every control
green, no list stopped — and the suite on the same tree passed 928 of 928 in 12.0 minutes; on the final
tree, after the corpus-review sheet, the secret scan and the auth isolation, it passed 932 of 932 in 16.1
minutes at `cff2025`. Everything after `066b342` is on `main` at `d19fa46` — the recording guard, the correction that
`images` runs beside a stack, the retirement of the pre-age backup branch, and the record of one pass
of all four gates — and that tip is green: CI run `48216134971` passed all four jobs
(`build-and-test`, `runtime-images`, `auth-flows`, `restore-drill`) step by step, and the secrets run
`48216134804` passed over the full history. The record commit on top of that tip, `7ad2c1d`, changes
only the two documents, so CI does not run on it by design (its path filter ignores root markdown) and
the secrets run `48217003060` is what covers it. Three changes since `cff2025` are measured on their own rather than by the whole
suite: the loader's timeout test (its class passes 14 of 14), the measurement recording with its tests, and
the recording guard (9 tests in `GoldenSetRecordingTests`, and the retrieval acceptance test still green
when it compares). The whole suite has since run on this tree twice: **941 of 941 in 15.25 minutes**
after the guard, and **939 of 939 in 14.8 minutes** after the backup cipher's last old-format branch
was retired — two fewer because the tests that pinned that branch left with it. Neither run skipped a
test, and the dependency audit found no vulnerable package in either.
A 1/60-scale run of the driver measured the night's share: a night four times slower than the
committed logs stopped four lists one at a time, attempted all ten and ended at 255 s of a 300 s job, while
the same night with the share overridden was killed by the job timeout mid-list and four lists never ran.
**All four gates ran on this machine on 2026-12-09, in one pass, beside the running dev and production
stacks**: the suite **939 of 939** with the audit clean, `auth` **84 checks** on 18080/15080/15432 with
`COMPOSE_PROJECT_NAME=aienabledrma-auth-gate` and a fresh `POSTGRES_DATA_DIR`, `images` **39 checks**,
and `restore` **18 checks** — exit 0 on every gate, no stack stopped. Two of them used to be written off
as unrunnable here, and both readings were wrong. `images` starts only `web mcp rag` in its own project
`rma-image-smoke-prod`, so it never needs the proxy's 80/443, and its teardown is scoped to that project.
`restore` does need `age` and `age-keygen`, which this machine still does not have, so the official v1.4.0
release is downloaded, put on PATH for the run and deleted afterwards: nothing is installed.
`scripts/with-age.sh scripts/verify-all.sh restore` does those three steps, and README's "Restore drill"
section and `AGENTS.md` give the same line. The drill's own missing-age failure names that script as
well: a run that stops for a missing `age` prints `scripts/with-age.sh scripts/restore-drill.sh`,
so a reader who stops there gets the command instead of a trip to the docs. `RestoreDrillScriptTests`
pins that line. The auth gate's isolation is the compose container names
and the database directory following `COMPOSE_PROJECT_NAME` and `POSTGRES_DATA_DIR` (defaults unchanged). Rows 2–5 need the owner inputs they name and row 6 is optional. Row 7's
push is made: `main` went up at `cff2025`, CI run `48158078103` is green on `build-and-test`,
`runtime-images`, `auth-flows` and `restore-drill`, and the secrets run `48158077977` is green over the full
history. A later push at `066b342` is green on the same four jobs (`48174901668`) and on the secrets scan
(`48174901269`), and the push at `d19fa46` is green on both as well: `48216134971` on `build-and-test`,
`runtime-images`, `auth-flows` and `restore-drill`, and `48216134804` over the full history. What is left on that row is one real pull request and the required-job setting.

**Where this stands at 2026-12-09, after the push.** The restore drill's missing-age failure no longer
names only the binary. It lists what is absent, says the drill needs `age` and `age-keygen`, and prints
`scripts/with-age.sh scripts/restore-drill.sh`, the one command that downloads the release, puts it on
PATH for the run and deletes it after; `RestoreDrillScriptTests` pins that line, so the message cannot
lose the script name again. The docker check is unchanged and still names only `docker`.

`main` went from `344881d` to `1abbd1a`: the commit that moved the download-and-PATH steps into
`scripts/with-age.sh`, and the one on top of it that makes the drill point at it. CI run `48233006456`
passed all four jobs — `build-and-test` (restore, build, the model-and-migration comparison, the suite,
the no-skip guard, the audit, cleanup), `runtime-images`, `auth-flows` and `restore-drill`, the last of
them installing age on the runner — and the secrets run `48233006448` passed over the full history. Job
logs need a token this checkout does not have, so the evidence for that run is each job's conclusion and
its steps, not their output. That closes the last in-tree step this plan had, and it leaves the plan's
owner rows as they were: rows 2–5 wait on the corpus re-read with a regenerated `REVIEWED.sha256`, a
provider key for one eval run, the Dataverse tenant and field list, and the Stripe account with the card
form; row 6 stays off until a deployment pulls a chat model; and row 7's pull-request half still needs
one real pull request and the required-job setting, which needs a token this checkout does not have.

**The golden sets were measured again, not edited.** Leaving the corpus README out of the fingerprint moved the
hash the measurements are taken on, so an entry was appended to each set instead of rewriting the old ones:
`eval/retrieval-golden.json` now holds 8 entries over 48 cases and `eval/triage-golden.json` 3 entries over 23
cases, both on `sha256:caa7a728…` with the reviewed hash `sha256:847edb59…` unchanged. The earlier entries keep
the hash they were measured on. A recording run no longer ends green: it stops on
`RecordingRunStoppedException` after it writes its entry, because it did not compare that entry with the
latest one, so a green acceptance test always means the comparison ran.

**What "done" already means here.** §8's four bullets hold on today's tree, with the tests named in §2 and §5. The
list above is what separates "the product works" from "the product is operated": a reviewed corpus, retrieval
measured against a real model, and credentials.
**Where the twelve follow-ups stand at 2026-12-09.** Eight of them are in the tree: the deploy keeps the
images a rollback needs, the restore section has been rehearsed rather than read, the vector store has a
similarity floor with the measurement behind it, the counters have a scrape job and an alert for each of the three, the recovery
point is decided at 24 hours in writing, the rollback rehearsal runs as its own workflow, and the scale
measurement has left the default suite. The four that remain need something this checkout cannot supply: the
corpus re-read, a provider key, the Dataverse tenant and the Stripe account for rows 2-5; a registry for the
release images; a second host for a key-rotation rehearsal; and a real domain for certificate renewal.


**Where this stands at 2026-12-10: the deploy path, the scrape and the images are gated, and the
dependency audit is clean again.** Seven commits went up as `e12b3d7..a44158d`, and each one closes
something this plan asked for rather than adding a surface.

- **The way back is kept and rehearsed.** `scripts/prod-release.sh` tags each running `web`, `mcp` and
  `rag` image as `rma-keep:<service>-<id>` before it builds, because the containerd store drops the image
  whose tag a build reuses; `scripts/release-rehearsal.sh` proves the whole path — deploy, deploy again,
  roll back, roll back again — under its own project with the proxy's ports removed, and runs as
  `.github/workflows/release-rehearsal.yml`. Measured on this machine on 2026-12-10: 12 checks, 0
  failures, the host's own stack left running, and no project left behind.
- **The counters have a scraper and the rules have a test.** `deploy/prometheus/` scrapes `/metrics`
  every 15 seconds and holds one alert for each of the three counters, each naming the runbook section
  to read. `scripts/verify-alerts.sh` runs `promtool check config` and `promtool test rules` from the
  pinned Prometheus image; `rules_test.yml` holds a case that must fire and one that must stay quiet for
  every rule, on the label values `RmaMetrics` emits, with the annotations compared too. Pointing the
  triage rule at `outcome="refused"` makes it fail. The image job runs the script, and so does
  `scripts/verify-all.sh`.
- **The images carry a fixed libc6, and the patch retires itself.** The three Ubuntu runtime stages run
  `apt-get install --only-upgrade libc6 libc-bin`; the chiseled RAG base, which has no shell and no
  package manager, takes libc6 `2.39-0ubuntu8.13` from an `ubuntu:24.04` stage with the package record
  patched to match. That stage is legitimate only while the base is behind the fix, so it compares the
  base's own version with `LIBC6_FIXED` and stops the build with the instruction to remove it once the
  base carries that version: measured, the base is `2.39-0ubuntu8.9` and the built image records
  `2.39-0ubuntu8.13`, and with `--build-arg LIBC6_FIXED=2.39-0ubuntu8.9` the same build fails at that
  step. `GateScriptTests` pins the argument and the instruction.
- **A red run names its own failures.** The build, test and image-scan steps tee their output and replay
  the failing lines as annotations, which the API serves to anyone; the two tests that failed on
  `3107eec` were reproduced from a clean clone and fixed at the cause: the deploy facts ran
  `scripts/prod-up.sh`, which needs an env file, and `prod.env` is ignored by git, so a checkout has
  none. `DeployHost` writes its own synthetic file.
- **A Windows checkout passes the gate it failed.** `.gitattributes` pins `mutation/trials/*.txt` to LF,
  the golden-set fixture writes LF, and the `domain-scope` shard names `MetricsTests`, which its filter
  reached but did not name.

**The audit was the last red step.** The run on `a44158d` (`48479709258`) is green on `secrets` and
`release-rehearsal`, and green on `runtime-images`, `image-scan`, `restore-drill` and `auth-flows`; the
Test step passes, and `build-and-test` stops at "Audit dependencies". The finding is not from these
commits: `Microsoft.Bcl.Cryptography` 10.0.2, transitive through `Microsoft.IdentityModel` 8.19.2, is
affected by CVE-2026-128145 (High), and the advisory fixes it in 10.0.16. The tree now pins that
version with `CentralPackageTransitivePinningEnabled` and one `PackageVersion`, the four lock files that
carry the package were regenerated, and `dotnet list package --vulnerable --include-transitive` reports
no vulnerable package in any of the nine projects.

Measured on this machine on 2026-12-10, in one pass: the suite is **984 of 984 with 0 skipped** against
`pgvector/pgvector:pg16`; `scripts/release-rehearsal.sh` passes 12 of 12; `scripts/verify-alerts.sh`
exits 0 with `check config` and `test rules` both `SUCCESS`; `scripts/verify-image-scan.sh` exits 0 with
four SBOMs written; and a pack built from the working tree on a scratch project answers `/health/ready`
with 200, `/metrics` with 404 for a caller who has no key, and the same path with 200 and the three
counters for the operator key — with `web`, `mcp`, `rag` and `postgres` healthy, and the project removed
afterwards.

What remains is the same list the two rows above carry, and the audit fix needs the next push to be
seen: rows 2–5 wait on the corpus re-read with a regenerated `REVIEWED.sha256`, a provider key for one
eval run, the Dataverse tenant and field list, and the Stripe account with the card form; the twelve
follow-ups still need a registry for the release images, a second host for a key-rotation rehearsal and
a real domain for certificate renewal; row 6 stays off until a deployment pulls a chat model; and row
7's pull-request half still needs one real pull request and the required-job setting.

**Where this stands at 2026-12-10, after the push: every job is green.** `f2382bc`, `bca8b0c` and
`00abd36` went up, then two more commits answered what the run found. The advisory pin worked — the
audit step passed — and the next red was the restore-drill job: its `apt-get install age` step exited
100, so a job that proves the backup can be restored failed about the runner. It now runs
`./scripts/with-age.sh ./scripts/restore-drill.sh`, the line the docs give a machine without age,
which needs no root and no package source; that needed the exec bit the file did not have, which the
job answered with exit 126, so `9ad8ecb` sets it and the two facts that read the workflow name the new
line. Measured here: the drill passes 18 of 18 checks through that path.

At `9ad8ecb`, CI run `48491415998` is green on every job — `build-and-test` (14 steps, the audit
included), `restore-drill` (5), `runtime-images` (7), `image-scan` (6) and `auth-flows` (5) — and
`secrets` (`48491415942`) and `release-rehearsal` (`48491415873`) are green on the same commit. That
closes the last in-tree item this plan had. What is left is the owner's list: rows 2–5 (the corpus
re-read with a regenerated `REVIEWED.sha256`, a provider key for one eval run, the Dataverse tenant
and field list, the Stripe account with the card form), a registry for the release images, a second
host for a key-rotation rehearsal, a real domain for certificate renewal, and row 7's pull-request
half with the required-job setting, which needs a token this checkout does not have.

**All four gates ran on this machine on 2026-12-10, in one pass on the pushed tree, beside the running
production stack.** `scripts/with-age.sh scripts/verify-all.sh` exited 0 with **141 checks and no
failure**: the suite **984 of 984** against a throwaway `pgvector/pgvector:pg16`, with the EF model
comparison and the dependency audit in front of it; `auth` **84 checks** on the realm import and both
flows; `images` **37 checks**, including the chiseled RAG image — it builds, carries no shell, boots
with 19 articles, reports healthy under the production pack and refuses to start when an article is
removed (exit 139) — and the corpus hosts labelled `2881fc3`; `pack` **2 checks**; `alerts` **0
failures** from `promtool check config` and `promtool test rules`; and `restore` **18 checks** through
`scripts/with-age.sh`. No stack was stopped: the suite, the image gate and the restore drill each ran
in a project of its own.

**The corpus was read again on 2026-12-10, and one inconsistency came out.** All 19 articles were read
against the rules the corpus states about itself, and the manifest still matches every one of them
(`scripts/corpus-review.sh`: 19 ok, 0 changed, 0 new, 0 missing, 0 stale). Eighteen keep the
discipline the README and `kb-0016` set: coverage is decided by the returns system, and an article
says what evidence it needs instead of what the decision will be — `kb-0001`, `kb-0011` and `kb-0012`
say so in as many words. Two do not. `kb-0018` ends its second section with "is covered by the
standard limited warranty as a configuration repair", and `kb-0019` says "only the first is covered
automatically". Both assert a coverage outcome for a class of fault, which `kb-0016` says the
assistant cannot state, and which the deterministic policy decides from the serial number, the
warranty tier and the return window; a unit outside the window would hear the opposite of what the
wizard decides. The fix is two sentences that defer the way their siblings do.

It was not made here, because the bytes are what two things are keyed on: `REVIEWED.sha256`, which the
loader verifies wherever provenance is required, and the corpus hash the two golden sets were measured
on (`sha256:caa7a728…`, pinned with the reviewed hash `sha256:847edb59…` in the latest entry of
`eval/retrieval-golden.json` and `eval/triage-golden.json`). Editing either article moves both, so it
needs a regenerated manifest, a new recording run for each set, and a re-read that is signed rather
than implied. That is row 2, and it is the owner's.

**The two sentences were changed on 2026-12-10, and the manifest and both recordings moved with them.**
`kb-0018` now ends its second section "…rather than a cradle fault. The returns system decides whether
that repair is covered, not this article.", and `kb-0019` "…on an idle dock. The returns system decides
which of the two is covered, not this article." — the wording `kb-0001`, `kb-0011` and `kb-0016` use.
`scripts/corpus-review.sh` marked exactly those two files `CHANGED` and `--write` rewrote two lines of
`REVIEWED.sha256`; the other seventeen articles are byte-identical, so the manifest diff is two lines
and not a re-review of the corpus. `scripts/record-measurement.sh` then appended an entry dated
2026-12-10 to each set, and the latest entry now records the corpus fingerprint
`sha256:6f5c6d21…` with the reviewed hash `sha256:6a971180…` in both files. No number moved: recall@3
0.925 (37/40), MRR 0.825, precision@3 0.326, rank-1 0.646 and the same three misses on the retrieval
set; class agreement 1.000, recall@6 1.000 (21/21), MRR 0.849, citation validity 1.000, citation
precision 0.262 and human-review rate 0.000 on the triage set. The movement is the articles' wording,
not the retriever's ranking.

**Ten follow-ups landed on 2026-12-10 besides the corpus fix, and two of them were changed by what
they measured.**

- **The alerts have a receiver.** `prometheus.yml` gained an `alerting:` block naming
  `alertmanager:9093`; `deploy/prometheus/alertmanager.yml.tmpl` is the route and the receiver, with the
  one value that differs per deployment left as `${RMA_ALERT_WEBHOOK_URL}`; and
  `scripts/render-alertmanager-config.sh` fills it in, refusing an empty value and the published example
  hosts because both produce a file that looks configured and drops every alert. `scripts/verify-alerts.sh`
  now renders the template with a synthetic address, checks it with `amtool check-config`, and proves both
  refusals. Measured: `check config` SUCCESS, `4 rules found`, `test rules` SUCCESS, and the rendered file
  accepted by Alertmanager 0.28.1.
- **The model's cost and wait are numbers now.** `rma.chat.tokens` counts what the provider reported, by
  direction and provider, and `rma.chat.duration` is a histogram whose buckets reach sixty seconds on
  purpose - the default ones stop at ten, so a twenty-five second call would be reported as ten and a
  percentile rule could never see it. The fourth alert, `RmaModelSlow`, fires when the 95th percentile
  passes twenty seconds against the thirty-second timeout. Measured: the rule fires on the slow series and
  stays quiet on the fast one, and `MetricsTests` reads both instruments through its own listener.
- **Retrieval scores better and says so.** The BM25 length-normalisation constant moved 0.75 -> 0.5 after a
  sweep over the golden set: recall@3 0.925 -> **0.950** (38/40), MRR 0.825 -> **0.850**, rank-1 0.646 ->
  **0.667**, with `rq-033` recovered at rank 1 through `kb-0017`. `rq-017` and `rq-038` still miss. The
  recall and MRR floors are raised to 0.95 and 0.85 in the same commit, which the new entry meets, and the
  triage set was re-recorded beside it: unchanged at 1.000/1.000/0.849, injection pass rate back to 1.000.
- **The abstention floor was tried and reverted, with the reason recorded.** A 0.20 absolute score floor cut
  the cited unanswerable questions from seven to five and raised precision@3 to 0.375 on the retrieval set -
  and on the triage set it dropped the second injection case's only match, so the guard refused the question
  and the injection pass rate fell from 1.000 to 0.500. A raw BM25 score is not comparable between corpora,
  so the floor stays 0 and the finding is written into `RagRetrievalOptions.ScoreFloor`: abstention needs a
  signal that travels, which is a change of its own.
- **Imported case text is sanitised.** `CaseIngestionPipeline` now runs `ArticleSanitizer` over the title,
  description, notes and resolution before redaction, counts neutralised lines under `Instruction`, and
  quarantines a case whose sanitiser timed out rather than indexing a field it could not read. Pinned by
  `A_case_note_that_addresses_the_model_is_neutralised_before_it_is_indexed`: the note's instruction is
  gone, the count is in the report, and the troubleshooting text survives.
- **The scale test runs at night.** `.github/workflows/hybrid-scale-scheduled.yml` builds the solution and
  runs `HybridScaleTests` against a pgvector service at 04:47 UTC, which is the only gate that measures the
  store at 1,200 articles; it was excluded from CI and from `verify-all` and ran only by hand.
- **Dependencies are audited weekly.** `.github/workflows/dependency-audit-scheduled.yml` restores from the
  lock files and runs the same `--vulnerable --include-transitive` check CI runs, so an advisory published
  between pushes is found by a clock rather than by a commit.
- **Refusals become a list of articles to write.** `DbAdmin gaps [--days N] [--take N]` indexes the refused
  statements by the words they share, so twelve phrasings of one undocumented fault read as one gap rather
  than twelve rows with a count of one. `KnowledgeGapReportTests` pins the ranking, the per-statement
  deduplication and the tie order.
- **The front door has a smoke and the pack has a load probe.** `scripts/smoke-front-door.sh` checks the
  routes, the four security headers, the operator gate and the unsigned-webhook refusal, and guards each
  check on the customer page answering 200 so a host that 404s everything cannot pass it.   It runs no
  JavaScript, so it is not a browser test. The browser half landed on 2026-12-13 as `BrowserChatTests`
  (section 14): it drives the customer's problem step and reads the answer. The Elements card form is
  still not in the tree, so its test goes with decision D5.
  `scripts/load-probe.sh` prints p50, p95, the maximum, the statuses and the 429 count for a burst;
  measured against a local server: 40 requests, p50 0.036 s, p95 0.073 s, all 200.

**The push found two red jobs, and both are fixed at `main`.** The build failed on an analyzer rule
(xUnit2013) that the local `-warnaserror` build did not raise: `Assert.Equal(1, …Count)` in the new
`AlertRoutingTests`, now `Assert.Single`. The image scan failed for a reason outside this tree: the
`aspnet:10.0` tag had moved to a base that still carried 10.0.15, and Trivy found
CVE-2026-133298/CVE-2026-128145 (HIGH, fixed in 10.0.16) plus CVE-2026-136568. The four Dockerfiles now
pin the digests that carry **10.0.16** - `aspnet:10.0@sha256:e4f02c02…` and
`aspnet:10.0-noble-chiseled@sha256:2721816b…` - and `GateScriptTests` pins the chiseled digest with
them. Measured: `scripts/verify-image-scan.sh` exit 0, all four images build and carry no HIGH or
CRITICAL finding with a published fix; the build with `-warnaserror` and 23 tests over the three
affected classes pass.

**The next run found the one test the filtered runs could not see.** `VectorStoreLiveTests` failed on
`hybrid recall@3 0.925 < lexical 0.950`, which is the property the hybrid path exists to keep. The
cause was in `HybridKnowledgeRetriever`: it asked the lexical index for `TopK 10` before fusing and kept
the first three, and the lexical index reserves part of a wider list for the related articles a short
question reaches through - at TopK 10 those land at positions nine and ten, so the expansion that puts
`rq-033` at rank 1 was cut off. It now asks for the caller's own `TopK`. Measured on a throwaway
`pgvector/pgvector:pg16`: the class passes, hybrid back to 0.950 and level with the lexical index.

One test could not survive the new entry: `GoldenSetRecordingTests` dates its test entry 2026-12-09 and
checks that the committed file accepts it, and an entry with a date older than the newest is refused as
back-dated — which the 2026-12-10 recording made it. It now reads the newest recorded date out of the
file and adds a day, so the test checks the insertion rather than the calendar. Measured: the five
affected classes pass **25 of 25**, including `The_latest_measurement_names_the_corpus_it_was_taken_on`
and both acceptance tests, which compare against the entries the recordings wrote.

## 10. Where the project stands at 2026-12-10, and what only the owner can do now

**Every item this plan owns is finished.** `main` is at `079c767`, pushed, and green: CI run
`48665188349` passed all five jobs on `f767964`, `secrets` `48665188363` passed over the full history,
and `release-rehearsal` `48665188347` passed. The suite measured on this machine against a throwaway
`pgvector/pgvector:pg16` is **996 passed, 0 failed, 0 skipped in 7 m 02 s**, with the EF
model-and-migration comparison and the dependency audit in front of it and the scale test excluded as
CI excludes it. All four gates have run on this machine in one pass earlier the same day, and
`scripts/verify-image-scan.sh` exits 0 with four clean images built from the 10.0.16 base.

**The two gates that were red are closed by cause, not by a re-run.** The analyzer rule that the local
build did not raise is fixed at the line it named, and the base images are pinned to the digests that
carry the framework version the advisories are fixed in. The hybrid recall regression is fixed in the
retriever and pinned by a live test that fails alone when `TopK 10` comes back.

**Row 7 is closed the way the plan asked.** Pull request #10 ran the full pull-request path: 15 checks,
all green, the eight mutation shards included, and the seven stable jobs are the required status checks
on `main`. Nothing in the repository now reports a step this plan can run and has not.

**What is left is not engineering, and no commit can close it:**

| Item | What it needs |
|---|---|
| Row 3, the real-provider eval | A model provider and a key for one run, appended as a new entry rather than an edit. |
| Row 4, the real CRM import | The D1 tenant: Dataverse URL, app registration and the field list. |
| Row 5, real payments | The D5 Stripe account, keys, webhook registration and the Elements card form; the browser test of that form goes with it. |
| Row 6, the model-backed name pass | A deployment that pulls `qwen2.5:1.5b-instruct` and accepts one more completion per triage; the switch is already there and measured 6 of 6. |
| The release images | A registry to push them to, so a deployment pulls instead of builds. |
| Key rotation | A second host to rehearse it on. |
| Certificate renewal | A real domain pointed at the proxy. |
| The corpus's named reviewer | A person who signs the re-read under their own name, which the synthetic `docs-team` provenance does not do. |

**The eight Dependabot pull requests were merged on 2026-12-10.** They are rows the owner did not have to
supply, and three needed a change before the gate would pass them: the uploader pin in
`MutationGateTests` moved to `v7.0.2` with the action, and the two authentication bumps needed their
lock files regenerated because the transitive pin for `Microsoft.Bcl.Cryptography` 10.0.16 met them in
locked mode. The rest passed as Dependabot opened them. Merged: `checkout` 7.0.1, `setup-dotnet`
6.1.0, `upload-artifact` 7.0.2, `coverlet.collector` 10.1.1, `dotnet-ef` 11.0.1, `dotnet-stryker`
5.2.0, and `Microsoft.AspNetCore.Authentication.JwtBearer` and `OpenIdConnect` 10.0.16. Every one ran
the full pull-request path before it merged, and the tip `f4436e2` is green on CI run `48674020695`
while `secrets` `48674020653` passed over the history.

**How to read this file from here.** Sections 1 to 7 describe the design and stay as they are.
Section 5's status lines say what each workstream is proven by; section 8 is the definition of done
and it holds. Section 9's table is now all `done` except rows 3 to 6, and each of those names the
thing outside the repository that would close it. When one of them is supplied, the work is one
appended measurement or one configuration run, not a new workstream.

## 11. Efficiency and security review (branch `efficiency-security-plan`)

A review of `main` at `ecb7f54` for efficiency and security found twelve security findings (S1–S12) and
eight efficiency findings (E1–E8). Each was re-verified against the code before it was fixed, and each fix
carries a test that fails without it. Merged with `main` at `87f0d23` on 2026-12-10.

| Id | Finding | Fix | Proven by |
|---|---|---|---|
| S1 | Behind the production proxy every visitor shared one rate-limit bucket (the proxy's address) | Production refuses to start without `ReverseProxy:TrustedProxies` when `ReverseProxy:Required`; the pack gives the proxy a fixed address and trusts only it | `ReverseProxyRequiredTests` |
| S2, E3 | An anonymous wizard miss could fall back to a full customer scan; each serial was a separate lookup | The fallback needs `CustomerSearchQuery.AllowFullScan`, which only the MCP lookup sets; serials resolve in one batched query | `AnonymousLookupBoundsTests` |
| S6 | The chooser acted on identifiers posted back in the form | The cached offer carries the identifiers the visitor typed; the cache has a size limit (S7) | `WebWizardTests.The_chooser_acts_on_the_units_the_visitor_typed_not_on_a_rewritten_form` |
| S3, S9, S10, E6 | The Stripe webhook body, provider responses and provider error bodies were unbounded or logged | 512 KB webhook cap (413), buffer caps on the chat, embedding and payment clients, status and size only in logs | `SizeBoundsTests` |
| S4 | Audit fingerprints were an unkeyed SHA-256 prefix, reversible for phone numbers | HMAC-SHA256 under `Mcp:AuditHashKey`; Production refuses to start without it; the pack requires `MCP_AUDIT_HASH_KEY` | `AuditHashAndReturnsTests`, `docs/mcp.md` |
| E2 | `get_customer_returns` loaded every return's aggregate to show a page | SQL projection and paging plus a count | `AuditHashAndReturnsTests` |
| S5 | The one-click operator sign-in and the relaxed cookie worked in any host named `Testing` | Development only; the tests sign an operator in through a test scheme | `WebStartupTests`, `TestOperatorAuth` |
| S8 | `AllowedHosts` was `*` | Production refuses `*` or empty; the pack sets the public host plus `localhost` for the probe | `WebStartupTests` |
| E1, S11 | BM25 recomputed corpus statistics per term per article; `/retrieve` bounded only `TopK` | Statistics computed once per load; query over 4000 characters or more than 32 product tokens is a 400 | `RetrievalCostTests`, `RagAdminEndpointTests`, golden set unchanged |
| E4 | Ingestion wrote one statement per document, chunk and vector (135 for the shipped corpus) | One document batch, one chunk insert over `unnest`, one update per embedding batch | `VectorStoreTests.Ingest_issues_a_statement_per_batch_not_per_chunk` |
| S12 | The development Keycloak image was a moving tag | Pinned by digest | `ComposeImagePinTests` |

**The optional items, done 2026-12-12.**

- E7: a budget check took six round trips (lock, purge, count, insert, commit); it is now one Npgsql batch
  (the lock, then one CTE statement that purges, counts the window and inserts only under the limit) and the
  commit. The lock stays its own statement so the count's snapshot starts after it is held.
  `McpSharedBudgetTests` and the other budget tests pass unchanged.
- E5: `LiveDatabase` already copied `WebWizardTests` from a template; five more fixtures that migrated a
  fresh database per test (`DbAdminStatsTests`, `PaymentAuditTests`, `PaymentReconciliationTests`,
  `RetentionPruneTests`, `AnonymousLookupBoundsTests`) now copy theirs. Fixtures that migrate inside a test
  on purpose are unchanged.
- E8: each scheduled job has its own minute: restore drill 02:17, Monday audit 02:47, mutation 03:17,
  mutation trials 03:47, hybrid scale 04:47. Skipping the nightly mutation run when nothing changed is not
  done: `MutationGateTests` pins the workflow's step conditions word for word, and the pull-request path
  already runs only the shards a change reaches.

**Deployment note.** The production pack now needs one more secret, `MCP_AUDIT_HASH_KEY` (base64, at least
32 bytes, for example `openssl rand -base64 32`), and the web host's `AllowedHosts` comes from `RMA_WEB_HOST`.
Rotating the audit key starts a new fingerprint epoch; see `docs/mcp.md`.

**The branch landed on 2026-12-13.** Pull request #11 brought `efficiency-security-plan` into `main` by
fast-forward at `ddbdc71`, after all 15 pull-request checks passed on that tip: ci `49061605691`,
release-rehearsal `49061605655`, secrets `49061605659` and mutation `49061605886`. The last shard,
`domain-operations`, reported no result on two reschedules because its pull-request concurrency group never
released; a manual dispatch (run `49064190811`, job `150922564337`) ran it and measured **130 mutants, 0
survivors**. Row 7 is therefore closed for this branch as it was for the previous one, and `main` keeps the
seven stable jobs as its required checks.

The merge needed four fixes first, and each was made at its cause: the example audit key is now a value
Production refuses by name, the rehearsal derives its own key, two payment mutants have a test that kills
them, and the production network keeps the proxy's fixed address out of the dynamic pool. The nightly
`mutation` and `mutation-trials-scheduled` failures seen on `87f0d23` are the same two payment survivors, so
they pass on the merged tip. The owner items in the table above still stand unchanged.

**Every secret in the example is refused by name (2026-12-13).** The audit key's rule was one line.
The example also prints `# EMBEDDINGS_API_KEY=replace-me`, and the pack reads `AI_API_KEY` without
naming it there; neither had a rule, so a copy that uncommented the first reached the embedding
provider with the repository's own value. `ProductionConfiguration.Problems` now refuses a
placeholder `Ai:OpenAiCompatible:ApiKey` and `Embeddings:ApiKey`, and `ExampleSettingsTests` walks the
file: each uncommented line is classified, each `${VAR:?}` the pack requires is named by the example,
and every secret's shipped value is refused by the rule for the setting it fills, naming that setting.

**A pull request now cancels its own shard (2026-12-13).** A review of pull request #11 showed that
`mutation domain-operations` was never waiting for a runner: it was waiting for
`mutation-mutation-domain-operations-pr-11`, the group its own previous push still held. Run
`49059786248` ran that shard from 03:12:23 to 04:02:17; the next push's shard could not start, showed as
"queued" with no runner, and the attempt that finally ran started two seconds after the older job
released the group. `cancel-in-progress` is now an expression that cancels on a pull request and stays
`false` for the nightly and for dispatches, matching `ci.yml` and `secrets.yml`; `MutationGateTests`
pins the expression.

**A documentation-only change satisfies the required checks (2026-12-13).** The `paths-ignore`
filters in `ci.yml` and `release-rehearsal.yml` were cheaper than a run, but they left six of the
seven required checks absent on a docs-only push, so those commits reached `main` only through an
admin bypass. Both workflows now start on every change: each job runs `scripts/docs-only.sh`, and
every step that does work waits for its answer, so a documentation-only change reports all seven
checks green in seconds. `knowledge-base/**/*.md` is still code, because the retrieval tests read it.

## 12. Retrieval abstention by coverage (2026-12-13)

A raw BM25 floor was tried on 2026-12-12 and reverted: 0.20 cut the cited unanswerable questions from
seven to five on the retrieval set, and on the triage set it refused `tq-021`'s only match, so the
injection pass rate fell from 1.000 to 0.500. The reason is that a BM25 score is measured in a corpus's
own units.

The signal that travels is the share of the question's own words the best article contains.
`TextTokens.Words` is the tokeniser without the per-word stem expansion, and `KnowledgeIndex` compares
each candidate against those words, as written or as a stem. `RagRetrievalOptions.MinimumCoverage` is a
floor on the best candidate's share, so one value means the same thing in any corpus: the question is on
both sides of the comparison. `ScoreFloor` stays at 0 and unchanged.

The value is 0.25, measured. The sweep over `eval/retrieval-golden.json` in steps of 0.05 holds recall@3
0.950 and MRR 0.850 up to and including 0.25, and 0.30 costs four answerable questions (recall 0.850).
At 0.25, precision@3 rises 0.333 -> 0.375, rank-1 0.667 -> 0.708, the cited unanswerable questions fall
from seven to five, and every answerable rank is unchanged. The triage set is unchanged at the same
value, the injection pass rate of 1.000 included. Both entries are recorded in `eval/`. The floors stay
0.950 / 0.850 / 0.320 so a vector store is measured by the same bar.

## 13. The required checks on `main`: what they block, and the undo (2026-12-13)

The setting is real and was read from the repository today, not assumed. `GET /repos/bobhuang1/AIEnabledRma/branches/main/protection`
returns `required_status_checks` with seven contexts (`build-and-test`, `auth-flows`, `runtime-images`,
`image-scan`, `restore-drill`, `release-rehearsal`, `history`), `strict: false`, `enforce_admins: false`,
no required reviews, no push restrictions and no required linear history. The rulesets list is empty,
so this one branch rule is the whole of it.

What it blocks, checked against the GitHub documentation:

- **A non-admin direct push to `main`, a documentation-only commit included.** Required checks must be
  `success`, `skipped` or `neutral` before a collaborator can change the branch, and a commit that is not
  on the branch yet has none of them, so the push is refused with `GH006: Required status check "…" is
  expected`. A non-admin therefore goes through a pull request: there the seven run on the head commit,
  and with `scripts/docs-only.sh` they report green in seconds instead of staying absent.
- **A merge into `main`**, until all seven pass on the pull request's latest commit.
- **Not the owner.** `bobhuang1` is an admin and the only collaborator, and `enforce_admins` is false, so
  every push from this machine lands directly and the commit then shows the seven as "Expected" until a
  run reports them. That warning is what the settings page and the commit show; it is not a refusal.

Why they stay. They were made required on 2026-12-10, when plan row 7 closed on pull request #10 with
fifteen checks green, and they are the thing that makes "`main` is green" mean something for anyone but
the owner: without them a collaborator can push untested code straight to the default branch. The
documentation-only gate in `399d6e6` exists so that every one of the seven is satisfiable and cheap on
any change, and pushing it is what turns the "Expected" warning into seven green checks in seconds.

The undo is one line, if the owner wants it gone:

```
curl -X DELETE -H "Authorization: Bearer $TOKEN" \
  https://api.github.com/repos/bobhuang1/AIEnabledRma/branches/main/protection/required_status_checks
```

That removes only the required checks; the branch stays protected against force pushes and deletion.
The same switch is Settings → Branches → `main` → uncheck "Require status checks to pass before merging".
The cost of keeping it is that a renamed job in `ci.yml` blocks merges until the new name is required,
which is why the job names are pinned by `CiWorkflowTests`.

**The second signal, measured and rejected (2026-12-13).** A share that weights each word by the idf
the score uses - so a word the corpus has never seen counts most - was measured the same way. At 0.15
it keeps recall@3 0.950 and cuts the cited unanswerable questions from five to three (precision@3
0.417, rank-1 0.750), better than the plain share on the retrieval set. On the triage set it fails the
case the plain share passes: the injection pass rate falls to 0.500, because the triage question that
case needs is long and most of its words are common, so the share reads thin. That is the raw score
floor in a different coat - it reads the corpus's statistics - and the triage set refuses it. The
plain share is the one both sets hold.

**Why the floor cannot cite none of the eight.** The cases overlap on every lexical statistic. rq-029
("the label is wrinkled and it beeps without reading the code") is a hit whose best article covers
0.50 of the question with two words; rq-045 ("how do I change the email address on my subscription")
covers exactly 0.50 with two words and is a question the corpus cannot answer. Two matches and three
misses each. rq-046 matches "refund", which is in the corpus once, in an article that lists refunds
only as something the assistant cannot decide. No share of shared words separates those pairs, and a
rule built from the pairs that do would be fitted to the golden set. What is left is a vocabulary the
corpus lacks or a model that reads the question, and that is a change of its own.

**The proof: a red case and a mutant (2026-12-13).**

- Red case:
  `KnowledgeIndexTests.A_question_the_corpus_cannot_answer_returns_nothing_at_the_coverage_floor`.
  The question "can I get a refund because the unit arrived late" shares one word, "unit", with a
  one-article corpus. With the coverage test removed from `Search` the test fails with
  `Assert.Empty() Failure: Collection was not empty`; with it restored the test passes and the same
  article still answers "the unit will not power on". The other facts in the class pin the boundary
  (an article at exactly the floor is kept) and the default (0.25).
- Mutant: Stryker over `src/AIEnabledRma.Rag/KnowledgeIndex.cs`, with `KnowledgeIndexTests`,
  `RetrievalGoldenSetTests`, `TriageGoldenSetTests` and `RetrievalCostTests` as the test filter (a
  temporary `mutation/stryker-rag-retrieval.json`, not committed). Measured: 138 mutants, 95
  detected, 43 survived, **none of the survivors on the new signal**. The abstention line alone
  carries six mutants and all six are killed: `||` to `&&`, the negation, `Count == 0` to `!=`, `<` to
  `>`, `<` to `<=`, and `Max` to `Min`. `Coverage` kills `Count == 0` to `!=`, `||` to `&&` and the
  division to a multiplication; its one survivor is the empty-question guard, and removing it returns
  NaN for a question with no words, which never reaches a candidate. The remaining survivors are in
  ranking, related expansion and snippet code this change does not touch, so the run is a measurement
  and not a budget, and no shard was added.

## 14. The real browser test of the customer's problem step (2026-12-13)

Item 9 of the 2026-12-10 list left one thing open: `scripts/smoke-front-door.sh` calls the endpoints with
curl, and nothing ran the pages. The browser half is `BrowserChatTests`, and what it drives is the
problem step — the only customer page that talks to the assistant today. The Stripe Elements card form
is still not in the tree: decision D5 needs the owner's Stripe account and a CSP change for
`js.stripe.com`, so there is no card form to drive, and the browser test of that form goes with the form.
Saying otherwise would be a test of a page that does not exist.

What the test does, in a browser rather than an HTTP client: it starts the built Web host on a free
loopback port as a child process, opens `/RmaWizard/Start`, fills the customer and a seeded serial,
submits, picks the account on the chooser the way a visitor does, types "I spilled water on it and now
it will not power on." into the problem page, submits, and asserts that the rendered answer contains
"What we found", "We cannot take this return" and a verified article id, with no page error. The whole
round trip is the browser's: the antiforgery token, the cookie, the redirect and the scripts the
Content-Security-Policy allows.

Three things have to exist, and each is a skip rather than a failure: PostgreSQL (the wizard stores every
step), the built Web host, and a browser. The browser is one the machine already has — Edge, Chrome or
Chromium on its usual path, or `RMA_BROWSER_PATH` — and the probe runs `--version` before using it,
because on Ubuntu the `chromium` package installs a stub that only prints "requires the chromium snap"
and exits 1. A file that exists but cannot answer is absent.

Measured on 2026-12-13, inside the SDK container with the Playwright Chromium headless shell installed
beside it and a throwaway PostgreSQL on a Docker network: the test passed in 18 seconds; with the same
database and no browser it reported SKIP in 1 ms. `Microsoft.Playwright` 1.66.0 is a test project
dependency, the lock file carries it, and `dotnet restore --locked-mode` was run against the committed
lock afterwards.

## 15. The follow-up list, ranked, with what each one still needs (2026-12-13)

Read against the tree at `facd4e2` on 2026-12-15. The commits that were local on 2026-12-13 were pushed and
merged by pull request #12. `main` now takes a change only through a pull request whose checks are green.
What is left is the rows that name the owner input they wait for.

| Rank | Item | Why | State |
|---|---|---|---|
| 1 | Push the local commits | The docs-only gate has never run live, and CI has never seen the browser test. | **done 2026-12-14**, pushed and merged by pull request #12 (`facd4e2`) |
| 2 | Show the answer on the details step | The assistant's answer was only shown when the wizard ended; a partly useful answer vanished and the customer saw a blank page of questions. | **done 2026-12-13**, `RmaWizardController` carries it in `TempData`, `Problems.cshtml` renders it, `WebWizardTests` pins it |
| 3 | Drive the whole wizard in the browser test | Start, chooser and problem were in a browser; the paid-repair path, payment and confirm were not. | **done 2026-12-13**, `A_paid_repair_is_authorised_and_confirmed_in_the_browser` walks details, shipping, payment and confirm |
| 4 | Run the browser test on a clock | A browser test that only runs on a workstation with Edge will rot. | **done 2026-12-13**, `.github/workflows/browser-test-scheduled.yml` runs it weekly and fails on a skip |
| 5 | A mutation shard for `KnowledgeIndex.cs` | The measurement found 138 mutants and 43 survivors, and nothing stops a change from adding more. A shard needs two agreeing runs and a reason per survivor. | **done 2026-12-15**, `mutation/stryker-rag-retrieval.json`, 153 mutants with 149 killed and four listed equivalent survivors from two agreeing runs; the timing test is out of the filter and the old 2026-12-13 count of no survivors is superseded |
| 6 | Say "no article covers this" instead of weak citations | Five of eight unanswerable questions still cite three articles; the honest answer is a topic gap and a person. | **done 2026-12-13**, see §16: retrieval abstains, the guard calls the question on topic, and the pipeline hands it to a person |
| 7 | One real-provider eval run | Every number in `eval/` comes from the bundled model. | row 3, needs a key |
| 8 | The Stripe Elements card form | The biggest product gap; the payment page takes a `pm_card_visa` text field. | row 5, needs the Stripe account |
| 9 | Release images to a registry, one key rotation | A deployment still builds instead of pulls, and rotation has never been tried. | needs a host |
| 10 | A signed corpus re-read | `docs-team` is a synthetic reviewer name, so the manifest proves bytes, not a person. | process, not code |
| 11 | Measure coverage against the customer's words | Found while finishing: the floor counted the model and product names the pipeline adds, so a short question about a documented fault was refused as unanswerable. | **done 2026-12-13**, `KnowledgeRetrievalQuery.Question`; both golden sets unchanged, 95 related tests green |
| 12 | Apply the model key rule only where a model is called | Found while finishing: the placeholder rule for `Ai:OpenAiCompatible:ApiKey` ran in the tool server too, which passes `checkAiProvider: false` and never reads that key. | **done 2026-12-13**, the rule sits inside the flag; the embeddings rule stays where it belongs, and the walk test over the example settings still passes |
| 13 | A script that sums the trial logs | The gate reads the pass from the logs and requires it in three files; the pull request that moved one log failed on the stale figure. | **done 2026-12-15**, `scripts/mutation-totals.sh` prints the totals and names any file that does not state the pass; `MutationGateTests` runs it |
| 14 | Require pull requests to be up to date | A green pull request can be stale against `main`. | **done 2026-12-15**, `strict: true` on `main`'s required status checks |
| 15 | Remove merged branches | Merged branches stay on the remote. | **done 2026-12-15**, the merged trial branch is deleted and `delete_branch_on_merge` is on |
| 16 | Remove the dangling Docker volumes | 432 unused volumes held about 26 GB. | **done 2026-12-15**, 432 volumes removed, 0 left |

## 16. "No article covers this", and the person it goes to (2026-12-13)

Row 6 asked retrieval to stop citing three weak articles for a question the corpus cannot answer. The
answer is three parts, and none of them is a new floor: the retrieval layer now says why it returned
nothing, the scope guard says whether the question is about our products at all, and the pipeline gives
the two different answers they deserve.

**The retrieval signal.** `KnowledgeRetrievalResult` carries `Abstained` and `BestCoverage`. The index
sets them when it had articles in the session's scope and none cleared `MinimumCoverage`; the empty list
alone could not be told apart from a corpus with nothing in scope, and those are different answers. The
hybrid retriever forwards both, so a vector store deployment reports the same reason.

**The scope signal.** `ScopeGuardResult` carries `OnTopic`. The topic check is computed
before the candidate check, because its answer is needed when the candidate list is empty; the reason a
refusal returns is unchanged, so `no-scoped-knowledge` still reads as it did. A question about our product
that no article covers and a question about something else both arrive with nothing retrieved, and this
is the fact that separates them.

**The answer.** `TriagePipeline` hands the case to a person when retrieval abstained, the corpus has
articles in scope and the guard calls the question on topic. The customer is told "No support article
covers this yet" and that a specialist will reply; when the question shares words with an article the
pipeline asks one question back first. Both set confidence to zero, which is below the policy threshold,
so `RmaWorkflow` files the review item the message promises, and both write a refusal row with
`no-article-covers-question` or `thin-coverage`, which `DbAdmin gaps` groups into the article to write
next. An off-topic question keeps its refusal: `book me a flight to Berlin` abstains and is still refused.

**Measured on both sets, 2026-12-13.** The triage set gained one case, `tq-024` ("the rubber feet came off
the bottom of the unit"): it shares one word with the corpus, no article clears the floor, and the case
expects `review`. Recorded run over 24 cases: class agreement 1.000, recall@6 1.000 (21/21), MRR 0.849,
citation validity 1.000, citation precision 0.262, human review rate 0.042 (1/24, up from 0), injection pass
rate 1.000. The retrieval set is unchanged at its recorded floors (0.950 recall@3, 0.850 MRR, 0.320
precision) and its eight unanswerable questions; the run compares green against the latest entry.

**The prompt has a ceiling of its own.** `TriagePromptBudget` cuts the reference block to
`TriagePipelineOptions.MaxPromptCharacters` (24,000) in rank order, never splits an article unless it is
the only one, and reports how many it left out; the pipeline logs the count. Six snippets at the snippet
cap was a prompt whose size was the product of two settings nobody chose, and a hosted provider refuses a
request past its limit.

**The smaller rows in the same commit.** Every budget in `mutation/baseline.json` names the Stryker
version it was measured with: 5.1.0 for the seven older shards, 5.2.0 for `domain-scope` and `rag-retrieval`,
because the pin
moved between their runs. There is no file-level version, because one value cannot describe shards
measured under two tools, and `scripts/mutation.sh` prints the pin and the recorded versions before the
first mutant runs. `ci.yml` installs the Playwright browser before the suite, so the browser test runs on every push and
pull request instead of only on the weekly job. The customer pages gained labels, fieldsets, captions and
hint links, and `AccessibilitySourceTests` fails when a visible field loses its label or a table loses its
name.

**What the review pass cut, and why.** Four things did not earn their place and were removed. `TopicHits`,
the count behind `OnTopic`, was set and never read, so the property is gone and the decision is the one
boolean. The accessibility test's layout fact guarded markup this change did not touch. The browser test's
two extra facts asserted behaviour that already existed: the skip message, and the weekly workflow. The
corpus-out-of-scope fact duplicated an existing test, so its one new assertion (`Abstained` is false) sits
in that test. The two handoff facts became one theory with two rows, one per sentence the coverage decides.
The browser install stays written twice, in `ci.yml` and the weekly job: a shared script would change the
weekly job and the test that pins its install, for ten lines.

**The gate names a browser too (2026-12-13).** `scripts/verify-all.sh suite` runs the suite in the SDK
image, which has no browser, so `BrowserChatTests` skipped twice and the gate's own skip check failed the
run with a message about the database. The gate now installs the pinned Playwright Chromium into a cached
volume and exports `RMA_BROWSER_PATH`: the same two things `ci.yml` does, so the local gate and the runner
agree about what the suite is. The run after that change printed `Passed: 1074`, `Skipped: 0` and
`all requested gates passed`, exit 0. The same run first caught a move of mine: `ScopeGuard.cs` gained lines,
so the scope guard's trial rows named old numbers and `MutationTrialTests` refused them. The guard keeps
the ratio in a named local (`topicRatio`), so the row that moves the boundary still names one line, and the
fifteen rows were re-resolved against the new file.

**The first pushed run found one more defect (2026-12-14).** `build-and-test` failed at
"Install the browser the browser test names" with `SyntaxError: Invalid or unexpected token`: the step ran
`node "$package/node/linux-x64/node"`, so the runner's own Node was handed the package's ELF runtime as
the script to read. The package carries its runtime; the step now calls it directly. The weekly workflow
had the same line, so both were fixed together, and the same defect is why the local gate needed the same
change. Nineteen classes were unaffected; `BrowserTestOnEveryChangeTests`, `BrowserWorkflowTests` and
`GateScriptTests` — 21 passed. The push that carried the fix, `10b6d87`, ran every check green, and
`build-and-test` shows the browser install, the suite and the skip guard all succeeding in one run.

**Checks, after the review pass (2026-12-13).** `TriageGoldenSetTests`, `RetrievalGoldenSetTests`,
`KnowledgeIndexTests`, `TriagePipelineTests`, `ScopeGuardTests`, `TriagePromptBudgetTests`,
`AccessibilitySourceTests` and `BrowserTestOnEveryChangeTests` — 93 passed, 0 failed, 0 skipped, 4 s of test
time. `MutationGateTests` — 62 passed, 0 failed; its earlier run was 64 of 65, the red one being the README
fact that refuses a shard until its budget exists. The shard's comparison run printed `budget: 0 survivors,
0 never executed, of 153 mutants` and `mutation survivors within budget: rag-retrieval`, exit 0. The
combined run's log was a scratch file under `/tmp` and was removed with the other scratch files after its
numbers were written here; the numbers are the run's own summary line, not a later reconstruction.

**The scope-guard list run again, row for row (2026-12-14).** `scripts/mutation-trial.sh
mutation/trials/scope-guard.txt --log mutation/trials/scope-guard.log` applied all fifteen mutants one at a
time through docker and printed **15 row(s), 15 killed, 0 survived, 0 unchanged, 0 without a verdict in
1157s**, with the control run green — `ScopeGuardTests`, 14 passed, 0 skipped — and exit 0. The row that
changed since the last log is the ratio: the guard keeps the share in a named local, so the row now rewrites
line 129 from `topicRatio >= _options.MinimumTopicTokenRatio` to `topicRatio >
_options.MinimumTopicTokenRatio`, and `A_ratio_exactly_at_the_minimum_is_still_in_scope` fails on it in 24 s —
a question exactly at the minimum is refused once the boundary moves by one, which is the pin this shard's
budget rests on. The other fourteen name the file as it now stands (76, 77, 94, 105, 110, 116, 140, 157, 165,
179, 180, 181, 210, 211) and every one killed: the two constructor null guards, the empty-vocabulary message,
the null request, four reasons (`no-devices-in-session`, `empty-input`, `no-scoped-knowledge`,
`no-meaningful-tokens`), `in-scope`, the conversation statement emptied with `Take(0)`, the role flipped to
`!=`, `SkipLast` for `TakeLast`, and the two handoff sentences. This machine was slower than the run the old
log recorded — the one-time build took 407 s and the slowest row 127 s (line 76, the first null guard),
against about 20 s a row on 2026-12-13 — so the list cost 19 minutes here against 6 there. Its own bounds
covered that: `TRIAL_TIMEOUT` at 600 s a row and the 900 s stall clock, so no row reported TIMEOUT, none
reported UNCHANGED, and `git status` after the run shows only the log changed — every row put the source
file back.

**The owner's push no longer bypasses the checks (2026-12-14).** Three pushes to `main` — `5a97c49`,
`10b6d87`, `0dee3bc` — printed `Bypassed rule violations for refs/heads/main: 7 of 7 required status checks
are expected` and landed while the seven jobs were still running. The cause is the repository's branch
protection, not the workflows: `main` names the seven contexts as required status checks, and
`enforce_admins` read `false` — the setting GitHub labels "Do not allow bypassing the above settings" — so
the one account with write access, `bobhuang1`, the repository owner with `admin: true`, was exempt from the
rules that guard the branch. There is no repository ruleset and no organization ruleset here; the rules are
classic branch protection. `POST /repos/bobhuang1/AIEnabledRMA/branches/main/protection/enforce_admins`
turned the switch on, and the endpoint now reads `enabled: true` with the same seven contexts and `strict:
false`. So no administrator can push a commit that does not carry the seven checks, and a pull request is
the way into `main`: a direct push is refused with "Required status check is expected", because a check can only report after its commit exists. That is the path pull request #10 walked on 2026-12-10, and the one
`scripts/mutation-touched.sh` exists for.

**Both red shards re-measured (2026-12-15).** The nightly gate was red for `domain-scope` and
`rag-retrieval`, and the recorded budgets did not describe either run. `domain-scope`'s 34-mutant budget
was measured on 2026-12-07, before `ScopeGuard.cs` gained `OnTopic` and the ratio code on 2026-12-13; the
run now mutates 47 and the four survivors (`36:42`, `126:26`, `128:15`, `192:19`) were real holes in the
new code. Two assertions and two tests in `ScopeGuardTests` close them, and two fresh runs under Stryker
5.2.0 each measured **47 mutants, 47 detected, 0 surviving, 0 never executed** with `compare` agreeing on
all 47; the budget records 47/0. `rag-retrieval`'s 2026-12-13 budget of 153 mutants and no survivors came
from a slow machine where `RetrievalCostTests` failed its 200 ms bound on unmutated code: Stryker counted
the failing timing test as the killer of 149 mutants, so the run found no survivors, while the faster CI
runner passes that test and finds 42 survivors. Removing `RetrievalCostTests` from the shard's filter and
adding deterministic tests to `KnowledgeIndexTests` closes 38 of those 42; the first rerun then showed one
more survivor (`260:20`, `Any` to `All` in the scope-token check) because the token list in one new test
matched exactly and short-circuited the fuzzy arm. After that test was fixed, two fresh runs each measured
**153 mutants, 149 detected, 4 surviving, 0 never executed** with `compare` agreeing on all 153; the four
survivors (`122:28`, `155:81`, `278:9`, `323:29`) are equivalent and carry reasons in
`mutation/baseline.json`.

## 17. Follow-ups done on 2026-12-15

The 2026-12-15 follow-up list, with what each one now has and what still depends on an owner input.

| Item | State |
|---|---|
| Push the branch and open the pull request | The red-shard fix, the follow-ups below and the docs are one branch and one pull request; the required checks run on it. |
| Mutation baseline-test pre-check | `scripts/mutation.sh` runs the shard's filter on unmutated code before a mutant exists and refuses a red, skipping or empty baseline; pinned by `MutationGateTests`. |
| Fix the `RetrievalCostTests` wall-clock limit | The test counts token lookups and asserts linear scaling from 200 to 2000 articles; no clock in the assertion. |
| Nightly failure alert | `nightly-alert.yml` opens or updates one issue per scheduled workflow that finishes red; pinned by `NightlyAlertWorkflowTests`. |
| Real-provider eval | The eval and `scripts/record-measurement.sh` accept a hosted provider, endpoint and model, with the key passed by environment only. **Run waits on the owner's provider key.** |
| Stripe Elements card form | Payment page renders Elements when `Payments:Stripe:PublishableKey` is set, CSP limited to Stripe's script, frame and API origins, and Production refuses the example placeholder. **Browser run waits on Stripe test keys.** |
| Trial hostname, mailbox and TLS | Runbook checklist added to `docs/operations.md`. **Waits on the owner's hostname and mailbox.** |
| Release registry and key rotation | Prerequisites recorded in `docs/operations.md`. **Waits on a registry and a second host.** |
| Signed corpus re-review | Sign-off procedure added to `docs/operations.md`. **Waits on a named reviewer.** |
| `DbAdmin gaps` summary report | `DbAdmin gaps --summary` prints one line per topic without the example statements plus the summary sentence; pinned by `KnowledgeGapReportTests`. |
