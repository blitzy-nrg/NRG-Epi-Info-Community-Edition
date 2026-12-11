# Data Entry web application: the ASP.NET Core API (src/EpiInfo.Api) serving the built React
# client (web/dist) from one origin.
#
# Build from the committed tree. The context is a tar of HEAD, so local bin/, obj/, node_modules/
# and dist/ never enter the build, and no .dockerignore is needed:
#
#   git archive --format=tar HEAD | docker build -t epiinfo-data-entry -
#
# Run with host networking:
# Export ConnectionStrings__EpiInfo first; -e passes the name, not the value, on the command line.
#
#   docker run --rm --network host \
#     -e TZ="$(readlink /etc/localtime | sed 's|.*/zoneinfo/*||')" \
#     -e ConnectionStrings__EpiInfo \
#     epiinfo-data-entry
#
# Save stamps use the API's local DateTime.Now (UTC in this image without TZ). Reading the host's
# /etc/localtime link into TZ makes stamps match dotnet run on that host. If the file is not a link
# into zoneinfo, pass an IANA name (e.g. -e TZ=Europe/Berlin); mounting /etc/localtime does not
# change the zone .NET uses in this image.
#
# The API listens only on 127.0.0.1 (appsettings.json: http://127.0.0.1:5000), and LoopbackGuard
# refuses any other binding. Inside a bridged container that address is unreachable from the
# host, so the container shares the host's network instead: Docker Engine on Linux, or Docker
# Desktop 4.34 or later with host networking enabled. Port publishing (-p) does not apply, and no
# port is exposed. Another loopback port is chosen with -e Urls=http://127.0.0.1:<port>.
#
# The connection string is supplied only at run time; without it the API starts, and the data
# endpoints and /health return 503.

# Client: npm ci from the lockfile, then the strict type check and the Vite build into web/dist.
# The build reads only web/, including the committed src/api/schema.d.ts.
FROM node:22 AS client
WORKDIR /repo/web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
RUN npm run build

# API: the SDK in the 10.0.4xx band that global.json (10.0.400, latestPatch) accepts. The
# repository layout is kept, because Directory.Packages.props enables central package versions
# only for projects whose directory relative to it starts with src/ or tests/.
# Copy the restore manifests first so source edits do not invalidate the restore layer.
# The pinned SDK tag predates the .NET 10.0.16 / SDK 10.0.405 security release. The image is for
# local, trusted evaluation only; see README "Docker image (optional)" and docs/parity-notes.md G-11.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404-noble AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1
WORKDIR /repo
COPY global.json Directory.Packages.props ./
COPY src/EpiInfo.Api/EpiInfo.Api.csproj src/EpiInfo.Api/
COPY src/EpiInfo.Domain/EpiInfo.Domain.csproj src/EpiInfo.Domain/
COPY src/EpiInfo.Data/EpiInfo.Data.csproj src/EpiInfo.Data/
COPY src/EpiInfo.CheckCode/EpiInfo.CheckCode.csproj src/EpiInfo.CheckCode/
RUN dotnet restore src/EpiInfo.Api/EpiInfo.Api.csproj
COPY src/ src/
RUN dotnet publish src/EpiInfo.Api/EpiInfo.Api.csproj -c Release --no-restore -o /app

# Runtime. /app is the content root, so the published appsettings.json supplies the listen URL.
# The pinned runtime tag also predates that release; see the local evaluation restriction above.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble AS final
WORKDIR /app
COPY --from=build /app ./
COPY --from=client /repo/web/dist ./web/dist
# The base image sets ASPNETCORE_HTTP_PORTS=8080, which binds every interface. LoopbackGuard
# refuses to start while any port setting is non-empty, so it is cleared here, and no Urls or
# ASPNETCORE_URLS is set: appsettings.json already holds the only allowed address.
ENV ASPNETCORE_HTTP_PORTS=""
ENV Client__DistPath=/app/web/dist
# The non-root user the base image provides; the API only reads its files.
USER $APP_UID
ENTRYPOINT ["dotnet", "EpiInfo.Api.dll"]
