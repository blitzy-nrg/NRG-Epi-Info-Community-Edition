# 1. Executive Summary

## 1.1 Project Overview

This project rebuilds the Epi Info 7 Windows Forms data-entry module (`Epi.Windows.Enter`) as a local, single-user web application for epidemiologists and field staff. It has a React 18 + TypeScript client (`web/`) and an ASP.NET Core .NET 10 API (`src/EpiInfo.Api`) with Domain, Data and CheckCode libraries, all on the unchanged Epi Info SQL Server schema. Users can render forms from metadata, and navigate, search, create, edit and soft-delete records, with check code run on the server. Legacy code is untouched.

## 1.2 Completion Status

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {'pie1': '#5B39F3', 'pie2': '#FFFFFF', 'pieStrokeColor': '#B23AF2', 'pieOuterStrokeColor': '#B23AF2'}}}%%
pie title Project Completion — 88.8% Complete
    "Completed Work (726h)" : 726
    "Remaining Work (92h)" : 92
```

| Metric | Value |
|---|---|
| Total Hours | 818 |
| Completed Hours (Baseline: Human with agentic-assist) | 726 |
| Remaining Hours | 92 |
| Percent Complete | 88.8% |

726 hours completed out of 818 total hours = 88.8% complete (726 ÷ 818 × 100).

## 1.3 Key Accomplishments

- ✅ Clean build; 4,917 tests pass, none failed or skipped
- ✅ All 12 API endpoints and shared error outcomes verified live against SQL Server
- ✅ Full browser workflow on both seeded forms, from render to soft delete
- ✅ Stateless server-side check code (P1): 19/19 field-event and 5/5 data scenarios pass
- ✅ Reads never write; stored rows match the legacy data contract
- ✅ Loopback-only hosting, 1 MB body cap, write Origin refusal, log redaction, clean secret/DDL scans
- ✅ Launch parameters, 360 px layout and keyboard focus verified in Chrome
- ✅ P2 Docker image runs non-root; parity notes and matrix complete

## 1.4 Critical Unresolved Issues

33 items are open: the 11 entries of the gap register (6 P0, 5 P2) and 22 lower-severity items. Against the AAP's 12 success criteria, 2 of 12 (SC-1 and SC-3) carry an open P0 gap, although all 12 have passing tests on Linux. Nothing open blocks the local single-user workflow, but the P0 gaps need sign-off before release.

| Issue | Impact | Owner | ETA |
|---|---|---|---|
| P0 gaps (6): G-03 reserved-word round trip not run; G-05 `char`/`varchar` overflow refused before SQL; G-06 P0-first commit order not followed; G-07 SC-3 assertions written after the writer; G-09 sorted legal-value order unproven; G-12 symbolic-link tests skip on hosts without link support | Parity unproven beyond the seed or the Linux host; process criteria unmet | Tech lead + QA | 1–2 weeks |
| P2 gaps (5): G-01 SQLite store and G-02 relate fields (planned deferrals); G-10 restricted-login permissions; G-11 Docker base images behind a security release; G-13 Windows logon-name stamp | Optional features, or features not verified on these hosts | Product owner + DevOps | 1–2 weeks |
| Product decisions (4): draft kept during background relocation (L931); fail-closed permissions for unresolved pages; check-code limit values; code-table source rule (Section 5.2) | Behaviour the AAP did not settle | Product owner | 1–2 days |
| Low-severity behaviour accepted (9): grid header overlap near 1,200 px; empty 400 for `%00` in a path; a clean Save sends an empty PUT; Enter on Last record moves focus to the heading; Find focus ring 0.25 px overrun; macOS/BSD path re-check race; OpenAPI lock claim left after SIGKILL; 6 dev-only npm advisories; parity figures pinned to `45af9ed9` | Cosmetic or edge-case only | Frontend/backend dev | 1 week |
| Documentation accuracy (2): M-47/M-87 permission citations; 35 Deviations rows without backlinks | Traceability only | Tech writer | 1 day |
| Delivered but covered by no automated test (7, Section 3) | Regression risk | QA | 1 week |

## 1.5 Access Issues

No access issues identified. Every build, test, report and image ran with only the development `sa` value from `testdata/README.md`.

## 1.6 Recommended Next Steps

1. [High] Sign off the six P0 gaps, proving G-09 and G-03 on a disposable database with sorted code tables and reserved-word fields.
2. [High] Decide L931 draft retention and the three design choices the AAP left open.
3. [Medium] Add CI with a SQL Server service container.
4. [Medium] Validate on Windows (G-12, G-13) and with a restricted login (G-10).
5. [Medium] Run user acceptance testing against legacy Enter.

# 2. Project Hours Breakdown

## 2.1 Completed Work Detail

| Component | Hours | Description |
|---|---|---|
| Solution and build foundation | 16 | `EpiInfo.Web.sln` (exactly 8 projects), `global.json` (10.0.400, `latestPatch`), `Directory.Packages.props` with central versions limited to `src/` and `tests/`, project graph with nullable warnings treated as errors, architecture guard tests, append-only `.gitignore` block |
| Domain layer | 72 | `src/EpiInfo.Domain`: exact contracts, `FieldTypeMapper`, `FormDefinitionBuilder`, `FormIndex`, `RecordValidator` with legacy message texts, search criterion parsing, canonical value codec, `IDataStore` and `IFormPermissions` seams; 1,079 tests |
| Check-code interpreter (P1) | 80 | `src/EpiInfo.CheckCode`: hand-written lexer and parser with per-statement recovery, stateless evaluator (ENABLE, DISABLE, CLEAR, ASSIGN, DIALOG, IF, NOT/AND, YEARS, EPIWEEK, GEOCODE skip), diagnostics, size and work limits; 1,356 tests |
| Data layer (SQL Server store) | 96 | `src/EpiInfo.Data`: catalog-based physical schema resolution, identifier quoting, metadata, record and permission readers, transactional writer (`sp_getapplock`, ReadCommitted, rollback rules), search query builder, failure classifier, save stamps, command timeouts; 379 unit tests plus Integration coverage |
| API host and services | 80 | `src/EpiInfo.Api`: 12 endpoints, RFC 7807 error contract, `/health`, loopback guard, client hosting with SPA fallback and reserved paths, 1 MB body cap, JSON log redaction, write Origin check, OpenAPI transformers, Form, Record, Search and FieldEvent services |
| API contract, integration and scenario tests | 88 | `tests/EpiInfo.Api.Tests`: 1,043 tests across contract, security, permission, OpenAPI, stored-data, read-equivalence, transactional-save, concurrency, navigation/search and check-code scenario suites, with the `TestDatabase` lifecycle and the SQL fault-injection proxy |
| Web client application | 120 | `web/src`: forms list, workspace, record editor and Records grid; `recordSession` navigation state machine; field registry with 10 controls; Find dialog; confirm and message dialogs; field-event queue; typed OpenAPI client; launch parameters (P2); 1,059 Vitest tests |
| Visual design system (P1) | 24 | `tokens.css` and `app.css` (variables only): sticky top and action bars, pill tabs, 1/3-column responsive grid, focus and reduced-motion rules, plus contrast and no-hex-literal tests |
| Web toolchain and scripts | 32 | ESLint, Vite and tsconfig configuration; `scripts/openapi.mjs` (generation and staleness check), `scripts/test-lists.mjs`, `scripts/latency-report.mjs` (SC-11) |
| Browser smoke test and SQL probe | 24 | `web/playwright.config.js`, `e2e/smoke.spec.js` (P0 SC-2, P1 SC-10, P1 SC-12c), `e2e/support/env.js`, read-only `e2e/support/sql-probe.cs` |
| Docker image (P2) | 6 | Three-stage `Dockerfile`: client build, API publish, non-root runtime on loopback |
| Parity documentation and README | 40 | `docs/parity-notes.md` (environment, seeded schema, field types, legacy defects, deviations, gaps), `docs/parity-matrix.md` (108 rows), and the README "Data Entry web application" section |
| Security hardening and verification | 24 | Static-file confinement against links and aliases, SQL safety and parameter binding, redaction proofs, the AAP secret and DDL scans, Origin refusal and response headers |
| End-to-end validation and runtime verification | 24 | Full gates on an isolated SQL Server, live endpoint checks, browser workflow checks, coverage and latency reports, Docker image run |
| **Total** | **726** | |

## 2.2 Remaining Work Detail

| Category | Hours | Priority |
|---|---|---|
| Prove sorted legal-value order against legacy on a database with `Sort` = 1 code tables (G-09) | 6 | High |
| Run the reserved-word field round trip on a disposable database (G-03) | 4 | High |
| Confirm, or change, the pre-SQL refusal of `char`/`varchar` overflow on a `char`/`varchar` schema (G-05) | 3 | High |
| Sign off the tier-order and SC-3 ordering gaps, optionally with an independent SC-3 characterization (G-06, G-07) | 4 | High |
| Decide draft retention during background relocation (L931), and confirm the design choices the AAP did not set: fail-closed permissions for unresolved pages, check-code limit values, the code-table source rule | 3 | High |
| Verify permissions live with a restricted SQL login (G-10) | 6 | Medium |
| Validate on Windows: symbolic-link tests, `WindowsIdentity` stamp, PowerShell tree stop, named-instance lookup (G-12, G-13) | 8 | Medium |
| Refresh the Docker base images to the patched .NET 10.0.16 / SDK 10.0.405 tags after pin approval (G-11) | 3 | Medium |
| CI pipeline for `EpiInfo.Web.sln` and `web/` with a SQL Server service | 10 | Medium |
| Target-environment deployment configuration (connection secret handling, TLS trust, run as a service, log retention) | 8 | Medium |
| User acceptance testing against legacy Enter with data-entry staff | 16 | Medium |
| Upgrade plan for the 6 dev-only npm advisories (Vite and Vitest majors) | 4 | Medium |
| Fix the Records grid header overlap near 1,200 px (PD-H) | 2 | Low |
| Recover the OpenAPI publication lock claim left after a SIGKILL (PD-S) | 2 | Low |
| Skip, or confirm, the empty PUT sent by a clean Save | 1.5 | Low |
| Return a problem body for `%00` in a URL path, or document it | 1 | Low |
| Refresh the parity documents: M-47/M-87 citations, 35 backlinks, current evidence figures | 3 | Low |
| Automated tests for browser-only and uncovered branches (Section 3 "Not Covered") | 6 | Low |
| Keyboard focus details: fallback after Enter on Last record, Find focus ring | 1.5 | Low |
| **Total** | **92** | |

Completed 726 h + remaining 92 h = 818 h total.

# 3. Test Results

All results below come from one run at `0bfc8fa4`. The database was a freshly loaded, isolated `EpiRehearsal` instance, and the `99_verify` gate reported "9 checks, 0 failing". The run executed 4,917 tests (3,857 .NET, 1,059 Vitest and 1 Playwright): all passed, none failed and none were skipped.

| Area / Category | Framework | Tests | Passed | Failed | Coverage | What This Proves |
|---|---|---|---|---|---|---|
| Domain rules (`tests/EpiInfo.Domain.Tests`) | xUnit 2.9.3 | 1,079 | 1,079 | 0 | 90.27% line, 93.21% branch | Validation order and legacy message texts, field-type mapping, search parsing and value encoding follow the contract |
| Check-code interpreter (`tests/EpiInfo.CheckCode.Tests`) | xUnit 2.9.3 | 1,356 | 1,356 | 0 | 97.82% line, 95.82% branch | Programs parse with per-statement recovery, and effects, diagnostics, EPIWEEK, YEARS and limits are correct and stateless |
| Data access (`tests/EpiInfo.Data.Tests`) | xUnit 2.9.3 | 379 | 379 | 0 | Not measured | Identifier quoting, parameter binding, statement shape and SQL failure classification are safe and exact |
| API contract, integration and scenarios (`tests/EpiInfo.Api.Tests`) | xUnit + live SQL Server 2022 | 1,043 | 1,043 | 0 | Not measured | Endpoints, error contract, stored-data contract, read equivalence, transactional save, concurrency, permissions and 24 SC-9 scenarios hold against the real schema |
| Web client (`web/src`, 9 files) | Vitest 2.1.9 + Testing Library (jsdom) | 1,059 | 1,059 | 0 | Not measured | Navigation state machine, validation mirror, Find, field-event queue, renderer, launch parameters and palette contrast behave as specified |
| Browser smoke (`web/e2e/smoke.spec.js`) | Playwright 1.65.2, Chromium | 1 | 1 | 0 | n/a | P0 SC-2 workflow, reserved paths, P1 SC-10 field effect and P1 SC-12c 360 px layout work against the live API and database |
| Static and security gates | ESLint, `tsc --noEmit` (strict), OpenAPI staleness, test lists, AAP secret scan (repository and README) and DDL scan | 7 checks | 7 | 0 | n/a | No lint or type errors, the committed OpenAPI and `schema.d.ts` are current, and no secret or DDL is in scope |
| Latency (SC-11, report-only) | `web/scripts/latency-report.mjs` | 200 samples | 200 | 0 | n/a | p95 is 10.7 ms for GET by position (target 300 ms) and 13.5 ms for POST save (target 500 ms), with cleanup complete |

**Not Covered**. These capabilities were delivered, but no automated test exercises them. Test each before release:

- Keyboard focus restore in the Records grid after paging and Retry (`web/src/screens/RecordGrid.tsx`): verified in Chrome only, with no committed regression test.
- The failure-cleanup branches of `tests/EpiInfo.Api.Tests/Contract/ClientHostingTests.cs`.
- The `@supports not (subgrid)` layout fallback in `web/src/styles/app.css`: every installed browser supports subgrid, so the fallback was checked only by reading the code.
- The SQL Browser named-instance lookup in `tests/EpiInfo.Api.Tests/Infrastructure/TestDatabase.cs` (`ProxyTarget`).
- The PowerShell process-tree stop in `web/scripts/latency-report.mjs`, used on Windows only.
- The Windows path of `web/e2e/support/sql-probe.cs`.
- The SQL probe's exit-code messages (1, 3, 4, ENOENT) and its row-mode negative case: checked at runtime only.
- Paths that depend on data or hosts this run did not have. These are tracked as gaps: sorted legal values (G-09), the reserved-word round trip (G-03), restricted-login permissions (G-10), the `WindowsIdentity` stamp (G-13), and symbolic-link confinement on hosts without link support (G-12).

# 4. Runtime Validation & UI Verification

The API ran on `127.0.0.1` against the isolated, seeded database and served the production build of `web/`. Two headless Chrome sessions and direct HTTP calls drove it. The browser console showed no errors or warnings, and every request the UI sent returned 2xx (with 304s on cache revalidation).

- ✅ **Startup and health**: `/health` returns `{"status":"healthy"}`. A non-loopback listen URL is refused at startup (exit 2). With no connection string the API still starts, and `/health` and `/api/*` answer 503 (`database_unavailable`).
- ✅ **API surface**: all 12 endpoints were called. Results: 200, 201 with `Location`, 204, 400 `validation_failed`, 404 `form_not_found`, 404 `not_found` (for `/api/nope`, `/openapi/nope` and `/health/nope`), 405 with `Allow`, 409 `record_deleted`, 413 at 1 MB and 415. A write with a foreign `Origin` gets 400. Responses carry no CORS headers and do carry the `nosniff`, `DENY` and `frame-ancestors 'none'` headers.
- ✅ **Forms and rendering**: both forms appear in the list. CaseReport renders 1 page and FoodHistory 2 tabs, with legal-value lists, checkboxes and date inputs. Yes/No fields and the `GetCoordinates` button render as unsupported placeholders.
- ✅ **Navigation and Records grid**: First, Previous, Next, Last and Go to all work, and an invalid Go to entry shows "Enter a position from 1 to 1400.". The grid reads "Page 1 of 28, 1400 records". Show deleted records starts off and adds 121 rows when on. Open loads the chosen record.
- ✅ **Find**: the criterion City = Moulton returns 1 result, and Open loads `[2] of 1400`.
- ✅ **Create, validate, save, delete**: New and Save produce `[1401] of 1401` (201). Age 500 shows "Value is not in the given range. Minimum Range: 0  Maximum Range: 120". The corrected Save returns 200. Delete asks for confirmation, soft-deletes the record and shows it with the Deleted badge.
- ✅ **Check-code field events and audit**: Sex = 2 disables and clears Pregnant, which is the kept legacy behaviour LY-02. FoodHistory reports its `GEOCODE` and `Click` diagnostics. Create, update and delete each write one `EpiInfo.Audit` entry, and the log contains no password text.
- ✅ **Launch parameters, layout, keyboard**: `?view=CaseReport&record=2` opens `[2] of 1400`, and an unknown view falls back to Forms. At 360 px the page has no horizontal overflow, with one column and sticky bars. There are 3 columns at 1,024 and 1,440 px. Focus is visible at every Tab stop and returns after paging and after closing Find. Reduced motion works.
- ⚠ **Records grid at 1,200 px**: the pinned Actions header covers the Status header by 20.28 px, leaving only "Stat" readable. There is no overlap at 1,280 px.
- ✅ **Docker image (P2)**: the image builds from `HEAD` and runs as a non-root user (uid 1654). It reports healthy, serves the client and lists both forms.

**Not exercised at runtime:** Windows hosts, a restricted SQL login, the README's Docker Compose database recipe (it binds host port 1433), and a deployment to a target environment outside a developer workstation.

# 5. Compliance & Quality Review

## 5.1 Compliance Matrix

| AAP Deliverable | Benchmark | Status | Progress | Evidence |
|---|---|---|---|---|
| P0 browser workflow (SC-1, SC-2) | Runs end to end against `EpiRehearsal` | ✅ Pass | 100% | `web/e2e/smoke.spec.js` passed; Chrome workflow run |
| API surface, error contract, OpenAPI (0.4.3) | 12 endpoints; RFC 7807; committed document current | ✅ Pass | 100% | `Contract/ErrorContractTests.cs`, `OpenApiDocumentTests.cs`; lint staleness check |
| Persistence and stored-data contract (0.4.4, SC-3/4/7) | Legacy-compatible writes; reads never write | ⚠ Partial | 90% | Integration suite passes; G-03, G-05 and G-09 open |
| Check-code interpreter (P1, SC-9, SC-10) | Subset, recovery, statelessness | ✅ Pass | 100% | 1,356 tests, 97.82% line; 19/19 field-event scenarios |
| Client logic and visual design (0.4.6, 0.4.7, SC-12) | Single `fieldType` switch, tokens, contrast, responsive | ✅ Pass | 98% | 1,059 Vitest tests; only `web/src/fields/fieldRegistry.ts` switches on `fieldType`; PD-H open |
| Validation and search rules (0.4.11, SC-5, SC-6) | Exact legacy messages and outcome order | ✅ Pass | 100% | `RecordValidatorTests.cs`, `NavigationAndSearchTests.cs`; live 400 texts |
| Security constraints (0.9.4) | Loopback only, 1 MB cap, no CORS, redaction, scans | ✅ Pass | 100% | `Contract/SecurityTests.cs`; scans report "no findings" |
| P2 permissions, stamps, launch parameters (0.4.10) | `HAS_PERMS_BY_NAME`, 403, disabled actions | ⚠ Partial | 85% | `PermissionTests.cs` pass for `sa`; G-10 and G-13 open |
| Tier gate and test-first order (0.5.3, 0.9.1, 0.10.1) | P0 before P1/P2; SC-3 written before the writer | ❌ Fail (process) | Recorded | G-06 and G-07 in `docs/parity-notes.md` |
| Dependencies and pins (0.6) | Exact NuGet and npm pins, no extra packages | ✅ Pass | 100% | `Directory.Packages.props`, `web/package.json`; 6 dev-only advisories left at the pinned versions |
| Documentation (0.9.5, 0.10.2) | README commands; parity notes and matrix complete | ✅ Pass | 97% | `README.md`, `docs/parity-notes.md`, `docs/parity-matrix.md`; 2 accuracy items |
| Optional P2 outputs | Docker image, coverage, latency | ⚠ Partial | 95% | Image healthy and non-root; coverage 90.27%/97.82%; latency targets met; G-11 base images |

## 5.2 AAP & Rule Divergences and Gaps

The user supplied no Rules (AAP 0.8), so every row below is measured against the AAP.

| What the AAP/Rule Required | What Was Delivered Instead | Why It Diverged | Impact | Remediation |
|---|---|---|---|---|
| G-06: complete and gate P0 before P1/P2 (AAP 0.5.3, 0.9.1) | The P1 parser (`cf1e63f0`) and the P2 Dockerfile and latency report (`e464e323`) landed before P0's `web/index.html` (`dee8b7f2`). No commit holds a P0-only tree | Files were committed in dependency order across tiers, not behind a P0 gate. History is not rewritten | Process only: a recomposed P0-only tree passed (1,709 .NET, 290 Vitest, smoke P0) | Accept and sign off |
| G-07: SC-3 stored-data assertions written before the repository code (AAP 0.10.1) | The writer first appears at `18f7de53` and the assertions at `7373c9c6` | Same commit ordering | The assertions pass and reject single corruptions, but the order of characterization cannot be proven | Accept, or derive an independent characterization from legacy Enter |
| G-05: over-width `char`/`varchar` text fails through SQL Server's truncation error (AAP 0.4.4) | `src/EpiInfo.Data/Sql/DbParameters.cs` refuses trailing-space-only overflow and text the code page cannot represent before the command runs | SQL Server stores both cases silently changed, with no error | Same 500 after rollback, nothing written; no seeded `char`/`varchar` column | Confirm on a `char`/`varchar` schema, then accept |
| G-09: `ORDER BY [TextColumnName]` when `Sort` = 1 (AAP 0.4.4) | Direct `ORDER BY` for sortable types; `CONVERT(nvarchar(max), …)` for `text`, `ntext` and `xml`; for `image` or unreported types, no sort and a field note | SQL Server rejects a direct `ORDER BY` on those types, and no seeded `Sort` = 1 field exists to compare with legacy | Order may differ from legacy on unseeded forms | Prove on a database with sorted code tables |
| G-03: a reserved-word field saves correctly (AAP C-27) | Covered without a database (`tests/EpiInfo.Data.Tests/SqlIdentifierTests.cs`, `StatementBuilderTests.cs`); the live round trip was not run | Sanctioned by AAP 0.9.1, which anticipates G-03: no seeded field name is a reserved word, and the schema may not change | Quoting proven; live proof pending | Run on a disposable database |
| G-12: SC-1 served-client link confinement passes | Seven symbolic-link tests (12 cases) skip where links cannot be created; all 80 `ClientHostingTests` pass on Linux | Their fixtures need symbolic links (`ClientHostingTests.cs:44`) | Confinement unproven on, for example, Windows without Developer Mode | Run on a Windows host with link privilege |
| G-01: SQLite `IDataStore` (P2) | Not built | Sanctioned: deliberate deferral in AAP 0.9.1 | SQL Server only | None in this scope |
| G-02: relate fields and child forms (P2) | Not built; relate fields render as unsupported placeholders | Sanctioned: deliberate deferral in AAP 0.9.1 | None on the seed, which has no relate fields | None in this scope |
| G-10: P2 permission outcomes for a restricted login | Verified live for the seeded login and without a database for denials | The seed provides no restricted login, and tests may not change grants | Denied writes (403) and disabled actions are unproven live | Provision a restricted login on a disposable instance |
| G-11: a distributable P2 Docker image | Pinned to `sdk:10.0.404-noble` and `aspnet:10.0.15-noble` (`Dockerfile:46,61`), which predate the .NET 10.0.16 security release. The README limits the image to trusted local evaluation | Sanctioned: the AAP fixes these tags | Known CVEs in the base image; no route from the application to them is established | Approve the pin change and rebuild |
| G-13: Windows logon-name stamp proven | The `WindowsIdentity` branch of `src/EpiInfo.Data/Sql/SaveStamp.cs` has never run; the Linux `Environment.UserName` branch passes | No Windows host was used | Windows stamps unproven | Run `StoredDataContractTests` on Windows |
| List page uses "the same join and filter … OFFSET/FETCH" (AAP 0.4.4) | For a blank `q` and for at-position, OFFSET/FETCH applies to base rows in a derived table before the same 1:1 `LEFT JOIN` | Performance: page tables are not joined for skipped rows | None: identical rows and locks | None |
| A missing page table is treated as absent (AAP 0.4.4) | Under P2, a non-sysadmin, non-dbo login with an unresolved declared page gets `canInsert` and `canUpdate` = false | Such a login cannot tell an absent table from a hidden one, so the check fails closed | Those logins cannot write to such forms | Confirm the policy |
| On 404 `record_not_found`, show the notice, reload the count and load `at/{clamp(p)}` (AAP 0.4.6, L931) | During a background relocation with unsaved edits, the draft stays on screen with the notice until Save or discard (`web/src/state/recordSession.ts`) | An automatic read must not discard unsaved values; the AAP keeps the draft for every other failure (L956, L959, L960) | The user sees "– of N" until they act | Product decision |
| `server.proxy` `{ '/api': 'http://127.0.0.1:5000' }` (AAP 0.4.3) | Object form with `changeOrigin` and a `configure` hook (`web/vite.config.js`) | Redacting proxy logs needs `configure` | None: same target and behaviour | None |
| `web/vite.config.js` holds the proxy setting the AAP names (AAP 0.4.3) | Adds an inline loopback-guard plugin and a `node:net` import | Carries the loopback-only limit (AAP 0.9.4) to the dev server | The dev server refuses non-loopback hosts | None |
| Range-message bounds use the field's pattern (AAP 0.4.11) | For `z`, `zz`, `zzz` or `U` patterns, the client writes the bound as `YYYY-MM-DD` | The browser cannot know the API host's time zone | Only the text differs, and no seeded pattern is affected | None |
| Field-event session id incremented on load, New and form change (AAP 0.4.6) | Load and New increment it; a form change remounts the workspace and resets the id and queue | Met through the remount | None: stale responses are still discarded | None |
| Recursive-descent parser (AAP 0.4.5) | Top-down parser in which IF bodies and call arguments continue from explicit stacks (`src/EpiInfo.CheckCode/Parsing/Parser.cs`) | Unlimited valid nesting without host stack overflow | None | None |
| A streamed body over the limit gets Kestrel's 413 (AAP 0.4.3, L607) | For a body without a length, the decoded byte count decides 413. Kestrel gets a transport allowance, and exceeding it gives 400 | Kestrel counts chunk framing, so the AAP's 413 boundary could not be met | Same 413 at the boundaries the AAP names | None |
| `FormService` carries the P2 permission members (AAP 0.5.1) | Built in `src/EpiInfo.Api/Contracts/FormDefinitionWithPermissions.cs` | Keeps the P0 tree buildable from P0 files only (AAP 0.9.1) | None | None |
| Repository files located through `Infrastructure/RepositoryPaths.cs` (AAP 0.10.4) | `FieldTypeMapperTests` uses the `RepositoryRoot.Find()` of Domain.Tests, which walks up the same way | The AAP 0.4.2 graph forbids a Domain.Tests → Api.Tests reference | None | None |
| SC-5 `q` cases create one record (AAP 0.10.1) | Several test-owned `it-` records | Distinguishing full-pattern binding and the 255-character boundary needs distinct records; AAP 0.10.3 allows test-owned records | Only test records are written | None |
| Check-code work is bounded (AAP 0.4.5, 0.9.2.10); the AAP sets no limit values | 262,144 UTF-16 units, 4,096 findings and sections, 16,777,216 work units, 4,096 diagnostics | Values chosen during delivery | Oversized programs return one warning; an event over its limit stops but keeps earlier effects | Confirm the values |
| Legal values come from the table named by `SourceTableName` (AAP 0.9.2.3) | Read only if the name starts with `code`, no form claims the table, and it has no `GlobalRecordId` column; otherwise an empty list and a note | Stops metadata from exposing data tables as option lists | All seeded sources qualify | Confirm the rule |
| No write-origin rule or extra headers specified (AAP 0.9.4) | Writes whose `Origin` is not `127.0.0.1`, `localhost` or `[::1]` get 400; responses carry `nosniff`, `DENY`, `frame-ancestors 'none'` and `no-store` | Hardening of the loopback trust model | Cross-site writes are refused | None |
| `invalid_criteria` messages are the listed texts (AAP 0.4.11) | U+0000 in a criterion or `q` gets 400 with two new fixed messages | SQL Server `LIKE` does not support it | New message text | None |
| Errors are `application/problem+json` (AAP 0.4.3) | `%00` in a URL path gets an empty-body 400 from Kestrel before routing | Server behaviour before the pipeline; accepted | Non-standard body for a malformed path | Document it or handle it at the transport level |
| Publication lock recovery in `web/scripts/openapi.mjs` | A SIGKILL inside the `reapStaleLock` window (L833–857) leaves a claim, and later runs fail after 30 s | Not implemented in this run (accepted, LOW) | Developer tooling only | Delete the `.reap.tmp` claim; add recovery |
| Sticky Records-grid layout (AAP 0.9.2.12) | At 1,200 px the pinned Actions column covers the Status header by 20.28 px | Not implemented in this run (accepted, LOW) | Cosmetic; horizontal scroll reveals it | Adjust `.record-grid` widths in `web/src/styles/app.css` |
| Save on a clean record | Sends `PUT {"values":{}}`, which refreshes the last-save stamps (`src/EpiInfo.Data/Records/RecordWriter.cs:34-35`) | Not implemented in this run (accepted, LOW) | Stamps change with no field change | Skip the PUT when nothing is dirty |
| Focus after Enter on Last record | The button disables, focus falls back to the form heading, and Shift+Tab then leaves the toolbar (`web/src/screens/FormWorkspace.tsx` L175–197) | Kept as documented design | Minor keyboard detour | Optional refinement |
| Find dialog focus ring | At a 20 px root font, the row-5 focus ring overruns the dialog edge by 0.25 px | Sub-pixel effect of the app-wide `scroll-margin-block`; accepted | Cosmetic | None |
| Static-file confinement (AAP 0.4.3) | On macOS and BSD the path is re-checked after open instead of verified by handle (`src/EpiInfo.Api/Hosting/ClientAssets.cs`) | .NET offers no safe handle-path API there; the AAP targets Linux and Windows | A narrow race on non-target platforms | None for target platforms |
| Exact npm pins (AAP 0.6.1) | 6 dev-only advisories (Vite/esbuild, Vitest/@vitest/mocker, tinypool) stay unfixed | Sanctioned: the fixes need majors outside the AAP pins | Dev tooling only; none ship in `web/dist` | Plan a pin upgrade |
| Parity documents cite their evidence (AAP 0.9.5) | M-47, M-87 and `docs/parity-notes.md:140` cite only `FormDefinitionReportsTheLoginsPermissionsOnEveryDataTable`, not the live `PermissionTests` or G-10 | Not implemented in this run (accepted, LOW) | Traceability | Update the citations |
| Deviations rows link to the matrix (AAP 0.9.5) | 35 older Deviations rows have no explicit backlink | Not implemented in this run (accepted) | Traceability | Add the backlinks |
| `docs/parity-notes.md` records test results (AAP 0.9.5) | The figures are pinned to `45af9ed9` (3,824 .NET, 994 Vitest); the current tree runs 3,857 and 1,059 | The figures name their revision; kept as a historical record | None for correctness | Refresh at release |

**G-06, tier order.** The AAP requires P0 to be complete and passing before P1 or P2 lands. The history shows the P1 parser and the P2 Dockerfile committed before the P0 entry `web/index.html` (`git log --oneline dee8b7f2`). This cannot be corrected without rewriting history. The evidence that the P0 tree stands alone is a recomposed P0-only tree, which passed 1,709 .NET tests, 290 Vitest tests and the smoke test's P0 steps. The owner must decide whether that recomposition is acceptable proof, or whether a fresh P0-only branch should be built and gated.

**G-07, SC-3 test order.** The AAP asks for the stored-data assertions to be written before the repository code, so that they characterise legacy behaviour rather than the new code. `RecordWriter` appears at `18f7de53` and `Integration/StoredDataContractTests.cs` at `7373c9c6`. The assertions pass. `SeededRowsCharacterizeTheStoredDataShape` checks them against the seed scripts, and `ContractAssertionsRejectCorruptedSnapshots` shows that they detect corruption. Decide whether this is enough, or have an engineer derive the contract independently from `Epi.Core/Data/Services/CollectedDataProvider.cs`.

**G-05, `char`/`varchar` overflow.** The AAP expects SQL Server's truncation error for over-width non-Unicode text. Probes showed that SQL Server instead stores two cases silently changed: trailing-space overflow is trimmed, and unrepresentable characters are best-fitted. `DbParameters.cs` therefore refuses both before the command runs. The client still gets a 500 after rollback, with nothing written. The seed has no `char`/`varchar` data column, so confirm this against a real form database that uses one and record the decision in `docs/parity-notes.md`.

**G-09, sorted legal values.** With `Sort` = 1, legacy sorts in the workstation `ComboBox`, while the web reader sorts in SQL. Collation order has not been shown to match legacy ordering. `text`, `ntext` and `xml` columns are sorted through `CONVERT(nvarchar(max), …)`. `image` columns and columns of unreported type are left unsorted, with a field note. No seeded field uses `Sort` = 1, and the schema may not change for a test. Prove the order against legacy Enter on a production-like database before relying on sorted drop-downs.

**G-12, link confinement on Windows.** The served-client tests that prove symbolic links cannot escape `web/dist` need symbolic-link fixtures. On hosts that cannot create links, for example Windows without Developer Mode, seven tests (12 cases) skip with the G-12 reason, so SC-1 is unproven there. Every Linux run passed all 80 `ClientHostingTests`. If the application will run on Windows, run `dotnet test --filter FullyQualifiedName~ClientHostingTests` there with link privilege.

**G-11, Docker base images.** `Dockerfile:46,61` pins `sdk:10.0.404-noble` and `aspnet:10.0.15-noble`, as the AAP requires. Both predate the .NET 10.0.16 / SDK 10.0.405 security release. The README restricts the image to trusted local evaluation, and the host enables neither HTTP/2, HTTP/3 nor Identity, so no route to the CVEs is established. Moving to patched tags means changing the project's pinned versions, which is the owner's decision. The image was rebuilt and run healthy here.

**Draft retention on background relocation (L931).** The AAP says a `record_not_found` reloads the count and moves to the clamped position. When that happens during a background relocation and the user has unsaved edits, the client keeps the draft and shows the notice. It recovers when the user saves or discards. This matches the AAP's handling of drafts on every other failure, but departs from the literal L931 text. The product owner should confirm which behaviour they want (`web/src/state/recordSession.ts`).

**Fail-closed permissions for unresolved pages.** For P2 permissions, a login that is neither sysadmin nor dbo cannot tell whether a declared page table is missing or hidden from it. The API therefore reports `canInsert` and `canUpdate` as false, where AAP 0.4.4 treats a missing page table as absent. No seeded form declares a missing page, so seeded users are unaffected. Confirm the policy before deploying restricted logins against forms with incomplete page tables.

# 6. Risk Assessment

| Risk | Category | Severity | Probability | Mitigation | Status |
|---|---|---|---|---|---|
| Real Epi Info projects use metadata the seed lacks: sorted code tables, reserved-word field names, `char`/`varchar` columns (G-09, G-03, G-05) | Technical | Medium | Medium | Rehearse against a copy of a production project database before cut-over; compare drop-down order and saves with legacy Enter | Open |
| The application has no authentication of its own. It trusts the local operator and the SQL login's grants, so any exposure beyond loopback would grant open data access | Security | High | Low | `LoopbackGuard` refuses any listen URL other than `http://127.0.0.1:<port>` (verified: exit 2); writes with a foreign `Origin` get 400; keep it single-user and local | Mitigated |
| Docker base images predate the .NET 10.0.16 security release (G-11) | Security | Medium | Medium | Use the image only for trusted local evaluation, as the README states; approve the move to patched tags | Open |
| 6 npm advisories in dev-only tooling (Vite/esbuild, Vitest, tinypool) | Security | Low | Medium | None ship in `web/dist`, and the dev server binds loopback only; plan a Vite/Vitest major upgrade | Accepted |
| No CI pipeline, so regressions depend on the manual gate (`dotnet test EpiInfo.Web.sln` plus the `web/` gate needs SQL Server) | Operational | Medium | High | Add a CI workflow with a SQL Server 2022 service container, running the README Steps 2–4 and the secret/DDL scan | Open |
| Audit entries (`EpiInfo.Audit`) and errors go only to the JSON console log; there is no durable sink or retention | Operational | Medium | Medium | Redirect stdout to a managed log file or collector on the target machine; define retention | Open |
| Restricted SQL logins and Windows hosts have not been exercised (G-10, G-12, G-13) | Integration | Medium | Medium | Run the suite on Windows with link privilege and with a restricted login on a disposable instance | Open |
| Concurrent edits are last-writer-wins by design, so two simultaneous users can overwrite each other's changes | Technical | Medium | Low | Scope is single-user (AAP); `ConcurrentSaveTests` proves writes stay consistent; document the limit for operators | Accepted |

# 7. Visual Project Status

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {'pie1': '#5B39F3', 'pie2': '#FFFFFF', 'pieStrokeColor': '#B23AF2', 'pieOuterStrokeColor': '#B23AF2'}}}%%
pie title Project Hours Breakdown
    "Completed Work (726h)" : 726
    "Remaining Work (92h)" : 92
```

**Remaining work by priority (92 h)**

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {'pie1': '#B23AF2', 'pie2': '#A8FDD9', 'pie3': '#FFFFFF', 'pieStrokeColor': '#5B39F3', 'pieOuterStrokeColor': '#5B39F3'}}}%%
pie title Remaining Hours by Priority
    "High (20h)" : 20
    "Medium (55h)" : 55
    "Low (17h)" : 17
```

| Priority | Hours | Main items |
|---|---|---|
| High | 20 | Sign-off and proof for the P0 gaps G-03, G-05, G-06, G-07 and G-09; the L931 decision and design-choice review |
| Medium | 55 | User acceptance testing 16, CI 10, deployment configuration 8, Windows validation 8, restricted login 6, toolchain upgrade plan 4, base images 3 |
| Low | 17 | Missing automated tests 6, documentation refresh 3, grid overlap 2, lock recovery 2, empty PUT 1.5, focus details 1.5, `%00` response 1 |
| **Total** | **92** | |

# 8. Summary & Recommendations

The project is 88.8% complete: 726 of 818 hours. The Epi Info data-entry workflow now runs as a local web application on the unchanged SQL Server schema. Two seeded forms render from their metadata, and records can be listed, searched, found, created, validated, edited and soft-deleted with the legacy stored-data contract intact. The P1 check-code interpreter runs field events statelessly on the server. The P1 visual design, P2 launch parameters, P2 permissions and the P2 Docker image are delivered too. The code is all new (195 added files, 2 append-only edits) and leaves the legacy Epi Info 7 solution untouched.

Verification is broad, and every result was observed directly. 4,917 tests pass with none failed or skipped: 3,857 .NET, including the live SQL Server integration and scenario suites, 1,059 Vitest and 1 Playwright. Line coverage is 90.27% for Domain and 97.82% for CheckCode, against an 80% target. p95 latency is 10.7 ms for GET and 13.5 ms for POST, against targets of 300 ms and 500 ms. The secret and DDL scans report no findings. A live run exercised all 12 endpoints and drove the full browser workflow, responsive layout and keyboard paths in Chrome.

The 92 remaining hours are mostly proof and productionisation, not missing features. Six P0 gap-register entries need evidence or sign-off. G-03, G-05 and G-09 depend on metadata the seed lacks. G-06 and G-07 are history-order criteria that cannot be met retroactively. G-12 is unproven on hosts that cannot create symbolic links. A restricted SQL login (G-10) and a Windows host (G-13) were not available, and the Docker base images await a pin change (G-11). One behaviour, draft retention on background relocation, needs a product decision, as do three design choices the AAP left open. The rest are low-severity polish items, documentation accuracy and seven paths covered by no automated test.

The critical path to production runs in four steps:
- Rehearse against a copy of a real project database to close G-09, G-03 and G-05.
- Record the owner's decisions on G-06, G-07, L931 and the open design choices.
- Stand up CI with a SQL Server service container.
- Run user acceptance testing against legacy Enter on the target workstation configuration, including Windows if it is the target OS.

| Success metric | Target | Observed |
|---|---|---|
| Test pass rate | 100% | 4,917 / 4,917 |
| Domain / CheckCode line coverage | ≥ 80% (report-only) | 90.27% / 97.82% |
| GET / POST p95 latency | ≤ 300 ms / ≤ 500 ms | 10.7 ms / 13.5 ms |
| Secret and DDL scans | "no findings" | "no findings" (×3) |
| P0 gap-register entries open | 0 | 6 |

The release is ready for supervised, local, single-user use on Linux with the seeded or an equivalent database. It is not yet ready for unsupervised production use: that needs the P0 gap sign-off, CI and UAT.

# 9. Development Guide

**System prerequisites**

- Linux, macOS or Windows with `bash`. Every command below was run on Linux.
- .NET SDK 10.0.4xx. `global.json` pins `10.0.400` with `rollForward: latestPatch`; 10.0.405 was used.
- Node.js 22 (`web/package.json` `engines` is `>=22 <23`; 22.23.5 was used) with npm 11.
- Docker 24+ for a disposable SQL Server 2022 container, **or** an existing SQL Server 2022 together with `sqlcmd` 18.
- `curl`, and `git` with `core.autocrlf` set to `false` or `input`. The OpenAPI check compares LF files byte for byte.
- About 2 GiB RAM for SQL Server, and free ports for the API (default 5000) and SQL Server.

**Environment setup**

| Variable | Purpose | Example |
|---|---|---|
| `ConnectionStrings__EpiInfo` | API and test connection string. Supply it through the environment, never in a committed file | `Server=127.0.0.1,14333;Database=EpiRehearsal;User Id=sa;Password="Rehearsal!Passw0rd";TrustServerCertificate=True` |
| `SQL_HOST` / `MSSQL_SA_PASSWORD` | Fallback the tests use when the connection string is unset, and the loader's inputs | `127.0.0.1,14333` / `Rehearsal!Passw0rd` (the development value in `testdata/README.md`) |
| `Urls` | API listen URL. Only `http://127.0.0.1:<port>` is accepted | `http://127.0.0.1:5000` |
| `E2E_BASE_URL` | Origin for the Playwright smoke test | `http://127.0.0.1:5000` |
| `Database__CommandTimeoutSeconds` | SQL command timeout | `30` (default) |

Load a disposable `EpiRehearsal`. Run this from the repository root; the loader drops and recreates the database.

```bash
PW='Rehearsal!Passw0rd'; P=14333; C=epiinfo-sql
docker rm -f $C >/dev/null 2>&1 || true
docker run -d --name $C --memory 3g -e ACCEPT_EULA=Y -e "MSSQL_SA_PASSWORD=$PW" -e MSSQL_MEMORY_LIMIT_MB=2048 \
  -p 127.0.0.1:$P:1433 -v "$PWD/testdata:/testdata:ro" mcr.microsoft.com/mssql/server:2022-latest
for i in $(seq 1 90); do docker exec $C /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P "$PW" -Q 'SELECT 1' >/dev/null 2>&1 && break; sleep 2; done
docker exec -e SQL_HOST=localhost -e "MSSQL_SA_PASSWORD=$PW" $C /bin/bash /testdata/init.sh
sqlcmd -C -b -h -1 -W -s '|' -S 127.0.0.1,$P -U sa -P "$PW" -i testdata/sql/99_verify.sql \
  | awk -F'|' 'NF == 4 { n++; if ($4 != "1") { bad++; print "not ok: " $1 } } END { print n+0 " checks, " bad+0 " failing"; exit (n != 9 || bad > 0) }'
```

The last line should print `9 checks, 0 failing`. The README's "Clean-checkout sequence" offers a Docker Compose alternative that publishes port 1433.

**Dependency installation and build** (repository root)

```bash
export SQL_HOST=127.0.0.1,14333 MSSQL_SA_PASSWORD='Rehearsal!Passw0rd' E2E_BASE_URL=http://127.0.0.1:5000
dotnet build EpiInfo.Web.sln          # expect: 0 Warning(s), 0 Error(s)
dotnet test EpiInfo.Web.sln           # expect: Domain 1079, CheckCode 1356, Data 379, Api 1043 passed
cd web
npm ci
npm run lint                          # ESLint, "openapi: ... up to date", "test lists: ok"
npm run build                         # tsc --noEmit + vite build -> web/dist
npm test                              # expect: 9 files, 1059 tests passed
npx playwright install chromium
npm run e2e                           # expect: P0 SC-2 passed, P1 SC-10 passed, P1 SC-12c passed
cd ..
```

Always name the solution. The repository root also holds the legacy `Epi Info 7.sln`, so a bare `dotnet build` fails with MSB1011.

**Application startup**

```bash
export ConnectionStrings__EpiInfo='Server=127.0.0.1,14333;Database=EpiRehearsal;User Id=sa;Password="Rehearsal!Passw0rd";TrustServerCertificate=True'
Urls=http://127.0.0.1:5000 dotnet run --project src/EpiInfo.Api/EpiInfo.Api.csproj --no-launch-profile
```

- The API serves the built client from `web/dist` (so run `npm run build` first), the API under `/api`, OpenAPI at `/openapi/v1.json` and readiness at `/health`.
- To stop a backgrounded API, run `kill $(lsof -ti tcp:5000 -sTCP:LISTEN)`.
- For the development loop, keep the API running on port 5000 and run `npm run dev` in `web/`. Vite serves on 5173 and proxies `/api` and `/health` to `127.0.0.1:5000`.

**Verification steps**

```bash
curl -fsS http://127.0.0.1:5000/health                   # {"status":"healthy"}
curl -s http://127.0.0.1:5000/api/forms                  # [{"viewId":1,"name":"CaseReport","pageCount":1},{"viewId":2,"name":"FoodHistory","pageCount":2}]
curl -s http://127.0.0.1:5000/api/forms/1/records/count  # {"count":<active records>}
curl -s -o /dev/null -w "%{http_code} %{content_type}\n" http://127.0.0.1:5000/api/nope   # 404 application/problem+json
```

Then open `http://127.0.0.1:5000/` (the forms list) or `http://127.0.0.1:5000/?view=CaseReport&record=2` (CaseReport at position 2).

**Example usage**

```bash
B=http://127.0.0.1:5000/api/forms/1
curl -s -i -X POST -H 'Content-Type: application/json' -d '{"values":{"LastName":"Example","Age":42}}' $B/records   # 201 + Location
curl -s -X POST -H 'Content-Type: application/json' -d '{"values":{"Age":500}}' $B/records                    # 400 validation_failed
curl -s -X POST -H 'Content-Type: application/json' -d '{"criteria":[{"field":"LastName","value":"Example"}]}' $B/records/search
curl -s -X POST -H 'Content-Type: application/json' -d '{"event":"FieldAfter","fieldName":"Sex","values":{"Sex":"2","Pregnant":"1"}}' $B/checkcode/field-event
curl -s -o /dev/null -w "%{http_code}\n" -X DELETE $B/records/<globalRecordId>                                  # 204 (soft delete)
```

Optional reports (none of them gates the build):

```bash
dotnet test tests/EpiInfo.Domain.Tests/EpiInfo.Domain.Tests.csproj --collect:"XPlat Code Coverage"      # Domain line 90.27%
dotnet test tests/EpiInfo.CheckCode.Tests/EpiInfo.CheckCode.Tests.csproj --collect:"XPlat Code Coverage" # read package EpiInfo.CheckCode (97.82%)
(cd web && node scripts/latency-report.mjs)                                                             # isolated database only
git archive --format=tar HEAD | docker build --network host -t epiinfo-data-entry -                    # optional P2 image
docker run --rm --network host -e ConnectionStrings__EpiInfo epiinfo-data-entry
```

**Troubleshooting**

- **`MSB1011` on `dotnet build`**: name the solution, as in `dotnet build EpiInfo.Web.sln`.
- **"The listen URL was refused; the API listens only on http://127.0.0.1:<port>." (exit 2)**: set `Urls` to `http://127.0.0.1:<port>`. `0.0.0.0`, `localhost` and HTTPS are rejected.
- **`/health` returns 503 and `/api/*` returns `database_unavailable`**: `ConnectionStrings__EpiInfo` is missing or wrong, or SQL Server is down. The API starts regardless.
- **Integration tests fail with a message naming `SQL_HOST`**: no database is reachable. Integration tests fail rather than skip. Run `dotnet test EpiInfo.Web.sln --filter "Category!=Integration"` for the database-free subset.
- **`99_verify` reports failing rows after tests**: the gate is valid only straight after a load. Rerun the `init.sh` line.
- **`npm run lint` reports a stale `openapi.json` or `schema.d.ts`**: check `core.autocrlf`, then run `npm run api:generate` after API contract changes.
- **Playwright reports "already used"**: the port in `E2E_BASE_URL` is taken. The smoke test always starts its own API.
- **`docker build` stalls on package restore**: add `--network host` (needed on hosts with MTU-limited bridges).
- **`NU1008` from a legacy project**: central package management must stay limited to `src/` and `tests/`, which the `MakeRelative` rule in `Directory.Packages.props` does.

# 10. Appendices

## A. Command Reference

| Purpose | Command (repository root unless noted) |
|---|---|
| Build | `dotnet build EpiInfo.Web.sln` |
| All .NET tests (needs SQL) | `dotnet test EpiInfo.Web.sln` |
| Database-free .NET tests | `dotnet test EpiInfo.Web.sln --filter "Category!=Integration"` |
| One project or class | `dotnet test tests/EpiInfo.Data.Tests/EpiInfo.Data.Tests.csproj --filter "FullyQualifiedName~SqlIdentifierTests"` |
| Web install, lint, build, test (`web/`) | `npm ci && npm run lint && npm run build && npm test` |
| Browser smoke (`web/`) | `npx playwright install chromium && npm run e2e` |
| Regenerate OpenAPI and typed client (`web/`) | `npm run api:generate` |
| Type check (`web/`) | `npx tsc --noEmit -p tsconfig.json` |
| Run API | `Urls=http://127.0.0.1:5000 dotnet run --project src/EpiInfo.Api/EpiInfo.Api.csproj --no-launch-profile` |
| Dev server (`web/`) | `npm run dev` |
| Latency report (`web/`) | `node scripts/latency-report.mjs` |
| Secret and DDL scan | The AAP 0.9.4 script (three `git grep -P` scans; it must print "no findings" three times) |
| Reload database | `docker exec -e SQL_HOST=localhost -e MSSQL_SA_PASSWORD=... <container> /bin/bash /testdata/init.sh` |

## B. Port Reference

| Port | Use |
|---|---|
| 5000 | API and served client (default in `src/EpiInfo.Api/appsettings.json`); `E2E_BASE_URL` default |
| 5173 | Vite dev server (`npm run dev`), proxying `/api` and `/health` to 5000 |
| 1433 | SQL Server inside its container; published by the README Compose recipe |
| 14333 | Example host port for a private SQL Server container (Section 9) |
| 0 (dynamic) | `scripts/openapi.mjs` and `scripts/latency-report.mjs` start their own API on a free loopback port |

## C. Key File Locations

| Path | Contents |
|---|---|
| `EpiInfo.Web.sln` | The eight new projects |
| `src/EpiInfo.Api/Program.cs`, `ApiApplication.cs` | Host composition and middleware order |
| `src/EpiInfo.Api/Endpoints/` | Forms, Records, Search, CheckCode and Health endpoints |
| `src/EpiInfo.Api/Errors/` | Problem contract and exception mapping |
| `src/EpiInfo.Api/Hosting/` | Loopback guard, client assets, SPA fallback |
| `src/EpiInfo.Domain/` | Contracts, metadata mapping, validation, search parsing |
| `src/EpiInfo.CheckCode/` | Lexer, parser, evaluator, EPIWEEK and YEARS |
| `src/EpiInfo.Data/` | SQL Server store, readers, writer, SQL helpers |
| `web/src/state/recordSession.ts` | Client navigation and save state machine |
| `web/src/fields/fieldRegistry.ts` | The only `fieldType` switch |
| `web/openapi/openapi.json`, `web/src/api/schema.d.ts` | Committed OpenAPI document and generated types |
| `web/e2e/smoke.spec.js`, `web/e2e/support/sql-probe.cs` | Browser smoke test and read-only SQL probe |
| `docs/parity-notes.md`, `docs/parity-matrix.md` | Parity evidence, deviations and gap register |
| `testdata/` | Seed scripts, `init.sh`, `99_verify.sql`, scenarios (read-only) |

## D. Technology Versions

| Technology | Version |
|---|---|
| .NET SDK / runtime | 10.0.405 / 10.0.16 (`global.json` 10.0.400, `latestPatch`) |
| ASP.NET Core OpenAPI | 10.0.15 |
| Microsoft.Data.SqlClient / Dapper | 5.2.3 / 2.1.100 |
| xUnit / runner / Test SDK / coverlet | 2.9.3 / 2.8.2 / 17.14.2 / 6.0.4 |
| Node.js / npm | 22.23.5 / 11 |
| React / React DOM / openapi-fetch | 18.3.1 / 18.3.1 / 0.17.0 |
| TypeScript / Vite / Vitest / jsdom | 5.9.3 / 5.4.21 / 2.1.9 / 25.0.1 |
| Testing Library React / DOM | 16.3.3 / 10.4.2 |
| Playwright | 1.65.2 (Chromium) |
| ESLint / typescript-eslint / openapi-typescript | 9.39.5 / 8.75.0 / 7.13.0 |
| SQL Server | 2022 (`mcr.microsoft.com/mssql/server:2022-latest`) |
| Docker base images | `node:22`, `mcr.microsoft.com/dotnet/sdk:10.0.404-noble`, `mcr.microsoft.com/dotnet/aspnet:10.0.15-noble` |

## E. Environment Variable Reference

| Variable | Default | Notes |
|---|---|---|
| `ConnectionStrings__EpiInfo` | unset (API starts; data calls return 503) | Never commit it |
| `Urls` | `http://127.0.0.1:5000` | Only an IPv4 loopback HTTP URL is accepted |
| `Database__CommandTimeoutSeconds` | `30` | Positive 32-bit integer; any other value stops startup |
| `Client__DistPath` | `../../web/dist` (relative to `src/EpiInfo.Api`) | Built client directory |
| `SQL_HOST` | `localhost,1433` | Loader and test fallback |
| `MSSQL_SA_PASSWORD` | none | Loader and test fallback |
| `E2E_BASE_URL` | `http://localhost:5000` | `localhost` or `127.0.0.1` only |
| `TZ` (Docker) | UTC | Set it to the host zone so save stamps match `dotnet run` |

## F. Developer Tools Guide

- **OpenAPI workflow:** change an endpoint in C#, run `npm run api:generate` in `web/`, and commit `web/openapi/openapi.json` and `web/src/api/schema.d.ts`. `npm run lint` fails while either file is stale.
- **Test placement:** tests that need a database carry `Category=Integration` and run serially in one collection. They create only their own marked records.
- **Parity register:** record any behaviour difference from legacy Enter under Deviations, and any unmet criterion under Gaps, in `docs/parity-notes.md`, with a matching `docs/parity-matrix.md` row.
- **Styling:** colours come only from `web/src/styles/tokens.css` variables. `noHexLiterals.test.ts` and `contrast.test.ts` enforce this.
- **Seed data:** never edit `testdata/**`. Reload the database instead.

## G. Glossary

| Term | Meaning |
|---|---|
| `EpiRehearsal` | The seeded SQL Server database holding the CaseReport and FoodHistory forms |
| Check code | Epi Info's form scripting language; the subset here runs on field Before, After and Click |
| `RecStatus` | Record status column: 1 active, 0 soft-deleted |
| `GlobalRecordId` / `UniqueKey` | Record GUID / ordering key used for positions |
| P0 / P1 / P2 | Delivery tiers: core workflow / check code and design / optional extras |
| SC-n | Numbered success criteria from the plan (SC-1 to SC-12) |
| G-nn | Entry in the gap register in `docs/parity-notes.md` |
| M-nn | Row of `docs/parity-matrix.md` |
| Problem details | RFC 7807 `application/problem+json` error body with a `code` member |
