FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src

COPY Directory.Packages.props ./
COPY src/Coverage.Dispatcher/Coverage.Dispatcher.csproj src/Coverage.Dispatcher/
COPY src/Coverage.Dispatcher.Application/Coverage.Dispatcher.Application.csproj src/Coverage.Dispatcher.Application/
COPY src/Coverage.Dispatcher.Adapters/Coverage.Dispatcher.Adapters.csproj src/Coverage.Dispatcher.Adapters/
COPY src/Coverage.Dispatcher.Infrastructure/Coverage.Dispatcher.Infrastructure.csproj src/Coverage.Dispatcher.Infrastructure/
RUN dotnet restore src/Coverage.Dispatcher/Coverage.Dispatcher.csproj

COPY src/Coverage.Dispatcher/ src/Coverage.Dispatcher/
COPY src/Coverage.Dispatcher.Application/ src/Coverage.Dispatcher.Application/
COPY src/Coverage.Dispatcher.Adapters/ src/Coverage.Dispatcher.Adapters/
COPY src/Coverage.Dispatcher.Infrastructure/ src/Coverage.Dispatcher.Infrastructure/
RUN dotnet publish src/Coverage.Dispatcher/Coverage.Dispatcher.csproj \
    --configuration Release \
    --no-restore \
    --output /app/publish \
    -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

WORKDIR /app

ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    COVERAGE_STORAGE_ROOT=/var/lib/coverage-dispatcher

RUN mkdir -p /var/lib/coverage-dispatcher

COPY --from=build /app/publish .

EXPOSE 8080

ENTRYPOINT ["dotnet", "Coverage.Dispatcher.dll"]
