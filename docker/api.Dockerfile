# Multi-stage non-root production build for ExamSolution.Api (.NET 9)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props ./
COPY examsolution/examsolution.csproj examsolution/
COPY Host/ExamPlatform.HostComposition/ExamPlatform.HostComposition.csproj Host/ExamPlatform.HostComposition/
COPY BuildingBlocks/ BuildingBlocks/
COPY Modules/ Modules/

RUN dotnet restore examsolution/examsolution.csproj

COPY Host/ Host/
COPY examsolution/ examsolution/

RUN dotnet publish examsolution/examsolution.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /app/storage/uploads \
    && chown -R $APP_UID:$APP_UID /app

COPY --from=build --chown=$APP_UID:$APP_UID /app/publish ./
COPY --chown=$APP_UID:$APP_UID examsolution/appsettings.Template.json ./appsettings.json

USER $APP_UID

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_EnableDiagnostics=0

EXPOSE 8080

HEALTHCHECK --interval=15s --timeout=5s --start-period=25s --retries=3 \
    CMD curl -sf http://127.0.0.1:8080/health/live || exit 1

ENTRYPOINT ["dotnet", "examsolution.dll"]
