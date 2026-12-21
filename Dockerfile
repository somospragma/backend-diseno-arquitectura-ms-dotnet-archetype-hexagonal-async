# syntax=docker/dockerfile:1
# --- Stage 1: build ---
# Images are pinned to a patch version and to the digest of that tag (immutable). Dependabot (docker ecosystem) proposes updates.
FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props BannedSymbols.txt CodeMetricsConfig.txt .editorconfig ./
COPY src/ src/
# --locked-mode: fails if the dependencies do not match the committed packages.lock.json files.
RUN dotnet restore src/application/Pragma.Accounts.Application/Pragma.Accounts.Application.csproj --locked-mode
RUN dotnet publish src/application/Pragma.Accounts.Application/Pragma.Accounts.Application.csproj \
    -c Release -o /app --no-restore -p:UseAppHost=false

# --- Stage 2: runtime ---
# Chiseled image: no shell, no package manager, non-root user (app) by default.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled@sha256:bcdfe6b8e923ad3d05f01dfa805ab97c99d742823ce030856002a6db38122712 AS runtime
WORKDIR /app
COPY --from=build /app ./
USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=1
EXPOSE 8080
ENTRYPOINT ["dotnet", "Pragma.Accounts.Application.dll"]
