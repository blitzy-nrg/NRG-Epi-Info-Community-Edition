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

The Windows Forms data entry workflow (`Epi.Windows.Enter`) is re-implemented as a web application: a React 18 + TypeScript client in `web/`, an ASP.NET Core Web API on .NET 10 in `src/EpiInfo.Api` (with `src/EpiInfo.Domain`, `src/EpiInfo.Data` and `src/EpiInfo.CheckCode`) and their tests in `tests/`, over the SQL Server 2022 database `EpiRehearsal` defined in `testdata/`. It is built only through `EpiInfo.Web.sln`; the legacy `Epi Info 7.sln` is unchanged, and none of the commands below builds it. Known gaps and deliberate deviations from the legacy application are recorded in `docs/parity-notes.md`.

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

Port 5000 must be free before the smoke test and the documented start.

### Environment variables

| Variable | Purpose | Default |
|---|---|---|
| `ConnectionStrings__EpiInfo` | Connection string read by the API and the tests (configuration key `ConnectionStrings:EpiInfo`). It is never committed; supply it through the environment. Without it the API still starts and logs a warning, and every data endpoint and `/health` return 503. | none |
| `Database__CommandTimeoutSeconds` | SQL command timeout in seconds (configuration key `Database:CommandTimeoutSeconds`). | `30` |
| `SQL_HOST` | SQL Server data source used by `testdata/init.sh`, and by the tests when `ConnectionStrings__EpiInfo` is unset. | `localhost,1433` (`init.sh` itself defaults to `localhost`, the same server on the default port) |
| `MSSQL_SA_PASSWORD` | Secret of the `sa` login for the loader, and for the tests when `ConnectionStrings__EpiInfo` is unset; the tests then build the `testdata/README.md` form of the connection string from it and `SQL_HOST`. | none |
| `E2E_BASE_URL` | Base URL of the Playwright smoke test. Its host must be `localhost` or `127.0.0.1`. | `http://localhost:5000` |
| `Client__DistPath` | Directory of the built client that the API serves (configuration key `Client:DistPath`). | `../../web/dist`, relative to `src/EpiInfo.Api` |

The API listens only on `http://127.0.0.1:5000`, set in `src/EpiInfo.Api/appsettings.json`. It refuses to start with any other binding: a URL whose host is not `127.0.0.1`, a `Kestrel:Endpoints` section, or any `HTTP_PORTS` or `HTTPS_PORTS` value (including the `ASPNETCORE_` and `DOTNET_` forms). Another loopback port is chosen with `Urls=http://127.0.0.1:<port>`.

### Clean-checkout sequence

Read [`testdata/README.md`](testdata/README.md) before choosing either Step 1 database path.

Run the blocks below in order, in one `bash` shell that starts and ends at the repository root. Step 1 runs `set -euo pipefail`, so every command must exit 0 and the first failure stops the sequence. The commands name `EpiInfo.Web.sln` because the root also holds `Epi Info 7.sln`, so a bare `dotnet build` fails with MSB1011.

> **Warning:** the loader drops and recreates `EpiRehearsal` on the selected server (`testdata/sql/00_create_database.sql`). Point it only at a server where that database may be destroyed.

**Step 1, database (Docker Compose):**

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

**Step 5, documented start** (same shell). The API is started as a user starts it, polled until `/health` answers, checked to report healthy, and stopped, also when the check fails:

```bash
dotnet run --project src/EpiInfo.Api/EpiInfo.Api.csproj --no-build --no-launch-profile > "${TMPDIR:-/tmp}/epiinfo-api.log" 2>&1 &
API_PID=$!
trap 'kill "$API_PID" 2>/dev/null || true' EXIT
ready=0; for i in $(seq 1 60); do curl -fsS http://127.0.0.1:5000/health > /dev/null 2>&1 && { ready=1; break; }; sleep 2; done
test "$ready" = 1
curl -fsS http://127.0.0.1:5000/health | grep -q '"healthy"'
kill "$API_PID"; wait "$API_PID" || true
```

To use the application afterwards, start the API with `dotnet run --project src/EpiInfo.Api/EpiInfo.Api.csproj --no-launch-profile` and open `http://127.0.0.1:5000`. `dotnet run --project` makes `src/EpiInfo.Api` the content root, so `appsettings.json` and the default `Client:DistPath` resolve, and the API serves the client that `npm run build` wrote to `web/dist`.

Notes:

- The `99_verify` gate fails unless all nine rows show `ok = 1`. It is valid only directly after a load, because the records the tests create raise the totals it checks, so rerunning the sequence reruns the loader first. Reset the database with `docker compose -f testdata/docker-compose.yml run --rm -T db-init`, or with `testdata/init.sh`.
- `cs_quote` encloses the password in double quotes and doubles each embedded double quote, the form `SqlConnectionStringBuilder` writes, so `;`, `'` and `"` in the password are taken literally; `sa_pw_quoted` holds the quoted value so `Password=${sa_pw_quoted}` expands only a shell variable, with no password text in the export.
- On a Linux host without the browser's system libraries, run `npx playwright install --with-deps chromium` as root instead of the plain install.
- `npm run e2e` starts the API itself (`dotnet run --project ../src/EpiInfo.Api/EpiInfo.Api.csproj --no-launch-profile`) with `ConnectionStrings__EpiInfo` on the port of `E2E_BASE_URL`, serves the built `web/dist` (so `npm run build` comes first), and fails if that port is already in use.
- The tests that need no database run with `dotnet test EpiInfo.Web.sln --filter "Category!=Integration"`. Integration tests fail, never skip, when the database is unreachable, and their message names `SQL_HOST`.
- The SQL fault-injection proxy used by `CommandTimeoutTests`, `HealthTests` and `TransactionalSaveTests` needs a TCP endpoint for the configured data source. Use `host,port` in the connection string (or in `SQL_HOST` when using the fallback); an explicit port is recommended and required behind port mapping or NAT. Without a port, the default instance uses 1433. For a named instance, the configured login reads its own connection's local TCP port over a forced TCP connection, with no additional server permissions. `(localdb)`, non-TCP data sources, and named instances whose port cannot be resolved fail with `The test proxy could not resolve a SQL Server TCP endpoint (SQL_HOST=<host label>).`

### Development loop

This is not part of the clean-checkout sequence. With `ConnectionStrings__EpiInfo` exported, run `dotnet run --project src/EpiInfo.Api/EpiInfo.Api.csproj` at the repository root and, in a second shell, `npm run dev` in `web/`. Vite serves on its default port (5173) and proxies `/api` and the exact `/health` path to `http://127.0.0.1:5000`; the client calls relative `/api/...` URLs and `/health`. After an API contract change, run `npm run api:generate` in `web/` to regenerate the committed `web/openapi/openapi.json` and `web/src/api/schema.d.ts`; it needs no database. `npm run lint` fails when either file is stale.

### Docker image (optional)

The image holds the API and the built client. It is built from the committed tree only: `git archive` sends `HEAD`, so local `bin/`, `obj/`, `node_modules/` and `dist/` never enter it, and uncommitted changes are not included. With `ConnectionStrings__EpiInfo` exported as in step 1:

```bash
git archive --format=tar HEAD | docker build -t epiinfo-data-entry -
docker run --rm --network host \
  -e TZ="$(readlink /etc/localtime | sed 's|.*/zoneinfo/*||')" \
  -e ConnectionStrings__EpiInfo="$ConnectionStrings__EpiInfo" epiinfo-data-entry
```

The API uses its local time (`DateTime.Now`) for save stamps; the image defaults to UTC, so the command sets `TZ` from the host's `/etc/localtime` symlink to match stamps from `dotnet run` on that host. If `/etc/localtime` is not a symlink into a `zoneinfo` directory, pass an IANA name instead (for example, `-e TZ=Europe/Berlin`); without `TZ` the stamps are UTC, and mounting the host's `/etc/localtime` does not change the zone .NET uses in this image.

The image keeps the `127.0.0.1:5000` binding, so it needs host networking: Docker Engine on Linux, or Docker Desktop 4.34 or later with host networking enabled. Then open `http://127.0.0.1:5000`.
