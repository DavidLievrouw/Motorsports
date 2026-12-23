# Build context is the repository root. Local build (the release pipeline passes the git tag as APP_VERSION):
#   docker build -f src/Motorsports.Web/Dockerfile -t ghcr.io/davidlievrouw/motorsports-web:latest [--build-arg APP_VERSION=1.2.3] .
FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute AS build
WORKDIR /repo
COPY global.json .editorconfig ./
COPY src/ ./src/

# Razor files must be present during restore so the framework static assets package is included.
ARG APP_VERSION=1.0.0
ARG SOURCE_REVISION_ID=
ARG TARGETARCH
# ReadyToRun precompiles for the target architecture (needs a runtime identifier, also at restore); the output stays framework-dependent.
RUN RID=$([ "$TARGETARCH" = "arm64" ] && echo linux-arm64 || echo linux-x64) \
    && dotnet restore src/Motorsports.Web/Motorsports.Web.csproj -r "$RID" -p:PublishReadyToRun=true \
    && dotnet publish src/Motorsports.Web/Motorsports.Web.csproj -c Release --no-restore -r "$RID" --self-contained false -p:PublishReadyToRun=true -o /out \
    -p:MotorsportsVersion=${APP_VERSION} -p:SourceRevisionId=${SOURCE_REVISION_ID} -p:UseAppHost=false \
    && test -s /out/wwwroot/_framework/blazor.web.js

FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled-extra

WORKDIR /app
COPY --from=build /out .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=0 \
    DOTNET_GCHeapHardLimitPercent=50 \
    DOTNET_TieredPGO=1
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=15s --start-period=30s CMD ["dotnet", "Motorsports.Web.dll", "--health-check"]
ENTRYPOINT ["dotnet", "Motorsports.Web.dll"]
