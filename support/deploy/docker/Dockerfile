# ReferenceRAG: shared static ES modules, Universal CPU + Vulkan Native Acceleration.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Stage 1: Restore dependencies (cached independently of source code changes)
COPY Directory.Build.props Directory.Packages.props nuget.config ./
COPY packages/ ./packages/
COPY Infrastructure/ReferenceRAG.Infrastructure/ReferenceRAG.Infrastructure.csproj ./Infrastructure/ReferenceRAG.Infrastructure/
COPY Business/ReferenceRAG.Business/ReferenceRAG.Business.csproj ./Business/ReferenceRAG.Business/
COPY Host/ReferenceRAG.ApiHost/ReferenceRAG.ApiHost.csproj ./Host/ReferenceRAG.ApiHost/
COPY Host/ReferenceRAG.WebHost/ReferenceRAG.WebHost.csproj ./Host/ReferenceRAG.WebHost/
RUN dotnet restore Host/ReferenceRAG.WebHost/ReferenceRAG.WebHost.csproj -p:GpuBackend=universal

# Stage 2: Build & Publish (prune Windows/macOS native runtimes to shrink Linux image)
# .git is excluded from the build context, so PopulateVersionFromGit cannot run inside the container.
# Version values are injected explicitly via build args (e.g. from deploy-linux.ps1 / CI `git describe`).
ARG APP_VERSION=1.0.0
ARG APP_FILE_VERSION=1.0.0.0
ARG APP_INFORMATIONAL_VERSION=1.0.0
COPY Infrastructure/ ./Infrastructure/
COPY Business/ ./Business/
COPY Host/ReferenceRAG.ApiHost/ ./Host/ReferenceRAG.ApiHost/
COPY Host/ReferenceRAG.WebHost/ ./Host/ReferenceRAG.WebHost/
COPY support/config/appsettings.template.json ./support/config/
RUN dotnet publish Host/ReferenceRAG.WebHost/ReferenceRAG.WebHost.csproj \
    -c Release \
    -o /app/publish \
    /p:GpuBackend=universal \
    /p:UseAppHost=false \
    /p:DebugType=none \
    /p:DebugSymbols=false \
    /p:Version=${APP_VERSION} \
    /p:AssemblyVersion=${APP_FILE_VERSION} \
    /p:FileVersion=${APP_FILE_VERSION} \
    /p:InformationalVersion=${APP_INFORMATIONAL_VERSION} \
    && rm -rf /app/publish/runtimes/win* /app/publish/runtimes/osx*

# ============================================================
# Stage 3: Runtime (Universal: CPU + Vulkan Native Acceleration)
# ============================================================
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Install wget for health check, libgomp1 for native CPU inference, libvulkan1 & mesa-vulkan-drivers for Vulkan acceleration, and gosu for user privilege drop
RUN apt-get update && apt-get install -y --no-install-recommends \
    wget \
    libgomp1 \
    libfontconfig1 \
    libvulkan1 \
    mesa-vulkan-drivers \
    gosu \
    && rm -rf /var/lib/apt/lists/*

# Create data directory, compatibility symlink, and non-root user (ensure video & render groups exist for GPU DRI device access)
RUN mkdir -p /app/data /app/models /app/logs \
    && ln -sf /app/logs /app/Logs \
    && groupadd -r appgroup \
    && (getent group video || groupadd -r video) \
    && (getent group render || groupadd -r render) \
    && useradd -r -g appgroup -G video,render appuser \
    && chown -R appuser:appgroup /app

# Copy published application and entrypoint script
COPY --from=build /app/publish .
COPY support/deploy/docker/docker-entrypoint.sh ./docker-entrypoint.sh
RUN chmod +x ./docker-entrypoint.sh

# Copy Docker-specific configuration
COPY support/config/examples/appsettings.Docker.example.json ./appsettings.json

# Environment variables
ENV ASPNETCORE_URLS=http://+:5000
ENV ASPNETCORE_ENVIRONMENT=Production
ENV DataPath=/app/data
ENV LogsPath=/app/logs
ENV DOTNET_RUNNING_IN_CONTAINER=true
ENV DOTNET_USE_POLLING_FILE_WATCHER=true
ENV LANG=C.UTF-8
ENV LC_ALL=C.UTF-8
ENV LD_LIBRARY_PATH="/app:/app/runtimes/linux-x64/native:/app/runtimes/linux-x64/native/vulkan:${LD_LIBRARY_PATH}"

# Health check
HEALTHCHECK --interval=30s --timeout=10s --start-period=15s --retries=3 \
    CMD wget --no-verbose --tries=1 --spider http://localhost:5000/api/system/health || exit 1

EXPOSE 5000

LABEL io.referencerag.hardware="cpu"
ENTRYPOINT ["/app/docker-entrypoint.sh"]
CMD ["dotnet", "ReferenceRAG.WebHost.dll"]
