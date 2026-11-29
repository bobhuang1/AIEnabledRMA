# AIEnabledRMA — efficiency and security plan

Written 2026-11-25 from a review of `main` at `5cff41d`. This file replaces the previous plan. It is meant to be
executed by a coding agent working alone, so every workstream names its files, steps, tests and exit check.

## 0. Decision index

The engineering choices this plan rests on and where each one lives. The first rows are the previous plan's
decisions, which still hold; the rest are this plan's. Status per workstream is in section 3 and the dated log in
`progress.md`.

| Decision | Why it is not obvious | Where |
|---|---|---|
| CI runs on push to `main`, and never cancels a `main` run | A cancelled run reports nothing | `.github/workflows/ci.yml`, `CiWorkflowTests` |
| The gates run locally as well as in CI | CI's logs need authentication; the same commands answer the same question | `scripts/verify-all.sh`, `GateScriptTests` |
| A production host refuses a drifted corpus | An empty corpus answers every question as though the policy said nothing | `knowledge-base/REVIEWED.sha256`, `CorpusStartupBootTests` |
| Every image is digest-pinned and gated | A tag is whatever was published last | `src/AIEnabledRma.Rag/Dockerfile`, `scripts/verify-images.sh` |
| The SDK is pinned in `global.json` | The CLI prefers the newest SDK installed | `global.json`, `CiWorkflowTests` |
| Signing keys are refetched on an unknown key id | A re-imported realm mints new keys | `src/AIEnabledRma.Mcp/SigningKeyRefresh.cs`, `docs/mcp.md` |
| Production requires the trusted proxy (W1) | Without it every visitor shares the proxy's rate-limit bucket | `src/AIEnabledRma.Web/TrustedProxyOptions.cs`, `docker-compose.prod.yml` |
| Anonymous lookups never fall back to a full scan (W2) | The fallback is for agents that opt in, not for every wizard miss | `src/AIEnabledRma.Data/CustomerRepository.cs`, `AnonymousLookupBoundsTests` |
| The chooser acts on what the visitor typed (W2) | A posted form can be rewritten; the cached offer cannot | `src/AIEnabledRma.Web/Controllers/RmaWizardController.cs` |
| Outbound responses and the webhook body are size-bounded (W3) | A provider or a caller can otherwise make the host buffer anything | `src/AIEnabledRma.Ai/OutboundLimits.cs`, `SizeBoundsTests` |
| Audit fingerprints are keyed (W4) | An unkeyed hash of a phone number is reversible by enumeration | `src/AIEnabledRma.Mcp/AuditArgumentHasher.cs`, `docs/mcp.md` |
| The dev sign-in is Development only; Production filters the Host header (W5) | A host named Testing is not a test host | `src/AIEnabledRma.Web/Security/OperatorAuth.cs`, `WebStartupTests` |
| Corpus statistics are computed once per load (W6) | Recomputing them per term made a search quadratic in the corpus | `src/AIEnabledRma.Rag/KnowledgeIndex.cs`, `RetrievalCostTests` |
| Ingestion writes a statement per batch (W7) | Per-row writes cost a round trip per chunk | `src/AIEnabledRma.Rag/Store/PgVectorKnowledgeStore.cs`, `VectorStoreTests` |

## 1. Current state (short)

- **What it is:** an AI-assisted returns (RMA) system on .NET 10 / EF Core 10 / PostgreSQL 16 (+ pgvector).
  Hosts: `src/AIEnabledRma.Web` (anonymous return wizard + `/Operator` back office), `src/AIEnabledRma.Mcp`
  (MCP tool server with 10 read-only tools, stdio and streamable HTTP behind Keycloak), `src/AIEnabledRma.Rag` (knowledge-base host),
  `tools/DbAdmin` (migrations, seeding, ingestion, reconciliation, retention). Shared libraries: Domain, Data,
  Ai, Privacy, Rag.
- **Already strong:** AI is advisory only; customer text is redacted before any model call; MCP customer data
  is masked, audited and budgeted (budgets counted in PostgreSQL); the corpus is held to a reviewed manifest
  (`knowledge-base/REVIEWED.sha256`); Production refuses unsafe configuration; Stripe with idempotency keys
  and signed, de-duplicated webhooks; payment reconciliation and audit sweeps; encrypted off-host backups with a
  restore drill; CI with locked restore, `-warnaserror`, a no-skipped-tests rule, pinned actions and three
  gates (`scripts/verify-all.sh`).
- **Baseline measured for this plan:** `scripts/verify-all.sh suite` → restore `--locked-mode`, build
  `-warnaserror`, **645 tests passed, 0 skipped, 0 failed**; `dotnet list package --vulnerable` reports no
  vulnerable packages for any project. The full suite takes about 30 minutes on the owner's workstation.

## 2. Findings

Severity is for a deployment that faces real customers. `S` = security, `E` = efficiency. Line numbers are
for `5cff41d`; re-check them before editing.

| Id | Sev | Finding | Evidence | Risk | Fix |
|---|---|---|---|---|---|
| S1 | **High** | **Rate limiting collapses to one bucket behind the production proxy.** The wizard limiter partitions on `Connection.RemoteIpAddress`. The production pack puts the web host behind Caddy but never sets `ReverseProxy:TrustedProxies`, so every visitor arrives from Caddy's container address. `TrustedProxyOptions` also accepts single IPs only, and a compose container's IP is not fixed. | `src/AIEnabledRma.Web/Program.cs:112-125`, `src/AIEnabledRma.Web/TrustedProxyOptions.cs:41-70`, `docker-compose.prod.yml:89-121` (web env has no `ReverseProxy__*`), `deploy/Caddyfile:9` | 30 wizard writes per minute **for all customers together**: one script locks the wizard for everyone, and real traffic above 30/min is refused. Audit rows record the proxy, not the client. | Support trusted **networks** (CIDR) as well as addresses; give the prod compose network a fixed subnet and trust it; refuse to start in Production when the host is behind a proxy (`ReverseProxy:Required=true`, set by the pack) but trusts none. |
| S2 | **High** | **An anonymous wizard POST can force a full customer scan.** `CustomerRepository.SearchAsync` falls back to loading up to `FullScanThreshold` (5000) customers **with their addresses** and fuzzy-scoring them in memory whenever the trigram prefilter finds nothing. The wizard's Start step calls it with whatever the visitor typed, and `AllowFullScanFallback` is `true` in the shipped config. | `src/AIEnabledRma.Data/CustomerRepository.cs:37-92` (fallback at 72-80), `src/AIEnabledRma.Web/appsettings.json:74-80`, `src/AIEnabledRma.Mcp/appsettings.json:32-38`, Start step in `src/AIEnabledRma.Web/Controllers/RmaWizardController.cs` | Any gibberish customer string costs a `COUNT(*)`, a 5000-row join and 5000 fuzzy scores, 30 times a minute per address (or for everyone, see S1). CPU and memory amplification on an anonymous endpoint. | Never full-scan from the wizard: give `SearchAsync` an explicit `allowFullScan` argument (default `false`) and pass `true` only from the MCP tools; set `AllowFullScanFallback=false` in the Web appsettings; add `AsSplitQuery()` to the address include. |
| S3 | Medium | **The Stripe webhook reads the whole body before its 512 KB check.** | `src/AIEnabledRma.Web/Program.cs:226-236` (`ReadToEndAsync`, then `payload.Length > 512 * 1024`) | Kestrel's default 30 MB body limit applies, so any client can make the host buffer 30 MB strings per request; the endpoint is anonymous and not rate limited. | Set `IHttpMaxRequestBodySizeFeature.MaxRequestBodySize = 512 * 1024` at the start of the handler (or `.WithMetadata(new RequestSizeLimitAttribute(512 * 1024))`), reject on `ContentLength` first, and read with a bounded buffer. |
| S4 | Medium | **MCP audit "argument hashes" are reversible for low-entropy values.** Each argument is stored as the first 16 hex characters of an **unsalted** SHA-256 of its raw JSON. | `src/AIEnabledRma.Mcp/ToolCallGuard.cs:102-106, 174-175` | A phone number (~10^10 values) or a known email list can be brute-forced from `mcp_tool_calls`, so anyone with read access to the audit table recovers what agents looked up. | HMAC-SHA256 with a secret key (`Mcp:AuditHashKey`, from the environment), same truncation so probing stays visible; refuse to start in Production without the key; document key rotation (old rows stay comparable only within a key epoch). |
| S5 | Medium | **The operator one-click dev sign-in also works in any environment named `Testing`,** and that environment also turns off the `Secure` cookie flag. | `src/AIEnabledRma.Web/Security/OperatorAuth.cs:42, 56` | A staging host started with `ASPNETCORE_ENVIRONMENT=Testing` and `OperatorAuth:DevSignIn=true` gives anyone an operator session (capture, void, resolve) over plain HTTP. | Allow `DevSignIn` and the relaxed cookie only in `Development`. Tests that need an operator use a test authentication scheme registered through `ConfigureTestServices` instead of the dev sign-in. |
| S6 | Medium | **`ChooseCustomer` trusts the posted identifier list.** Start caps identifiers at 50 and binds the offered accounts to a server-side offer, but the chooser POST re-reads `identifiers` from the form with no cap and no link to the offer. | `src/AIEnabledRma.Web/Controllers/RmaWizardController.cs:186-224`, `src/AIEnabledRma.Web/Models/WizardViewModels.cs:26-31` | Unbounded sequential device lookups per request (see E3), and a visitor can swap the device list after being shown accounts. | Store the identifier list in the offer cache entry next to the accounts and ignore the posted value (keep the hidden field only for display), or at minimum apply the same `.Distinct().Take(50)`. |
| S7 | Medium | **The chooser-offer cache has no size limit.** Every Start that matches accounts adds a 15-minute entry to an unbounded `IMemoryCache`. | `src/AIEnabledRma.Web/Program.cs:110`, `src/AIEnabledRma.Web/Controllers/RmaWizardController.cs:101-109` | Memory grows with distinct callers (worse once S1 is fixed and buckets are per real client). | `AddMemoryCache(o => o.SizeLimit = 10_000)` (configurable) and `Size = 1` on each entry; a full cache sends the visitor back to Start. |
| S8 | Low | **`AllowedHosts` is `*`.** | `src/AIEnabledRma.Web/appsettings.json:9` | Host-header values flow into absolute URLs (OIDC `redirect_uri`, redirects). Keycloak's redirect allow-list limits the damage. | Set `AllowedHosts` from `RMA_WEB_HOST` in `docker-compose.prod.yml`; Production startup check refuses `*`. |
| S9 | Low | **The AI client logs up to 500 characters of a provider's error body.** Providers often echo the request. | `src/AIEnabledRma.Ai/OpenAiCompatibleChatModel.cs:94-102` | The prompt is already redacted, but it still holds the customer's fault text and the article snippets in a log line. | Log the status code and body length only (and the provider's error `type`/`code` field if it parses). |
| S10 | Low | **Outbound responses are unbounded.** The AI, embedding and Stripe clients read whatever the remote returns (`HttpClient` default buffer limit 2 GB). | `src/AIEnabledRma.Ai/OpenAiCompatibleChatModel.cs:109`, `src/AIEnabledRma.Ai/EmbeddingModels.cs`, `src/AIEnabledRma.Ai/StripePaymentGateway.cs:209-243` | A misbehaving or compromised endpoint can exhaust memory. | Set `MaxResponseContentBufferSize` per typed client (chat 1 MB, Stripe 1 MB, embeddings 32 MB) in their `AddHttpClient` registrations. |
| S11 | Low | **RAG `/retrieve` accepts an unbounded query and token list** (admin key required). | `src/AIEnabledRma.Rag/Program.cs:86-99, 150-159` | Cost amplification for a key holder, combined with E1. | Reject `Query` over 4000 characters and more than 32 `ProductTokens` with 400. |
| S12 | Low | **The dev compose's Keycloak image is a moving tag.** Every other third-party image is pinned by digest. | `docker-compose.yml` (`quay.io/keycloak/keycloak:26.0`) | Supply-chain drift in the auth gate. | Pin by digest like the rest. |
| E1 | Medium | **Lexical retrieval is quadratic in the corpus.** `KnowledgeIndex.Score` recomputes the corpus average length for **every** candidate article and recounts document frequency over **all** articles for every query token. | `src/AIEnabledRma.Rag/KnowledgeIndex.cs:168-200` (`Average` at 185, `Count(a => a.Tokens.Contains(token))` at 199) | ~O(N² + N·Q·N) per triage. Fine at 19 articles; with the configured cap of 2000 articles and a 2000-character statement it is billions of operations per anonymous triage. | Compute `averageLength` and a `token → documentFrequency` dictionary once in the constructor (the index is immutable and swapped on reload). |
| E2 | Medium | **MCP `get_customer_returns` loads the full tracked aggregate graph** (lines, devices, products, warranties, customer, address, exclusions; split query) for **all** of a customer's returns, then takes 50 in memory. | `src/AIEnabledRma.Data/RmaRepository.cs:21-27`, `src/AIEnabledRma.Mcp/Tools/CustomerLookupTools.cs:174-178` | Memory and DB time grow with a customer's history; tracked entities for a read-only tool. | New `IRmaRepository.SummariesForCustomerAsync(customerId, take)` projecting `Id, RmaNumber, Status, Kind, CreatedAtUtc, LineCount, TotalCount` with `AsNoTracking`, `OrderBy` and `Take` in SQL. |
| E3 | Medium | **Wizard device lookups are one round trip per identifier** (up to 50, each with includes). | `src/AIEnabledRma.Web/Controllers/RmaWizardController.cs:121-127, 218-224`, `src/AIEnabledRma.Data/DeviceRepository.cs:128-150` | Up to 50 sequential queries per POST. | `IDeviceRepository.LookupExactManyAsync(identifiers, today)` doing one query (serials and alternate identifiers via `= ANY`) and returning results in input order. |
| E4 | Medium | **Knowledge ingestion writes row by row.** One `INSERT` per document and per chunk, one `UPDATE` per embedded chunk. | `src/AIEnabledRma.Rag/Store/PgVectorKnowledgeStore.cs:226-260, 321` | Thousands of round trips per ingest of a real corpus or CRM backlog. | `NpgsqlBatch` for the inserts (or binary `COPY`), and one `UPDATE … FROM unnest(@ids, @vectors)` per embedding batch. |
| E5 | Medium | **The test suite rebuilds a database per test.** `LiveDatabase` creates, migrates and seeds a fresh database for each live test. | `tests/AIEnabledRma.Tests/LiveDatabase.cs`, `tests/AIEnabledRma.Tests/WebWizardTests.cs` (`InitializeAsync`) | ~30 minutes locally and the bulk of CI time; slow feedback is the main cost of this repo. | Migrate and seed one **template** database per test run (xUnit assembly fixture), then `CREATE DATABASE … TEMPLATE …` per test; keep a fresh database for the migration tests that need an empty one. |
| E6 | Low | **Stripe JSON documents are never disposed.** `GetJsonAsync`/`PostAsync` return a `JsonDocument` that callers read and drop. | `src/AIEnabledRma.Ai/StripePaymentGateway.cs:209-243` | Pooled buffers are returned only by the GC. | `using` the document at each call site, or deserialize into records. |
| E7 | Low | **Every MCP budget check is a five-statement transaction**, run for each budget kind on each call. | `src/AIEnabledRma.Mcp/PostgresCallMeter.cs` | Adds several round trips per tool call. Acceptable today. | Optional: one `INSERT … SELECT … WHERE (SELECT count(*) …) < limit RETURNING` under the advisory lock. Do only if MCP latency matters. |
| E8 | Low | **Two nightly scheduled jobs at the same minute**, one of them a 120-minute mutation run, whether or not anything changed. | `.github/workflows/mutation.yml:9-12, 29`, `.github/workflows/restore-drill-scheduled.yml:9-12` | Runner minutes; competing for the same scheduler slot. | Skip the mutation run when `src/` has not changed since the last successful run (or run it weekly); offset the two cron times. Owner decision, see §6. |

## 3. Workstreams, in order

Rules for every workstream:
- One workstream per branch and commit series; small commits with clear messages; **no AI attribution or
  co-author lines** (a commit-msg hook enforces it).
- Every change adds tests that fail without it. The suite must stay at 0 skipped.
- Exit check for every workstream: `./scripts/verify-all.sh suite` passes (see §4), plus the extra commands
  listed.

### W1. Proxy-aware rate limiting — S1

Files: `src/AIEnabledRma.Web/TrustedProxyOptions.cs`, `src/AIEnabledRma.Web/Program.cs`,
`src/AIEnabledRma.Web/appsettings.json`, `docker-compose.prod.yml`, `deploy/prod.env.example`, `README.md`
(Production section), tests in `tests/AIEnabledRma.Tests/`.

Steps:
1. Add `TrustedNetworks` (CIDR strings) to `TrustedProxyOptions`; map them to `ForwardedHeadersOptions.KnownNetworks`
   (`System.Net.IPNetwork.Parse`); refuse malformed entries at startup like the address list does.
2. Add `ReverseProxy:Required` (bool). In Production, when it is `true` and no proxy or network is trusted,
   refuse to start with a message naming the setting.
3. In `docker-compose.prod.yml`, give the default network a fixed IPAM subnet (for example `172.30.0.0/24`) and
   set `ReverseProxy__Required: "true"` and `ReverseProxy__TrustedNetworks__0: 172.30.0.0/24` on `web`.
4. Keep the limiter partitioning on `RemoteIpAddress` (it is the forwarded address once the middleware runs).

Tests:
- Two requests with different `X-Forwarded-For` values from a trusted network land in different partitions
  (31 POSTs from client A → the 31st is 429; client B is still accepted).
- An untrusted source's `X-Forwarded-For` is ignored.
- Production with `ReverseProxy:Required=true` and nothing trusted refuses to start.

Exit check: the suite; `./scripts/verify-all.sh images` (the pack boots); `docker compose -f docker-compose.prod.yml --env-file deploy/prod.env.example config --quiet`.

### W2. Bound the anonymous lookups — S2, S6, S7, E3

Files: `src/AIEnabledRma.Domain/Abstractions/IRepositories.cs`, `src/AIEnabledRma.Data/CustomerRepository.cs`,
`src/AIEnabledRma.Data/DeviceRepository.cs`, `src/AIEnabledRma.Web/Controllers/RmaWizardController.cs`,
`src/AIEnabledRma.Web/Program.cs`, `src/AIEnabledRma.Web/appsettings.json`, `src/AIEnabledRma.Mcp/Tools/*.cs`
(pass the new flag), tests.

Steps:
1. `ICustomerRepository.SearchAsync(query, allowFullScan, ct)`: the full-scan fallback runs only when
   `allowFullScan && options.AllowFullScanFallback`. The wizard passes `false`; MCP tools pass `true`. Set
   `CustomerLookup:AllowFullScanFallback=false` in the Web appsettings. Add `AsSplitQuery()` to the
   addresses include.
2. `IDeviceRepository.LookupExactManyAsync(IReadOnlyList<string> identifiers, DateOnly today, ct)`: one query
   over serials and alternate identifiers, results in input order, the same semantics as `LookupExactAsync`
   (keep the single-item method delegating to it).
3. In `RmaWizardController.Start`, store the identifier list inside the offer cache entry with the accounts. In
   `ChooseCustomer`, read identifiers from the offer, not from the form (or, if that changes a page contract the
   owner's tests pin, apply `.Distinct().Take(50)` to the posted value).
4. `AddMemoryCache(o => o.SizeLimit = …)` from `Wizard:OfferCacheSize` (default 10 000); set `Size = 1` on
   each offer entry. A missing offer already redirects to Start.

Tests:
- A wizard Start with a customer string that matches nobody issues no full scan (a repository test with a
  query-counting `DbCommandInterceptor`, or a fake asserting `allowFullScan == false`).
- MCP `find_customer` still finds by fuzzy name when the prefilter misses (existing behaviour kept).
- `ChooseCustomer` with 200 posted identifiers performs at most 50 lookups / ignores the posted list.
- `LookupExactManyAsync` returns the same results as 50 single calls (live database), in one query.
- A full offer cache sends the visitor back to Start instead of throwing.

Exit check: the suite.

### W3. Inbound and outbound size bounds — S3, S9, S10, E6

Files: `src/AIEnabledRma.Web/Program.cs` (webhook), `src/AIEnabledRma.Ai/AiServiceCollectionExtensions.cs`,
`src/AIEnabledRma.Ai/EmbeddingModels.cs`, `src/AIEnabledRma.Ai/StripePaymentGateway.cs`,
`src/AIEnabledRma.Ai/OpenAiCompatibleChatModel.cs`, tests.

Steps:
1. Webhook: set the request body limit to 512 KB before reading; return 413 when `ContentLength` exceeds it.
2. `MaxResponseContentBufferSize` on each typed `HttpClient`: chat 1 MB, Stripe 1 MB, embeddings 32 MB
   (configurable).
3. `OpenAiCompatibleChatModel`: on a non-success status, log the status and the body length only.
4. Stripe: dispose every `JsonDocument` (`using var doc = …` at each call site) or return parsed records.

Tests:
- A 1 MB webhook POST is refused (413) and the handler never sees it.
- A fake handler returning 2 MB to the chat client yields the fail-closed fallback, not an exception escaping
  the pipeline.
- The chat client's warning log on a 500 contains no body text (capture the logger).

Exit check: the suite.

### W4. MCP audit and returns tool — S4, E2

Files: `src/AIEnabledRma.Mcp/ToolCallGuard.cs`, the MCP options/registration (`McpServices.cs`,
`McpHttpHost.cs`), `src/AIEnabledRma.Mcp/appsettings.json`, `docker-compose.prod.yml`, `deploy/prod.env.example`,
`docs/mcp.md`, `src/AIEnabledRma.Domain/Abstractions/IRepositories.cs`, `src/AIEnabledRma.Data/RmaRepository.cs`,
`src/AIEnabledRma.Mcp/Tools/CustomerLookupTools.cs`, tests.

Steps:
1. Replace `Hash` with HMAC-SHA256 keyed by `Mcp:AuditHashKey` (base64, ≥ 32 bytes). Development without a key
   uses a fixed development key and logs a warning; Production (both transports) refuses to start without one.
   Keep the 16-hex truncation.
2. Add the key to the prod compose (`MCP_AUDIT_HASH_KEY`, required) and the env example; document rotation in
   `docs/mcp.md`.
3. Add `SummariesForCustomerAsync(customerId, take)` (projection, `AsNoTracking`, `OrderByDescending`, `Take`,
   plus a separate `CountAsync` for the total) and use it in `get_customer_returns`.

Tests:
- The same argument under two keys gives two different hashes; the same key gives the same hash.
- The stored hash of a known phone number is not the plain SHA-256 prefix.
- Production MCP host without `Mcp:AuditHashKey` refuses to start (both transports).
- `get_customer_returns` for a customer with 60 returns returns 50 summaries and `TotalCount = 60`, with one
  summary query (live database).

Exit check: the suite; `./scripts/verify-all.sh auth` (needs Docker; it starts Keycloak).

### W5. Operator sign-in and host filtering — S5, S8

Files: `src/AIEnabledRma.Web/Security/OperatorAuth.cs`, `src/AIEnabledRma.Data/ProductionConfiguration.cs`,
`docker-compose.prod.yml`, `tests/AIEnabledRma.Tests/WebWizardTests.cs` (operator tests),
`tests/AIEnabledRma.Tests/WebStartupTests.cs`.

Steps:
1. Allow `DevSignIn` and `CookieSecurePolicy.SameAsRequest` only when `IsDevelopment()`.
2. Move the operator tests off the dev sign-in: register a test authentication scheme in `ConfigureTestServices`
   that issues the operator role, and keep one test proving `DevSignIn` is refused in `Testing` and `Production`.
3. Set `AllowedHosts: ${RMA_WEB_HOST:?…}` on `web` in the prod compose; `ProductionConfiguration` refuses
   `AllowedHosts` of `*` or empty in Production.

Tests: the two startup refusals; the operator flows still pass with the test scheme.

Exit check: the suite; `./scripts/verify-all.sh images`.

### W6. Retrieval cost — E1, S11

Files: `src/AIEnabledRma.Rag/KnowledgeIndex.cs`, `src/AIEnabledRma.Rag/Program.cs`, tests.

Steps:
1. In the `KnowledgeIndex` constructor compute `averageLength` and a `Dictionary<string,int>` of document
   frequencies over the loaded articles; `Score` reads them.
2. `/retrieve`: 400 for `Query` over 4000 characters or more than 32 `ProductTokens`.

Tests:
- Ranking is unchanged: the golden-set test (`RetrievalGoldenSetTests`) and its recorded measurement still pass
  with identical numbers.
- A performance guard: a synthetic 2000-article index answers a 300-token query in under 200 ms
  (generous bound, to catch a return of the quadratic loop, not to benchmark).
- `/retrieve` refuses an oversized query and token list.

Exit check: the suite.

### W7. Batched ingestion — E4

Files: `src/AIEnabledRma.Rag/Store/PgVectorKnowledgeStore.cs`, tests in `VectorStoreTests.cs`.

Steps: insert documents and chunks with `NpgsqlBatch` (or `BeginBinaryImport`) inside the existing transaction;
write each embedding batch with one `UPDATE kb_chunks AS c SET … FROM unnest(@ids, @vectors::vector[]) …`.
Keep generations, reuse and the failure semantics exactly as they are.

Tests: the existing `VectorStoreLiveTests`, `CaseLeakLiveTests` and `EmbeddingMismatchLiveTests` pass unchanged;
add one that counts commands (interceptor or `NpgsqlDataSource` logging) and asserts the ingest of the shipped
corpus uses O(batches) statements, not O(chunks).

Exit check: the suite.

### W8. Test and CI cost — E5, E7, E8 (optional; needs the owner for E8)

Files: `tests/AIEnabledRma.Tests/LiveDatabase.cs` and the live fixtures, `.github/workflows/mutation.yml`,
`.github/workflows/restore-drill-scheduled.yml`.

Steps:
1. Template database: an assembly-level fixture migrates and seeds `rma_template_<run>` once; `LiveDatabase`
   creates each test database `TEMPLATE rma_template_<run>`; fixtures that need an empty or unmigrated database
   opt out. Drop the template at the end of the run.
2. Only with the owner's agreement: offset the two crons and skip the mutation job when `src/` has not changed.
3. Optional E7: replace the meter transaction with a single guarded insert.

Tests: the whole suite stays green with the same count; record the before/after wall time in `progress.md`.

Exit check: the suite; compare its duration with the baseline (about 30 minutes on the owner's workstation).

## 4. Build and test locally

Requirements: Docker. A host SDK is optional: `global.json` pins **.NET SDK 10.0.404** (`rollForward:
latestFeature`), and the gate scripts run in the pinned SDK container.

```bash
./scripts/verify-all.sh suite     # restore --locked-mode, build -warnaserror, all tests against a throwaway pgvector PostgreSQL; fails if any test is skipped
./scripts/verify-all.sh auth      # Keycloak realm import and token flows (starts the dev compose's keycloak and mcp-http)
./scripts/verify-all.sh images    # builds and boots the production images and pack
./scripts/verify-all.sh           # all three
```

With a matching host SDK:

```bash
docker run -d --name rma-test-pg -p 127.0.0.1:55432:5432 -e POSTGRES_USER=rmauser -e POSTGRES_PASSWORD=testonly -e POSTGRES_DB=rmadev pgvector/pgvector:pg16
export RMA_TEST_CONNECTION='Host=localhost;Port=55432;Database=postgres;Username=rmauser;Password=testonly'
dotnet restore AIEnabledRma.slnx --locked-mode
dotnet build AIEnabledRma.slnx --no-restore -warnaserror
dotnet test tests/AIEnabledRma.Tests/AIEnabledRma.Tests.csproj --no-build
dotnet test tests/AIEnabledRma.Tests/AIEnabledRma.Tests.csproj --no-build --filter "FullyQualifiedName~KnowledgeIndex"   # one area
```

Notes:
- After changing a package version, run `dotnet restore` and commit the `packages.lock.json` diffs; CI restores
  in locked mode.
- A model change needs a migration (`dotnet tool restore`, then `dotnet ef migrations add <Name>` in
  `src/AIEnabledRma.Data`); CI fails when the model and the migrations disagree.
- `./scripts/verify-all.sh auth` brings up the dev compose project `aienabledrma`. On a machine where that
  project's `aienabledrma-postgres` already holds data, run the gate from a copy of the tree with a different
  compose project name, container names and host ports, so it cannot recreate that container.
- On Windows the shared compiler server has served stale Razor output; `dotnet build-server shutdown` clears it.

## 5. What NOT to change

- **The AI stays advisory.** Nothing may let a model, an article or a CRM case decide eligibility, money or status.
- **No weakening of existing controls:** masking of customer data, the redaction before model calls, the corpus
  manifest and review rules, Production startup refusals, the fake-gateway rule, CSP/no-store headers, link
  expiry, the MCP origin/audience/scope/client checks, the audit tables and their retention.
- **Do not edit applied migrations;** add new ones.
- **Do not change** `global.json`, the gate scripts' behaviour, the pinned action SHAs or image digests except
  as a workstream above says, and never relax the "0 skipped" rule.
- **Test data stays synthetic.** No real customer, CRM or payment data in tests, fixtures, logs or commits; no
  real secrets in any file (placeholders only).
- **Do not touch** the knowledge-base articles or `REVIEWED.sha256` (a reviewer owns them), the Keycloak realm
  JSON (S12's image pin is in the compose file), or the backup/restore scripts.
- **Do not push**, do not open pull requests, and do not stop or remove Docker containers or volumes you did not
  create (the owner's `aienabledrma-postgres` holds data).

## 6. Owner decisions still open

| # | Decision | Blocks | Default if not answered |
|---|---|---|---|
| O1 | The production network layout: is the web host only ever reached through the pack's Caddy, or also through another proxy or load balancer? | W1 | Trust only the pack's fixed compose subnet. |
| O2 | Whether the MCP tools should keep the fuzzy full-scan fallback at all (it serves agents, not the public). | W2 | Keep it for MCP, off for the wizard. |
| O3 | Where `Mcp:AuditHashKey` lives and how it rotates (secret store, rotation period). | W4 | An environment variable from the deployment's secret store; rotate yearly; document it. |
| O4 | Scheduled-job cadence: nightly 120-minute mutation run and nightly restore drill. | W8 step 2 | Leave both as they are. |
| O5 | Real CRM tenant (Dataverse URL, app registration, field list) and the Stripe account and keys. | The real CRM import and real payments (not this plan) | Stay on synthetic data and Stripe test mode. |
