ARG RUNTIME_IMAGE=dotnet-runtime-coverage:10.0-coverage

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src

COPY src/CoverageSample.Api/CoverageSample.Api.csproj src/CoverageSample.Api/
RUN dotnet restore src/CoverageSample.Api/CoverageSample.Api.csproj

COPY src/CoverageSample.Api/ src/CoverageSample.Api/
RUN dotnet publish src/CoverageSample.Api/CoverageSample.Api.csproj \
    --configuration Release \
    --no-restore \
    --output /app/publish \
    -p:UseAppHost=false

FROM ${RUNTIME_IMAGE} AS runtime

WORKDIR /app

COPY --from=build /app/publish .
COPY start.sh /app/start.sh
RUN chmod 0755 /app/start.sh

EXPOSE 8080

CMD ["/app/start.sh"]
