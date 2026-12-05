# syntax=docker/dockerfile:1
# mailgate: one container. The database is external (SQL Server). See deploy/README.md.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore first, on the project files only, so dependency layers are cached between code changes.
COPY Directory.Build.props ./
COPY src/Mailgate.Core/Mailgate.Core.csproj src/Mailgate.Core/
COPY src/Mailgate.Infrastructure/Mailgate.Infrastructure.csproj src/Mailgate.Infrastructure/
COPY src/Mailgate.Api/Mailgate.Api.csproj src/Mailgate.Api/
RUN dotnet restore src/Mailgate.Api/Mailgate.Api.csproj
COPY src/ src/
ARG VERSION=0.0.0
RUN dotnet publish src/Mailgate.Api/Mailgate.Api.csproj -c Release -o /out --no-restore -p:Version=${VERSION} -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /out .
# Plain HTTP on 8080 only: TLS ends at the reverse proxy. No secrets and no site configuration are baked in: those come
# from environment variables and the mounted /config/mailgate.json at run time.
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_EnableDiagnostics=0
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Mailgate.Api.dll"]
