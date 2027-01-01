# The Qodalis Console (the version the admin plugin pins) and the pages the plugins embed, from npm
FROM node:22-alpine AS console
WORKDIR /dash
COPY plugins/admin/package.json plugins/admin/package-lock.json admin/
RUN cd admin && npm ci --ignore-scripts
RUN npm install --no-save --no-package-lock --ignore-scripts --prefix modules \
      @qodalis/console-module-databases@3.6.0 @qodalis/console-module-jobs@3.6.0 \
      @qodalis/console-module-audit@3.6.0 @qodalis/console-module-filesystem@3.6.0 \
      @qodalis/console-module-data-explorer@3.6.0 @qodalis/console-module-tokens@3.6.0 \
      @qodalis/console-module-users@3.6.0 @qodalis/console-module-weather@3.6.0 \
      @qodalis/console-module-docker@3.6.0 @qodalis/console-module-content@3.6.0 @qodalis/console-module-site@3.6.0 \
      @qodalis/console-module-messaging@3.6.0 @qodalis/console-module-reports@3.6.0 \
      @qodalis/console-module-flows@3.6.0 @qodalis/console-module-tasks@3.6.0

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/Qodalis.Server.Abstractions/Qodalis.Server.Abstractions.csproj src/Qodalis.Server.Abstractions/
COPY src/Qodalis.Server/Qodalis.Server.csproj src/Qodalis.Server/
COPY plugins/filesystem/Qodalis.Server.Plugin.FileSystem.csproj plugins/filesystem/
COPY plugins/weather/Qodalis.Server.Plugin.Weather.csproj plugins/weather/
COPY plugins/docker/Qodalis.Server.Plugin.Docker.csproj plugins/docker/
COPY src/Qodalis.Server.Demo/Qodalis.Server.Demo.csproj src/Qodalis.Server.Demo/
RUN dotnet restore src/Qodalis.Server.Demo/Qodalis.Server.Demo.csproj

# Root files referenced by csproj (Pack items: logo, license, readme)
COPY LICENSE ./
COPY README.md ./
COPY assets/ assets/

COPY build/ build/
COPY src/ src/
COPY plugins/ plugins/
COPY --from=console /dash/admin/node_modules plugins/admin/node_modules
COPY --from=console /dash/modules/node_modules node_modules
RUN dotnet publish src/Qodalis.Server.Demo/Qodalis.Server.Demo.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8046
EXPOSE 8046

ENTRYPOINT ["dotnet", "Qodalis.Server.Demo.dll"]
