# Qodalis.Cli.Plugin.Docker

Docker plugin for [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet): containers,
images, compose stacks, volumes and networks of Docker hosts through the Docker Engine API, in the Qodalis Console's
Docker page, the terminal (`docker`), over MCP and at `/api/v1/qcli/docker`, with an interactive exec WebSocket.

```csharp
cli.AddDocker(o => o.Settings = () => new DockerSettings { Endpoint = "unix:///var/run/docker.sock" });
```

The socket is root-equivalent, so there is no default endpoint: without one the plugin is `needs-configuration`.
Settings (config provider `docker`, section `settings`): `endpoint`, `tlsCa`, `tlsCert`, `tlsKey`, `tlsVerify`,
`hosts`, `readOnly`, `hide`, `protect`, `timeoutSeconds`, `composeRoots`, `allowUnprotected`.

The contract is `docs/superpowers/specs/2026-12-04-docker-plugin-design.md` in the web-cli repository.
