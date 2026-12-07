# Test/development fixture host: OIDC test provider, SMTP capture inbox,
# HTTPS HIS stub, database seed, and legacy attachment migration.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish Tools/GheFixtures/GheFixtures.csproj --configuration Release --output /app --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
ENTRYPOINT ["dotnet", "GheFixtures.dll"]
