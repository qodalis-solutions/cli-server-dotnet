# The pages the plugins embed (@qodalis/console-module-<id>), from npm: build/Qd.ConsoleModules.targets reads them from ../node_modules
FROM node:22-alpine AS console
WORKDIR /dash
RUN npm install --no-save --no-package-lock --ignore-scripts --prefix modules \
      @qodalis/console-module-databases@3.6.1 @qodalis/console-module-jobs@3.6.1 \
      @qodalis/console-module-audit@3.6.1 @qodalis/console-module-filesystem@3.6.1 \
      @qodalis/console-module-data-explorer@3.6.1 @qodalis/console-module-tokens@3.6.1 \
      @qodalis/console-module-users@3.6.1 @qodalis/console-module-weather@3.6.1 \
      @qodalis/console-module-docker@3.6.1 @qodalis/console-module-content@3.6.1 @qodalis/console-module-site@3.6.1 \
      @qodalis/console-module-messaging@3.6.1 @qodalis/console-module-reports@3.6.1 \
      @qodalis/console-module-flows@3.6.1 @qodalis/console-module-tasks@3.6.1 @qodalis/console-module-ai@3.6.1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY build/ build/
COPY src/Qodalis.Server.Abstractions/Qodalis.Server.Abstractions.csproj src/Qodalis.Server.Abstractions/
COPY src/Qodalis.Server/Qodalis.Server.csproj src/Qodalis.Server/
COPY plugins/filesystem/Qodalis.Server.Plugin.FileSystem.csproj plugins/filesystem/
COPY plugins/filesystem-json/Qodalis.Server.Plugin.FileSystem.Json.csproj plugins/filesystem-json/
COPY plugins/filesystem-sqlite/Qodalis.Server.Plugin.FileSystem.Sqlite.csproj plugins/filesystem-sqlite/
COPY plugins/filesystem-efcore/Qodalis.Server.Plugin.FileSystem.EfCore.csproj plugins/filesystem-efcore/
COPY plugins/filesystem-s3/Qodalis.Server.Plugin.FileSystem.S3.csproj plugins/filesystem-s3/
COPY plugins/weather/Qodalis.Server.Plugin.Weather.csproj plugins/weather/
COPY plugins/jobs/Qodalis.Server.Plugin.Jobs.csproj plugins/jobs/
COPY plugins/users/Qodalis.Server.Plugin.Users.csproj plugins/users/
COPY plugins/admin/Qodalis.Server.Plugin.Admin.csproj plugins/admin/
COPY plugins/public-api/Qodalis.Server.Plugin.PublicApi.csproj plugins/public-api/
COPY plugins/docs/Qodalis.Server.Plugin.Docs.csproj plugins/docs/
COPY plugins/portal/Qodalis.Server.Plugin.Portal.csproj plugins/portal/
COPY plugins/content/Qodalis.Server.Plugin.Content.csproj plugins/content/
COPY plugins/reports/Qodalis.Server.Plugin.Reports.csproj plugins/reports/
COPY plugins/reports-xlsx/Qodalis.Server.Plugin.Reports.Xlsx.csproj plugins/reports-xlsx/
COPY plugins/identity/Qodalis.Server.Plugin.Identity.csproj plugins/identity/
COPY plugins/identity-github/Qodalis.Server.Plugin.Identity.GitHub.csproj plugins/identity-github/
COPY plugins/reports-pdf/Qodalis.Server.Plugin.Reports.Pdf.csproj plugins/reports-pdf/
COPY plugins/messaging/Qodalis.Server.Plugin.Messaging.csproj plugins/messaging/
COPY plugins/messaging-smtp/Qodalis.Server.Plugin.Messaging.Smtp.csproj plugins/messaging-smtp/
COPY plugins/messaging-resend/Qodalis.Server.Plugin.Messaging.Resend.csproj plugins/messaging-resend/
COPY plugins/secrets-hashicorp/Qodalis.Server.Plugin.Secrets.HashiCorp.csproj plugins/secrets-hashicorp/
COPY plugins/secrets-aws/Qodalis.Server.Plugin.Secrets.Aws.csproj plugins/secrets-aws/
COPY plugins/secrets-azure/Qodalis.Server.Plugin.Secrets.Azure.csproj plugins/secrets-azure/
COPY plugins/messaging-fcm/Qodalis.Server.Plugin.Messaging.Fcm.csproj plugins/messaging-fcm/
COPY plugins/messaging-telegram/Qodalis.Server.Plugin.Messaging.Telegram.csproj plugins/messaging-telegram/
COPY plugins/data-explorer-sql/Qodalis.Server.Plugin.DataExplorer.Sql.csproj plugins/data-explorer-sql/
COPY plugins/data-explorer-mongo/Qodalis.Server.Plugin.DataExplorer.Mongo.csproj plugins/data-explorer-mongo/
COPY plugins/data-explorer-postgres/Qodalis.Server.Plugin.DataExplorer.Postgres.csproj plugins/data-explorer-postgres/
COPY plugins/data-explorer-mysql/Qodalis.Server.Plugin.DataExplorer.Mysql.csproj plugins/data-explorer-mysql/
COPY plugins/data-explorer-mssql/Qodalis.Server.Plugin.DataExplorer.Mssql.csproj plugins/data-explorer-mssql/
COPY plugins/data-explorer-redis/Qodalis.Server.Plugin.DataExplorer.Redis.csproj plugins/data-explorer-redis/
COPY plugins/data-explorer-elasticsearch/Qodalis.Server.Plugin.DataExplorer.Elasticsearch.csproj plugins/data-explorer-elasticsearch/
COPY plugins/databases/Qodalis.Server.Plugin.Databases.csproj plugins/databases/
COPY plugins/databases-efcore/Qodalis.Server.Plugin.Databases.EfCore.csproj plugins/databases-efcore/
COPY plugins/config-efcore/Qodalis.Server.Plugin.Config.EfCore.csproj plugins/config-efcore/
COPY plugins/config-redis/Qodalis.Server.Plugin.Config.Redis.csproj plugins/config-redis/
COPY demo/Demo.csproj demo/
RUN dotnet restore demo/Demo.csproj

COPY LICENSE ./
COPY README.md ./
COPY assets/ assets/

COPY src/ src/
COPY plugins/ plugins/
COPY demo/ demo/
COPY --from=console /dash/modules/node_modules node_modules

# Install the Qodalis Console (the admin SPA) for embedding into the admin plugin
RUN apt-get update && apt-get install -y --no-install-recommends nodejs npm \
    && cd plugins/admin && npm install \
    && (cd ../portal && npm install || echo "portal site not published yet: the portal is not served") \
    && apt-get purge -y nodejs npm && apt-get autoremove -y && rm -rf /var/lib/apt/lists/*

RUN dotnet publish demo/Demo.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8046
EXPOSE 8046

ENTRYPOINT ["dotnet", "Demo.dll"]
