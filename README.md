# Epi-Info-Community-Edition

**Epi Info™ for Windows Download**
https://www.cdc.gov/epiinfo/pc.html

Epi Info™ is a public domain suite of interoperable software tools designed for the global community of public health practitioners and researchers. It provides for easy data entry form and database construction, a customized data entry experience, and data analyses with epidemiologic statistics, maps, and graphs for public health professionals who may lack an information technology background.  

The collection of software tools comprising Epi Info™ Desktop equips public health professionals with a wide range of capabilities. These include the ability to: 

- **Conduct Epidemiologic Analysis:** Transform data and perform many types of statistical analyses. Create 2x2 tables and matched-pair case-control studies. Use the new Visual Dashboard feature for regression analysis. Create informative charts using robust chart building capabilities. 

- **Create Forms and Enter Data:** Quickly create questionnaires and data entry forms. Epi Info Desktop will automatically create a database on the basis of a questionnaire designed in the Form Designer module or from an existing data dictionary. Users can enter new data, modify existing data, or search for records. 

- **Generate Maps:** Construct display-quality geographic maps showing data collected using Epi Info Desktop, or display data stored in a variety of other file formats and database systems. More readily identify clusters and trends. Incorporate additional layers to show how data points are related. 

- **Design Custom Solutions:** Leverage Epi Info Desktop’s application programming interface to create custom public health informatics solutions. 

- **Seamless Integration:** Forms and data can easily be shared between Epi Info Desktop and web/cloud products: Epi Info Web Survey, Epi Info Web Analysis and Visualization, and Epi Info Cloud Data Capture as well as with Android and iOS mobile applications. 

Epi Info™ covers the four major functions needed to mitigate a disease outbreak in real time. First, clinical and historical information must be collected from individuals in the affected area as accurately and quickly as possible. This requires an interview questionnaire to systematically collect the data while ensuring the highest possible quality; the Form Designer module supports this function. The Form Designer allows the user to drag and drop different data collection widgets—such as selection menus, check boxes, and text-entry fields—onto a canvas and associate the data collected with variables stored in a database. A system of "check codes" allows the Form Designer to perform logical or mathematical tests to validate the data and disable fields rendered inapplicable by previously entered data. The forms are flexible; new questions can be added during data collection, allowing epidemiologists to pursue new leads in the dynamic environment of a public health emergency. The Enter Data module supports data entry by using the questionnaires developed in Form Designer to prompt the subject and interviewer for specific data. The systematic collection of data makes it possible for the epidemiologist to analyze those data immediately, in contrast to the unstructured interview in which notes need to be collected and interpreted after the fact. 
 

There are two analytical modules in Epi Info™, Classic Analysis and the Visual Dashboard. These offer similar tools but differ in how they are configured and how results are presented. Visual Dashboard is the newest analysis module and has the most up-to-date and user-friendly interface. It allows the user to select standard statistical tests and specialized epidemiological tools from a menu and configure them using a graphical interface. Once the input data are defined, the tool's output, typically in the form of a graph or chart, is dropped onto a canvas. This process can be repeated with as many analyses as needed, turning the canvas into an analytical "dashboard" that is updated every time new data are entered into the system. 

The Map module complements the data collection and analytical modules by allowing the user to plot location data on geographic information system (GIS) base maps or shape files. The locations of individuals can be colored or filtered based on other data such as clinical presentation or risk factors.  Maps can be zoomed in and out and overlaid with demographic data and other reference content. The ability to rapidly create views on the distribution of cases in relation to other factors allows an intuitive exploration of data that can then be used to propose testable hypotheses, shaving weeks or months off the hunt for the source of the outbreak.  This savings of time and effort can not only reduce the financial cost of mitigation efforts, but it can also reduce morbidity and mortality. 

## Data Entry web application

The Windows Forms data entry workflow (`Epi.Windows.Enter`) is re-implemented as a web application: a React 18 + TypeScript client in `web/`, an ASP.NET Core Web API on .NET 10 in `src/EpiInfo.Api` (with `src/EpiInfo.Domain`, `src/EpiInfo.Data` and `src/EpiInfo.CheckCode`) and their tests in `tests/`, over the SQL Server 2022 database `EpiRehearsal` defined in `testdata/`. The solution-wide .NET commands (`dotnet build` and `dotnet test`) target `EpiInfo.Web.sln`, which contains only the eight new projects. The legacy `Epi Info 7.sln` is unchanged, and none of the commands below builds it. Known gaps and deliberate deviations from the legacy application are recorded in `docs/parity-notes.md`.

### Prerequisites

- `bash`.
- Docker with Compose v2, **or** a SQL Server 2022 reachable as `SQL_HOST` with `sqlcmd` on the path.
- .NET SDK 10.0.4xx. `global.json` pins `10.0.400` with `rollForward: latestPatch`, which selects the newest installed 10.0.4xx patch and never leaves the 10.0.4xx band. On a clean machine, install it with the [dotnet-install script](https://learn.microsoft.com/dotnet/core/tools/dotnet-install-script): `./dotnet-install.sh --channel 10.0.4xx` (`./dotnet-install.ps1 -Channel 10.0.4xx` on Windows).
- Node.js 22.
- `curl`.
- A checkout without line-ending conversion (`core.autocrlf` set to `false` or `input`). `web/openapi/openapi.json` and `web/src/api/schema.d.ts` are committed with LF line endings, and `npm run lint` compares them byte for byte against freshly generated files. Clone with `git clone -c core.autocrlf=false <repository URL>`. To repair an existing checkout, save any local edits to those two files first, then run from the repository root:

  ```bash
  git config core.autocrlf false
  rm web/openapi/openapi.json web/src/api/schema.d.ts && git checkout -- web/openapi/openapi.json web/src/api/schema.d.ts
  ```

The smoke test needs the port selected by `E2E_BASE_URL` to be free (5000 by default). Step 5 and the start under "To use the application" both need port 5000 to be free.

### Environment variables

| Variable | Purpose | Default |
|---|---|---|
| `ConnectionStrings__EpiInfo` | Connection string for the API and tests (configuration key `ConnectionStrings:EpiInfo`). Supply it through the environment, never in a committed file. If the setting is missing or blank, the API still starts and logs a warning; data endpoints and `/health` return 503. Integration tests and the smoke test reject an empty or whitespace-only value without falling back. Unset it (`unset ConnectionStrings__EpiInfo`) to use `SQL_HOST` and `MSSQL_SA_PASSWORD` in those tests. | none |
| `Database__CommandTimeoutSeconds` | SQL command timeout in seconds (configuration key `Database:CommandTimeoutSeconds`). Must be a positive 32-bit integer (`1`–`2147483647`); any other nonblank value prevents startup. It also caps SqlClient's `Connect Timeout` (15 seconds by default), which is used to open connections and for transaction lifecycle operations. A `Connect Timeout` of `0` is rejected before a connection is opened. | `30` when unset or blank |
| `SQL_HOST` | SQL Server data source used by `testdata/init.sh`, and by the tests when `ConnectionStrings__EpiInfo` is unset. | `localhost,1433` (`init.sh` itself defaults to `localhost`, the same server on the default port) |
| `MSSQL_SA_PASSWORD` | Password for the `sa` login used by `testdata/init.sh`. Integration and smoke tests use it with `SQL_HOST` to build the fixture connection string only when `ConnectionStrings__EpiInfo` is unset. | The [fixture development value](testdata/README.md#quick-start) for both Compose services (`sqlserver` and `db-init`) when unset or empty. No default for direct loading or the test fallback; set it explicitly in those cases. |
| `E2E_BASE_URL` | Playwright smoke test origin: `http://localhost` or `http://127.0.0.1` (case-insensitive), with an optional port (1–65535, no leading zeros; omitted means 80) and an optional single trailing slash. No credentials, other paths, query, or fragment. | `http://localhost:5000` when unset or empty |
| `Client__DistPath` | Directory of the built client that the API serves (configuration key `Client:DistPath`). | `../../web/dist`, relative to `src/EpiInfo.Api` |

The API accepts exactly one plain-HTTP listen URL, `http://127.0.0.1:<port>`, with an explicit port from 0 to 65535 (`0` selects a dynamic port) and no suffix except an optional trailing `/`. The default is `http://127.0.0.1:5000` in `src/EpiInfo.Api/appsettings.json`; override it with the unprefixed `Urls=http://127.0.0.1:<port>` setting, not `ASPNETCORE_URLS`. For startup, `Kestrel:Endpoints` must be absent, and `HTTP_PORTS` and `HTTPS_PORTS` (including their `ASPNETCORE_` and `DOTNET_` forms) must be unset or exactly empty; whitespace is refused. Separately, the HTTP `Host` header must name `127.0.0.1` or `localhost`, ignoring case and port. Other host names return a 400 problem with key `Host`, or a 503 unhealthy response on `/health`. For `POST`, `PUT` and `DELETE` requests matched to an API endpoint, a supplied `Origin` header must contain a single origin: `http://127.0.0.1`, `http://localhost` or `http://[::1]`, ignoring case in the host name and allowing any valid port or no port. Other `Origin` values return a 400 problem with key `Origin`; requests without the header, such as those from command-line clients, are unaffected by this check. The Vite development proxy and Step 5 still target port 5000 if you choose another API port.

### Clean-checkout sequence

Read [`testdata/README.md`](testdata/README.md) before choosing either Step 1 database path.

Run only the numbered steps in order, in one `bash` shell that starts and ends at the repository root: choose one Step 1 block (the existing-server block replaces the Compose block), then run the Steps 2 to 4 block and all three Step 5 blocks (preparation, start/health/stop, and cleanup). Blocks marked optional are not part of the sequence; use each only in place of the indicated command in the existing-server Step 1 block. Step 1 runs `set -euo pipefail`, so every command must exit 0 and the first failure stops the sequence. The commands name `EpiInfo.Web.sln` because the root also holds `Epi Info 7.sln`, so a bare `dotnet build` fails with MSB1011.

> **Warning:** the loader drops and recreates `EpiRehearsal` on the selected server (`testdata/sql/00_create_database.sql`). Point it only at a server where that database may be destroyed.

**Step 1, database (Docker Compose):**

> **Warning:** This Compose recipe publishes SQL Server on host TCP port 1433 on all interfaces
> and uses the public development `sa` password. The API's loopback binding does not protect this port.
> Use this recipe only on an isolated, trusted host or with a firewall that blocks inbound TCP 1433.
> Otherwise, use the existing-server option below with an appropriately secured SQL Server instance.

```bash
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
export MSSQL_SA_PASSWORD='Rehearsal!Passw0rd'
docker compose -f testdata/docker-compose.yml up -d --wait sqlserver
docker compose -f testdata/docker-compose.yml run --rm -T db-init
docker compose -f testdata/docker-compose.yml run --rm -T --entrypoint /opt/mssql-tools18/bin/sqlcmd db-init \
  -C -b -h -1 -W -s '|' -S sqlserver -U sa -P "$MSSQL_SA_PASSWORD" -i /testdata/sql/99_verify.sql \
  | awk -F'|' 'NF == 4 { n++; if ($4 != "1") { bad++; print "not ok: " $1 } } END { print n+0 " checks, " bad+0 " failing"; exit (n != 9 || bad > 0) }'
cs_quote() { local v=${1//\"/\"\"}; printf '"%s"' "$v"; }
sa_pw_quoted=$(cs_quote "$MSSQL_SA_PASSWORD")
export ConnectionStrings__EpiInfo="Server=localhost,1433;Database=EpiRehearsal;User Id=sa;Password=${sa_pw_quoted};TrustServerCertificate=True"
```

The value exported as `MSSQL_SA_PASSWORD` is the development value of `testdata/README.md`, and the connection string has that file's form.

**Step 1, database (existing SQL Server 2022)**, which replaces the Compose block:

> **Warning:** Use this rehearsal procedure only with an isolated, trusted SQL Server 2022 reached over loopback or a trusted isolated network. Use a disposable `sa` password set for that server, never a production credential. `testdata/init.sh` passes the password to `sqlcmd` with `-P` for every script, and the verification command below does the same. Other local users can read the password from the process list, and typing it into the `export` line can save it in shell history.
>
> The `sqlcmd -C` option in the loader and verifier and `TrustServerCertificate=True` in the connection string skip server certificate verification. These are fixture settings for the rehearsal database described in `testdata/README.md`, valid only over loopback or a trusted isolated network.

```bash
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
export MSSQL_SA_PASSWORD='<password of the sa login>'
export SQL_HOST='<host>,<port>'
testdata/init.sh
sqlcmd -C -b -h -1 -W -s '|' -S "$SQL_HOST" -U sa -P "$MSSQL_SA_PASSWORD" -i testdata/sql/99_verify.sql \
  | awk -F'|' 'NF == 4 { n++; if ($4 != "1") { bad++; print "not ok: " $1 } } END { print n+0 " checks, " bad+0 " failing"; exit (n != 9 || bad > 0) }'
cs_quote() { local v=${1//\"/\"\"}; printf '"%s"' "$v"; }
sa_pw_quoted=$(cs_quote "$MSSQL_SA_PASSWORD")
export ConnectionStrings__EpiInfo="Server=${SQL_HOST};Database=EpiRehearsal;User Id=sa;Password=${sa_pw_quoted};TrustServerCertificate=True"
```

**Optional, instead of the `MSSQL_SA_PASSWORD` export in the existing-server Step 1 block.** Use this silent prompt in an interactive Bash shell to keep the password out of shell history:

```bash
IFS= read -rsp 'Password for sa: ' MSSQL_SA_PASSWORD
printf '\n'
export MSSQL_SA_PASSWORD
```

**Optional, instead of the `sqlcmd` verification pipeline in the existing-server Step 1 block.** Use `SQLCMDPASSWORD` to keep the password out of the verification command's arguments:

```bash
SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" sqlcmd -C -b -h -1 -W -s '|' -S "$SQL_HOST" -U sa -i testdata/sql/99_verify.sql \
  | awk -F'|' 'NF == 4 { n++; if ($4 != "1") { bad++; print "not ok: " $1 } } END { print n+0 " checks, " bad+0 " failing"; exit (n != 9 || bad > 0) }'
```

Without `-P`, `sqlcmd` reads `SQLCMDPASSWORD` from its environment instead of its command line. Other unprivileged accounts on Linux cannot read that environment, but the account running the process and root can. This replacement only affects verification: the loader always passes `-P`, so it still needs a disposable password.

**Verified TLS for direct connections.** The loader always uses `-C`. For a rehearsal server outside the trusted isolated network, run the loader on the SQL Server host over loopback, or forward a local `127.0.0.1` port to loopback on that host over SSH with a verified host key. For the tunnel, set `SQL_HOST` to `127.0.0.1,<port>`, where `<port>` is the local forwarding port. Do not run the loader against a direct connection outside the trusted network.

For direct verification immediately after loading, set `SQL_HOST` to the direct SQL endpoint and omit `-C` from the `SQLCMDPASSWORD` command above. ODBC `sqlcmd` 18.7 encrypts the connection and verifies the certificate chain and host name by default. If the host in `SQL_HOST` does not match the certificate name, pass the expected name with `-F '<host name in the certificate>'`. Use `-Ns` to require strict TDS 8.0 encryption only if the server is configured with a certificate for strict connections; otherwise, use the default verified `sqlcmd` connection without `-C`. The certificate's issuing CA must be trusted by the client's OS trust store.

**Optional, instead of the `ConnectionStrings__EpiInfo` export in the existing-server Step 1 block.** For direct API access, use this export without `TrustServerCertificate`. If you loaded the database from another shell, run the password prompt and the `cs_quote` and `sa_pw_quoted` lines in the client shell first:

```bash
export ConnectionStrings__EpiInfo="Server=${SQL_HOST};Database=EpiRehearsal;User Id=sa;Password=${sa_pw_quoted};Encrypt=True;HostNameInCertificate=<host name in the certificate>"
```

Set `HostNameInCertificate` to the expected name, or omit it if the host in `SQL_HOST` already matches. Use `Encrypt=Strict` with SQL Server 2022 to require TDS 8.0 only if the server is configured with a certificate for strict connections; otherwise, use the verified `Encrypt=True` configuration above. Keep the verified `ConnectionStrings__EpiInfo` exported for the integration tests, smoke test, and latency report: they use it when set, but the `SQL_HOST` and `MSSQL_SA_PASSWORD` fallback always sets `TrustServerCertificate=True`.

**Steps 2 to 4, build, tests, client and smoke test** (same shell):

```bash
dotnet build EpiInfo.Web.sln
dotnet test EpiInfo.Web.sln
cd web
npm ci
npm run lint
npm run build
npm test
npx playwright install chromium
npm run e2e
cd ..
```

**Step 5, documented start** (same shell). Create a private log directory before starting the API so the log is not written to a predictable shared path. If you set `TMPDIR`, use an absolute path to a private directory you own or a system-managed sticky directory such as `/tmp`.

```bash
step5_umask=$(umask)
step5_tmpdir_set=${TMPDIR+x}
step5_tmpdir=${TMPDIR-}
umask 077
step5_dir=$(mktemp -d -- "${TMPDIR:-/tmp}/epiinfo-step5.XXXXXXXXXX")
trap 'if [ -f "$step5_dir/epiinfo-api.log" ]; then cat -- "$step5_dir/epiinfo-api.log" >&2 || true; fi; rm -rf -- "$step5_dir"' ERR
chmod -- u=rwx,go=,g-s "$step5_dir"
export TMPDIR="$step5_dir"
printf 'Step 5 log: %s\n' "$TMPDIR/epiinfo-api.log"
```

Start the API, check that `/health` reports healthy, and stop it:

```bash
dotnet run --project src/EpiInfo.Api/EpiInfo.Api.csproj --no-build --no-launch-profile > "${TMPDIR:-/tmp}/epiinfo-api.log" 2>&1 &
API_PID=$!
trap 'kill "$API_PID" 2>/dev/null || true' EXIT
ready=0; for i in $(seq 1 60); do curl -fsS http://127.0.0.1:5000/health > /dev/null 2>&1 && { ready=1; break; }; sleep 2; done
test "$ready" = 1
curl -fsS http://127.0.0.1:5000/health | grep -q '"healthy"'
kill "$API_PID"; wait "$API_PID" || true
```

Once the block succeeds, disarm the cleanup trap so it cannot signal a reused PID, remove the private directory, and restore `TMPDIR` and the umask:

```bash
trap - EXIT
trap - ERR
rm -rf -- "$step5_dir"
if [ "$step5_tmpdir_set" = x ]; then
  export TMPDIR="$step5_tmpdir"
else
  unset TMPDIR
fi
umask "$step5_umask"
```

If startup or a health check fails, the `ERR` trap prints the API log to stderr if it exists and removes the private directory; Step 1's `set -e` exits the shell, and the `EXIT` trap stops the API if it is still running.

To use the application, start the API with `dotnet run --project src/EpiInfo.Api/EpiInfo.Api.csproj --no-launch-profile` and open `http://127.0.0.1:5000`. `dotnet run --project` makes `src/EpiInfo.Api` the content root, so `appsettings.json` and the default `Client:DistPath` resolve, and the API serves the client that `npm run build` wrote to `web/dist`.

- Open **CaseReport** or **FoodHistory** from **Forms**. Each page has a tab and renders from the form's metadata.
- Use **First record**, **Previous record**, **Next record**, **Last record**, or enter a position in **Go to record** and select **Go**. The display shows `[n] of N`. Edit a record and select **Save**, or select **New** to start a record.
- In **Records**, use **Search records** to filter the grid and **Open** to load a row. Deleted records are hidden by default; turn on **Show deleted records** to include them. Use **Find** to search by field values.
- Select **Delete** and confirm in **Delete record** to soft-delete (`RecStatus = 0`). A deleted record opens read-only with a **Deleted** badge and **Save** and **Delete** disabled.
- The API's check-code interpreter computes effects on field focus, loss of focus after successful validation, and supported clicks. The editor enables or disables fields, clears or assigns values, and shows dialogs as directed. Loading a record does not run check code.
- If the SQL login lacks `INSERT` on the form's tables, **New** and **Save** for new records are disabled. Without `UPDATE`, **Save** for existing records and **Delete** are disabled.
- Open `http://127.0.0.1:5000/?view=CaseReport&record=2` to open CaseReport at position 2. `view` is the form name and `record` is the 1-based position. An unknown `view` shows **Forms**; `project` and `title` are ignored. The API serves its OpenAPI document at `/openapi/v1.json`.

Notes:

- The `99_verify` gate fails unless all nine rows show `ok = 1`. It is valid only directly after a load, because the records the tests create raise the totals it checks, so rerunning the sequence reruns the loader first. Reset the database with `docker compose -f testdata/docker-compose.yml run --rm -T db-init`, or with `testdata/init.sh`.
- `cs_quote` encloses the password in double quotes and doubles each embedded double quote, the form `SqlConnectionStringBuilder` writes, so `;`, `'` and `"` in the password are taken literally; `sa_pw_quoted` holds the quoted value so `Password=${sa_pw_quoted}` expands only a shell variable, with no password text in the export.
- On a Linux host without the browser's system libraries, run `npx playwright install --with-deps chromium` as root instead of the plain install.
- `npm run e2e` starts the API itself (`dotnet run --project ../src/EpiInfo.Api/EpiInfo.Api.csproj --no-launch-profile`) only with a valid `E2E_BASE_URL` and a resolved connection string. Otherwise the smoke test reports a configuration error without starting the API. The API serves the built `web/dist` (run `npm run build` first) on `127.0.0.1` at the selected port; the run fails if that port is already in use. Playwright polls `/health` for SQL Server connectivity. HTTP 200 marks readiness; an unusable connection yields 503 instead, and the run times out waiting for readiness.
- The tests that need no database run with `dotnet test EpiInfo.Web.sln --filter "Category!=Integration"`. Integration tests fail, never skip, when the database is unreachable, and their message names `SQL_HOST`.
- The SQL fault-injection proxy used by `CommandTimeoutTests`, `HealthTests` and `TransactionalSaveTests` needs a TCP endpoint for the configured data source. Use `host,port` in the connection string (or in `SQL_HOST` when using the fallback); an explicit port is recommended and required behind port mapping or NAT. Without a port, the default instance uses 1433. For a named instance, the configured login reads its own connection's local TCP port over a forced TCP connection, with no additional server permissions. `(localdb)`, non-TCP data sources, and named instances whose port cannot be resolved fail with `The test proxy could not resolve a SQL Server TCP endpoint (SQL_HOST=<host label>).`

### Optional reports

Neither report is part of the clean-checkout sequence or gates the build.

**Line coverage:** run from the repository root; neither project needs a database.

```bash
dotnet test tests/EpiInfo.Domain.Tests/EpiInfo.Domain.Tests.csproj --collect:"XPlat Code Coverage"
dotnet test tests/EpiInfo.CheckCode.Tests/EpiInfo.CheckCode.Tests.csproj --collect:"XPlat Code Coverage"
```

`coverlet.collector` writes `TestResults/<run-id>/coverage.cobertura.xml` under each test project by default (ignored by Git). Compare the `EpiInfo.Domain` and `EpiInfo.CheckCode` line rates with the 80% target; the target is not enforced.

**Latency (SC-11):** use a writable, isolated `EpiRehearsal` database, never a shared instance. After Step 1, run `node scripts/latency-report.mjs` from `web/` with no arguments. Use the connection settings from Step 1: `ConnectionStrings__EpiInfo`, or, if unset, `MSSQL_SA_PASSWORD` with optional `SQL_HOST`.

The script checks the database identity with `e2e/support/sql-probe.cs`, then starts its own API on a free `127.0.0.1` port. It times 100 sequential `GET /api/forms/{viewId}/records/at/{position}` requests across active CaseReport records, then 100 sequential `POST /api/forms/{viewId}/records` saves marked `perf-<guid>`. It prints two JSON lines (p95 targets: 300 ms for reads, 500 ms for saves) or `not measured`, and exits 0 in either case.

Cleanup is best-effort: it normally soft-deletes the sample records, leaving `RecStatus = 0` rows that raise the `99_verify` totals. If any deletes or saves remain unconfirmed, the script reports `cleanup incomplete` on stderr; active `perf-` records can remain. Exit 0 does not confirm cleanup. Either way, rerun the loader before the `99_verify` gate.

### Development loop

This is not part of the clean-checkout sequence. With `ConnectionStrings__EpiInfo` exported, run `dotnet run --project src/EpiInfo.Api/EpiInfo.Api.csproj` at the repository root and, in a second shell, `npm run dev` in `web/`. Vite serves on its default port (5173) and proxies `/api` and the exact `/health` path to `http://127.0.0.1:5000`; the client calls relative `/api/...` URLs and `/health`. After an API contract change, run `npm run api:generate` in `web/` to regenerate the committed `web/openapi/openapi.json` and `web/src/api/schema.d.ts`.
The development and preview servers bind to `127.0.0.1` by default without changing Vite's default ports; only `--host 127.0.0.1` or `--host ::1` is accepted, and any other `--host`, `server.host` or `preview.host` value (including `localhost`) stops startup before listening; requests get HTTP 403 before proxying if the peer is not on loopback or the `Host` header does not name `localhost`, `127.0.0.1` or `[::1]`.

In `web/`, `npm run lint` runs three stages in order and stops at the first failure:

1. **ESLint** (`eslint .`) reports rule violations by file, line and rule. It uses typescript-eslint with `@typescript-eslint/no-explicit-any` as an error and ignores `dist/`, `openapi/`, `src/api/schema.d.ts`, `playwright-report/`, `test-results/` and `blob-report/`.
2. **OpenAPI freshness** (`node scripts/openapi.mjs check`) uses the same process as `npm run api:generate`: the local .NET SDK builds `src/EpiInfo.Api`, then the script briefly starts it on a system-assigned `127.0.0.1` port and fetches `/openapi/v1.json`. Neither command needs SQL Server or a connection string. The check regenerates both files in a temporary directory and compares them byte for byte with the files in the current checkout. Commit regenerated files to update the copies in Git. `stale:` names each stale file; run `npm run api:generate` to update them.
3. **Test discovery** (`node scripts/test-lists.mjs`) runs `vitest list --filesOnly` and `playwright test --list` without starting a server or browser; it needs no API or database. Vitest must list at least one test file and only files matching `src/**/*.test.ts(x)`, never files under `e2e/`. Playwright must list exactly one test in `e2e/smoke.spec.js`. The script reports violations followed by `test lists: FAILED`.

### Docker image (optional)

> **Warning:** The pinned base images `mcr.microsoft.com/dotnet/sdk:10.0.404-noble`
> and `mcr.microsoft.com/dotnet/aspnet:10.0.15-noble` predate Microsoft's [.NET 10.0.16 / SDK 10.0.405 security release](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.16/10.0.16.md)
> (CVE-2026-136567, CVE-2026-136570, CVE-2026-133296, CVE-2026-136581).
> Use this image only for local, trusted evaluation on a single host. Do not push it to a registry,
> share, deploy or distribute it, or run it where other users or networks can reach it.
>
> For any other use, follow Step 5 and "To use the application" in the [clean-checkout sequence](#clean-checkout-sequence):
> run the API with `dotnet run` on a host with .NET SDK 10.0.405 or later in the 10.0.4xx band
> and .NET and ASP.NET Core runtimes 10.0.16 or later. Moving the image to patched tags requires
> changing the project's pinned versions; see [G-11](docs/parity-notes.md#gaps).

The image holds the API and the built client. It is built from the committed tree only: `git archive` sends `HEAD`, so local `bin/`, `obj/`, `node_modules/` and `dist/` never enter it, and uncommitted changes are not included. With `ConnectionStrings__EpiInfo` exported as in step 1:

```bash
git archive --format=tar HEAD | docker build -t epiinfo-data-entry -
docker run --rm --network host \
  -e TZ="$(readlink /etc/localtime | sed 's|.*/zoneinfo/*||')" \
  -e ConnectionStrings__EpiInfo epiinfo-data-entry
```

Passing `-e ConnectionStrings__EpiInfo` by name keeps the value off the Docker command line, but anyone who can run `docker inspect` on the container can still read it.

The API uses its local time (`DateTime.Now`) for save stamps; the image defaults to UTC, so the command sets `TZ` from the host's `/etc/localtime` symlink to match stamps from `dotnet run` on that host. If `/etc/localtime` is not a symlink into a `zoneinfo` directory, pass an IANA name instead (for example, `-e TZ=Europe/Berlin`); without `TZ` the stamps are UTC, and mounting the host's `/etc/localtime` does not change the zone .NET uses in this image.

The image keeps the `127.0.0.1:5000` binding, so it needs host networking: Docker Engine on Linux, or Docker Desktop 4.34 or later with host networking enabled. Then open `http://127.0.0.1:5000`.
