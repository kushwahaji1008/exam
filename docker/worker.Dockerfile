# Multi-stage non-root production build for ExamSolution.Worker (.NET 9)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props ./
COPY Workers/ExamSolution.Worker/ExamSolution.Worker.csproj Workers/ExamSolution.Worker/
COPY Host/ExamPlatform.HostComposition/ExamPlatform.HostComposition.csproj Host/ExamPlatform.HostComposition/
COPY BuildingBlocks/ BuildingBlocks/
COPY Modules/ Modules/

RUN dotnet restore Workers/ExamSolution.Worker/ExamSolution.Worker.csproj

COPY Host/ Host/
COPY Workers/ Workers/

RUN dotnet publish Workers/ExamSolution.Worker/ExamSolution.Worker.csproj \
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
COPY --chown=$APP_UID:$APP_UID Workers/ExamSolution.Worker/appsettings.Template.json ./appsettings.json

USER $APP_UID

ENV DOTNET_ENVIRONMENT=Production \
    Observability__WorkerHttpPort=9091

EXPOSE 9091

HEALTHCHECK --interval=20s --timeout=5s --start-period=25s --retries=3 \
    CMD curl -sf http://127.0.0.1:9091/health/live || exit 1

ENTRYPOINT ["dotnet", "ExamSolution.Worker.dll"]
