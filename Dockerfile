# syntax=docker/dockerfile:1
# --- Stage 1: build ---
# Images are pinned to a patch version and to the digest of that tag (immutable). Dependabot (docker ecosystem) proposes updates.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props BannedSymbols.txt CodeMetricsConfig.txt .editorconfig ./
COPY src/ src/
# --locked-mode: fails if the dependencies do not match the committed packages.lock.json files.
RUN dotnet restore src/application/Pragma.Accounts.Application/Pragma.Accounts.Application.csproj --locked-mode
RUN dotnet publish src/application/Pragma.Accounts.Application/Pragma.Accounts.Application.csproj \
    -c Release -o /app --no-restore -p:UseAppHost=false

# --- Stage 2: runtime ---
# Chiseled image: no shell, no package manager, non-root user (app) by default.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled@sha256:b0d2fb5222beaf8dd6501192a8cafbef42a04fcfcc72602ecd4c4e756aacc2fb AS runtime
WORKDIR /app
COPY --from=build /app ./
USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=1
EXPOSE 8080
ENTRYPOINT ["dotnet", "Pragma.Accounts.Application.dll"]
