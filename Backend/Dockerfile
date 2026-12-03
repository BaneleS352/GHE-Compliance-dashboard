# See https://aka.ms/customizecontainer to learn how to customize your debug container and how Visual Studio uses this Dockerfile to build your images for faster debugging.

# This stage is used when running from VS in fast mode (Default for Debug configuration)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 3001

# This stage is used to build the service project
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["Backend.csproj", "."]
RUN dotnet restore "./Backend.csproj"
COPY . .
WORKDIR "/src/."
RUN dotnet build "./Backend.csproj" -c $BUILD_CONFIGURATION -o /app/build

# This stage is used to publish the service project to be copied to the final stage
FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./Backend.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

# This stage is used in production or when running from VS in regular mode (Default when not using the Debug configuration)
FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
# curl is installed for the container healthcheck (the aspnet runtime image
# ships without an HTTP client binary). The pinned Python sidecar powers
# password-protected export documents (plan §Phase 7/§Stage 2); its pinned
# dependencies ride with the image so the deployed endpoint works. The
# sidecar lives inside the Backend build context (Docker cannot COPY paths
# outside the context); it is a provenance copy of the Node script.
USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl python3 python3-pip \
    && rm -rf /var/lib/apt/lists/*
COPY DocumentProtection/protect_document.py /app/protect_document.py
COPY DocumentProtection/requirements.txt /app/protect-requirements.txt
RUN python3 -m pip install --no-cache-dir --break-system-packages \
        --requirement /app/protect-requirements.txt \
    && rm /app/protect-requirements.txt
USER $APP_UID
# Keep the external port 3001 stable across the Node → ASP.NET cutover
# (plan §Phase 1 deployment seam).
ENV ASPNETCORE_HTTP_PORTS=3001
ENV GHE_PROTECT_PYTHON=/usr/bin/python3
ENV GHE_PROTECT_SCRIPT=/app/protect_document.py
HEALTHCHECK --interval=10s --timeout=3s --start-period=20s --retries=12 \
    CMD curl -fsS http://127.0.0.1:3001/api/health || exit 1
ENTRYPOINT ["dotnet", "Backend.dll"]