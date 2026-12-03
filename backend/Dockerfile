# Build context: ./backend
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first, so this layer is cached until a csproj or package version changes.
COPY global.json Directory.Build.props Directory.Packages.props DocuMind.sln ./
COPY src/DocuMind.Domain/DocuMind.Domain.csproj src/DocuMind.Domain/
COPY src/DocuMind.Application/DocuMind.Application.csproj src/DocuMind.Application/
COPY src/DocuMind.Infrastructure/DocuMind.Infrastructure.csproj src/DocuMind.Infrastructure/
COPY src/DocuMind.Api/DocuMind.Api.csproj src/DocuMind.Api/
RUN dotnet restore src/DocuMind.Api/DocuMind.Api.csproj

COPY src/ src/
RUN dotnet publish src/DocuMind.Api/DocuMind.Api.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .

# Shared upload volume (spec 4.5): create it owned by the non-root user so a fresh named volume is writable.
# /data/keys is the data-protection key ring (ADR-022): compose mounts a named volume over it; owner-only because the keys are plain XML.
RUN mkdir -p /data/files /data/keys && chown $APP_UID /data/files /data/keys && chmod 700 /data/keys

ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "DocuMind.Api.dll"]
