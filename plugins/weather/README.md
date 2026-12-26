# Qodalis.Cli.Plugin.Weather

Weather plugin for [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet): commands for the
current weather and a 3-day forecast, a REST API for the same data and the Qodalis Console's Weather page, all from the
[Open-Meteo](https://open-meteo.com) API (no key needed).

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.Weather
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.Weather;

builder.Services.AddControllers().AddCli(cli =>
{
    cli.AddWeather(o => o.DefaultLocation = () => "Paris");   // commands, API and Console page
});
```

`AddWeather` options: `DefaultLocation` (read on every command and request; null or blank: London), `HttpClient` (the
client that calls Open-Meteo; tests pass one with a fake handler) and `TimeProvider` (the API cache's clock).
`cli.AddModule(new WeatherModule())` still adds the commands alone, without the API or the page.

## Commands

| Command | Description |
|---|---|
| `weather <location>` | Show current weather for a location (default: London) |
| `weather current <location>` | Show current weather conditions |
| `weather forecast <location>` | Show a 3-day weather forecast |

## Terminal commands

The commands are listed under [Commands](#commands); they need no permission beyond `commands:execute` on a protected
server.

## Parameters

| Parameter | Alias | Description | Default |
|---|---|---|---|
| `--location` | `-l` | City name to get weather for | `London` |

## Example

The web terminal shows a spinner while the server fetches, then a heading and a key-value (current) or a table
(forecast) with number columns. As plain text (MCP, older clients):

```
> weather Paris
Fetching the weather for Paris
Weather for Paris, France
Condition: Partly cloudy
Temperature (°C): 18
Feels like (°C): 17
Humidity (%): 65
Wind (km/h): 12
Wind direction: SW
Visibility (km): 10
Pressure (hPa): 1015
```

`weather forecast Paris` prints a table Date, Condition, Min (°C), Max (°C), Rain (%). A failed fetch is an error
(`Error: failed to fetch weather data: <message>`), exit code 1. `new WeatherModule(defaultLocation, httpClient)` takes
the `HttpClient` that calls Open-Meteo (tests pass one with a fake handler).

## REST API

Mounted under the server's API base, `/api/v1/qcli/weather`. JSON is camelCase; a value Open-Meteo sent no usable number
for is `null` (temperatures, humidity, wind and pressure are whole numbers, visibility has one decimal).

`GET /api/v1/qcli/weather/current?location=<place>`: `location` is optional (missing or blank: the `defaultLocation`
setting, default London).

```json
{ "query": "paris", "location": "Paris, France", "condition": "Partly cloudy", "temperatureC": 12,
  "feelsLikeC": 10, "humidity": 71, "windKmh": 14, "windDirection": "WSW", "visibilityKm": 10,
  "pressureHpa": 1016, "observedAt": "2026-12-03T10:15:00Z" }
```

`query` is the place asked for (after the default was applied), `location` is the place Open-Meteo's geocoder found
(`<name>, <country>`, as the commands print it; a `<lat>,<lon>` place is not geocoded and is named as asked).
`observedAt` is Open-Meteo's observation time (`current.time`, local) converted to UTC with `utc_offset_seconds`, whole
seconds; null when it cannot be parsed. A place can be a name (`Paris`), a name with a country, region or country code
(`Paris, France`: the first result matching it is used) or coordinates (`51.5,-0.12`). The place is geocoded first, then
its forecast fetched.

`GET /api/v1/qcli/weather/forecast?location=<place>&days=<1-3>`: `days` is optional (missing: 3; a blank or repeated `days` is 400).

```json
{ "query": "paris", "location": "Paris, France",
  "days": [ { "date": "2026-12-03", "condition": "Light rain", "minC": 6, "maxC": 11, "rain": 80 } ] }
```

The condition is the WMO weather code of the day as text; `rain` is the day's highest chance of rain (%).

| Status | Body |
|---|---|
| 400 | `{ "error": "location is too long (100 characters at most)" }` |
| 400 | `{ "error": "days must be a number from 1 to 3" }` (forecast) |
| 404 | `{ "error": "place not found: <place>" }`: the geocoder knows no such place |
| 502 | `{ "error": "failed to fetch weather data: <message>" }`: Open-Meteo failed or answered something unusable |

Answers are cached in memory per place (lower-cased, trimmed) for 10 minutes, at most 100 places (the oldest dropped),
and shared by both routes: one Open-Meteo lookup serves both. The commands keep fetching live. On a protected server
(users plugin) the routes need a signed-in caller and no specific permission, like the commands.

## Console page

The package embeds the Console module `@qodalis/console-module-weather` and serves it at `/qcli/modules/weather`:
Weather in the Console's sidebar (group `system`, no permission), with the current conditions, the 3-day forecast,
recent places and a card on the Overview. The build copies the module from the sibling Console repo
(`qodalis-console/modules/weather/dist`), else the npm package installed at the repository root
(`npm install --prefix . @qodalis/console-module-weather`); built without it, the package simply has no page.
`cli.ConfigureConsoleModule("weather", fileProvider)` serves another build, and `null` leaves the page out.

## Install from the Console or in code

The package declares an entry point (`WeatherPluginEntry`, plugin id `weather`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry; either
way it brings the commands, the API and the Console page:

```csharp
cli.AddPlugin<WeatherPluginEntry>(new { defaultLocation = "Paris" });
```

Its settings (config provider `weather` unless noted; code options are their defaults, saved settings override them):
`defaultLocation` (default London), read on every command and API request. A required setting without a value lists the plugin as `needs-configuration` with `missing`; see
[Server plugins](../../README.md#server-plugins-from-code-or-the-console).

## Health

Open-Meteo is listed in the server's health list at start as `weather` (name `Weather`, description `Open-Meteo`): `unknown` until the first call, `ok` after an answer (an unknown place is an answer), `failing` when a call cannot reach Open-Meteo or it answers 5xx. The commands and the API share the one watched client. The entry leaves the list when the server stops.

## License

MIT

## Attribution

Weather data by Open-Meteo.com (CC BY 4.0)
