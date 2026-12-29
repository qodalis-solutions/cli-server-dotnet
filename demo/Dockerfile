FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY build/ build/
COPY src/Qodalis.Cli.Abstractions/Qodalis.Cli.Abstractions.csproj src/Qodalis.Cli.Abstractions/
COPY src/Qodalis.Cli/Qodalis.Cli.csproj src/Qodalis.Cli/
COPY plugins/filesystem/Qodalis.Cli.Plugin.FileSystem.csproj plugins/filesystem/
COPY plugins/filesystem-json/Qodalis.Cli.Plugin.FileSystem.Json.csproj plugins/filesystem-json/
COPY plugins/filesystem-sqlite/Qodalis.Cli.Plugin.FileSystem.Sqlite.csproj plugins/filesystem-sqlite/
COPY plugins/filesystem-efcore/Qodalis.Cli.Plugin.FileSystem.EfCore.csproj plugins/filesystem-efcore/
COPY plugins/filesystem-s3/Qodalis.Cli.Plugin.FileSystem.S3.csproj plugins/filesystem-s3/
COPY plugins/weather/Qodalis.Cli.Plugin.Weather.csproj plugins/weather/
COPY plugins/jobs/Qodalis.Cli.Plugin.Jobs.csproj plugins/jobs/
COPY plugins/users/Qodalis.Cli.Plugin.Users.csproj plugins/users/
COPY plugins/admin/Qodalis.Cli.Plugin.Admin.csproj plugins/admin/
COPY plugins/public-api/Qodalis.Cli.Plugin.PublicApi.csproj plugins/public-api/
COPY plugins/docs/Qodalis.Cli.Plugin.Docs.csproj plugins/docs/
COPY plugins/portal/Qodalis.Cli.Plugin.Portal.csproj plugins/portal/
COPY plugins/content/Qodalis.Cli.Plugin.Content.csproj plugins/content/
COPY plugins/reports/Qodalis.Cli.Plugin.Reports.csproj plugins/reports/
COPY plugins/reports-xlsx/Qodalis.Cli.Plugin.Reports.Xlsx.csproj plugins/reports-xlsx/
COPY plugins/identity/Qodalis.Cli.Plugin.Identity.csproj plugins/identity/
COPY plugins/identity-github/Qodalis.Cli.Plugin.Identity.GitHub.csproj plugins/identity-github/
COPY plugins/reports-pdf/Qodalis.Cli.Plugin.Reports.Pdf.csproj plugins/reports-pdf/
COPY plugins/messaging/Qodalis.Cli.Plugin.Messaging.csproj plugins/messaging/
COPY plugins/messaging-smtp/Qodalis.Cli.Plugin.Messaging.Smtp.csproj plugins/messaging-smtp/
COPY plugins/messaging-resend/Qodalis.Cli.Plugin.Messaging.Resend.csproj plugins/messaging-resend/
COPY plugins/secrets-hashicorp/Qodalis.Cli.Plugin.Secrets.HashiCorp.csproj plugins/secrets-hashicorp/
COPY plugins/secrets-aws/Qodalis.Cli.Plugin.Secrets.Aws.csproj plugins/secrets-aws/
COPY plugins/secrets-azure/Qodalis.Cli.Plugin.Secrets.Azure.csproj plugins/secrets-azure/
COPY plugins/messaging-fcm/Qodalis.Cli.Plugin.Messaging.Fcm.csproj plugins/messaging-fcm/
COPY plugins/messaging-telegram/Qodalis.Cli.Plugin.Messaging.Telegram.csproj plugins/messaging-telegram/
COPY plugins/data-explorer-sql/Qodalis.Cli.Plugin.DataExplorer.Sql.csproj plugins/data-explorer-sql/
COPY plugins/data-explorer-mongo/Qodalis.Cli.Plugin.DataExplorer.Mongo.csproj plugins/data-explorer-mongo/
COPY plugins/data-explorer-postgres/Qodalis.Cli.Plugin.DataExplorer.Postgres.csproj plugins/data-explorer-postgres/
COPY plugins/data-explorer-mysql/Qodalis.Cli.Plugin.DataExplorer.Mysql.csproj plugins/data-explorer-mysql/
COPY plugins/data-explorer-mssql/Qodalis.Cli.Plugin.DataExplorer.Mssql.csproj plugins/data-explorer-mssql/
COPY plugins/data-explorer-redis/Qodalis.Cli.Plugin.DataExplorer.Redis.csproj plugins/data-explorer-redis/
COPY plugins/data-explorer-elasticsearch/Qodalis.Cli.Plugin.DataExplorer.Elasticsearch.csproj plugins/data-explorer-elasticsearch/
COPY plugins/databases/Qodalis.Cli.Plugin.Databases.csproj plugins/databases/
COPY plugins/databases-efcore/Qodalis.Cli.Plugin.Databases.EfCore.csproj plugins/databases-efcore/
COPY plugins/config-efcore/Qodalis.Cli.Plugin.Config.EfCore.csproj plugins/config-efcore/
COPY plugins/config-redis/Qodalis.Cli.Plugin.Config.Redis.csproj plugins/config-redis/
COPY demo/Demo.csproj demo/
RUN dotnet restore demo/Demo.csproj

COPY LICENSE ./
COPY README.md ./
COPY assets/ assets/

COPY src/ src/
COPY plugins/ plugins/
COPY demo/ demo/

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
