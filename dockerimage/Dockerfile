ARG DOTNET_COVERAGE_VERSION=18.12.0

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS tools

ARG DOTNET_COVERAGE_VERSION

RUN mkdir -p /opt/dotnet-tools \
    && dotnet tool install \
        --tool-path /opt/dotnet-tools \
        dotnet-coverage \
        --version "${DOTNET_COVERAGE_VERSION}"

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS sidecar-build

WORKDIR /src
COPY Directory.Packages.props ./
COPY src/Coverage.Sidecar/Coverage.Sidecar.csproj ./
RUN dotnet restore Coverage.Sidecar.csproj
COPY src/Coverage.Sidecar/ ./
RUN dotnet publish Coverage.Sidecar.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0

ENV HOME=/home/app \
    COVERAGE_SIDECAR_LOG_PATH=/coverage/logs/coverage-sidecar-.log \
    PATH="/opt/dotnet-tools:${PATH}"

RUN apt-get update \
    && apt-get install --no-install-recommends -y \
        bash \
        ca-certificates \
        libgssapi-krb5-2 \
        tzdata \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p \
        /app/App_Data \
        /app/logs \
        /coverage/logs \
        /coverage/snapshots \
        /home/app/.aspnet/DataProtection-Keys \
    && chown -R "$APP_UID" /coverage

COPY --from=tools /opt/dotnet-tools /opt/dotnet-tools
COPY --from=sidecar-build /out/ /opt/coverage-sidecar/

WORKDIR /app
