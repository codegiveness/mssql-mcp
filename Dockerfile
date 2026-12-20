# Self-contained, single-file, trimmed linux-musl-x64 build of mssql-mcp.
# All platforms use managed SNI per ADR-0002. Restricted Entra broker and native
# Windows SNI assets are excluded from distribution.
FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS build
WORKDIR /src
COPY . .
RUN dotnet restore src/mssql-mcp/mssql-mcp.csproj -r linux-musl-x64 \
        -p:SelfContained=true -p:PublishSingleFile=true -p:PublishTrimmed=true \
        --lock-file-path packages.linux-musl-x64.lock.json --locked-mode && \
    dotnet publish src/mssql-mcp -c Release -r linux-musl-x64 --self-contained true --no-restore \
        -p:PublishSingleFile=true -p:PublishTrimmed=true -o /app

# SqlClient requires non-invariant globalization; the extra image supplies ICU.
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0.1-alpine3.24-extra-amd64@sha256:2a8693dd9fd0250b1e6b59fcbad20c6b018ad9865a512975a05809310fc30786
LABEL maintainer="codegiveness" \
      source="https://github.com/codegiveness/mssql-mcp"
WORKDIR /app
COPY --from=build /app/mssql-mcp /app/LICENSE /app/THIRD-PARTY-NOTICES.md ./
COPY --from=build /app/LICENSES ./LICENSES
# The base image lags Alpine busybox security fixes (CVE-2026-124747, CVE-2026-140044,
# CVE-2026-38754); upgrade only the affected packages.
RUN apk upgrade --no-cache busybox busybox-binsh ssl_client && \
    chmod +x ./mssql-mcp && \
    addgroup --system --gid 1001 mssqlmcp && \
    adduser --system --uid 1001 --ingroup mssqlmcp --no-create-home mssqlmcp && \
    chown -R mssqlmcp:mssqlmcp /app
USER mssqlmcp
ENTRYPOINT ["./mssql-mcp"]
