#!/usr/bin/env bash
# A real start of the demo server and a hello flow over HTTP: create, publish, run, wait for completion. Run by hand:
#   scripts/flows-smoke.sh            (builds nothing: run `dotnet build demo/Demo.csproj` first)
# The server listens on an OS-free port and is stopped by its PID at the end (TERM, then KILL).
set -u
cd "$(dirname "$0")/.."
export DOTNET_ROLL_FORWARD=Major MSBUILDDISABLENODEREUSE=1

PORT=$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()')
DATA=$(mktemp -d)
LOG="$DATA/server.log"
BASE="http://127.0.0.1:$PORT"
PID=""
cleanup() {
  if [ -n "$PID" ] && kill -0 "$PID" 2>/dev/null; then
    kill -TERM "$PID" 2>/dev/null
    for _ in 1 2 3 4 5 6 7 8 9 10; do kill -0 "$PID" 2>/dev/null || break; sleep 0.5; done
    kill -0 "$PID" 2>/dev/null && kill -9 "$PID" 2>/dev/null
  fi
  # dotnet run starts the app as a child: stop whatever still listens on the port
  for p in $(lsof -ti tcp:"$PORT" -sTCP:LISTEN 2>/dev/null); do kill -TERM "$p" 2>/dev/null; sleep 1; kill -9 "$p" 2>/dev/null; done
  rm -rf "$DATA"
}
trap cleanup EXIT

echo "starting the demo on port $PORT"
# The built demo, started directly (the PID is the server's), with a working directory of its own (its qcli-data and demo.db go there)
DLL="$PWD/demo/bin/Debug/net10.0/Demo.dll"
cp -R demo/docs demo/reports "$DATA"/ 2>/dev/null
(cd "$DATA" && exec dotnet "$DLL" --urls "$BASE" --environment Production) >"$LOG" 2>&1 &
PID=$!

for _ in $(seq 1 120); do
  curl -sf "$BASE/api/v1/qcli/version" >/dev/null 2>&1 && break
  kill -0 "$PID" 2>/dev/null || { echo "the server exited:"; tail -30 "$LOG"; exit 1; }
  sleep 0.5
done
curl -sf "$BASE/api/v1/qcli/version" >/dev/null || { echo "the server did not start"; tail -30 "$LOG"; exit 1; }
echo "up: $(curl -s "$BASE/api/v1/qcli/version")"

TOKEN=$(curl -s -X POST "$BASE/api/v1/qcli/auth/login" -H 'content-type: application/json' -d '{"username":"root","password":"root"}' | jq -r .token)
[ -n "$TOKEN" ] && [ "$TOKEN" != null ] || { echo "login failed"; exit 1; }
api() { curl -s -w '\n%{http_code}' -H "authorization: Bearer $TOKEN" -H 'content-type: application/json' "$@"; }

NAME="smoke-$(date +%s)"
DEF='{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"set","type":"control.set","config":{"values":{"text":"Hello, {{ coalesce(trigger.input.name, \"world\") }}!"}}},{"id":"done","type":"control.end","config":{"output":{"greeting":"{{ vars.text }}"}}}],"edges":[{"id":"e1","from":"trigger","to":"set","port":"out"},{"id":"e2","from":"set","to":"done","port":"out"}]}'

echo "steps catalog: $(api "$BASE/api/v1/qcli/flows/steps" | head -n1 | jq -r '[.[].type] | join(",")' | cut -c1-120)..."
CREATE=$(jq -nc --arg name "$NAME" --argjson def "$DEF" '{name:$name,title:"Smoke",definition:$def}')
echo "create:  $(api -X POST "$BASE/api/v1/qcli/flows" -d "$CREATE" | tr -d '\n' | cut -c1-200)"
echo "publish: $(api -X POST "$BASE/api/v1/qcli/flows/$NAME/publish" -d '{"note":"smoke"}' | tr '\n' ' ')"
RUN=$(api -X POST "$BASE/api/v1/qcli/flows/$NAME/run" -d '{"input":{"name":"Ana"}}' | head -n1 | jq -r .runId)
echo "run:     $RUN"
STATUS=""
for _ in $(seq 1 100); do
  BODY=$(api "$BASE/api/v1/qcli/flows/runs/$RUN" | head -n1)
  STATUS=$(echo "$BODY" | jq -r .status)
  case "$STATUS" in completed|failed|cancelled|timed_out) break ;; esac
  sleep 0.2
done
echo "status:  $STATUS"
echo "output:  $(echo "$BODY" | jq -c .output)"
echo "steps:   $(api "$BASE/api/v1/qcli/flows/runs/$RUN/steps" | head -n1 | jq -c '[.items[] | {nodeId, status}]')"
[ "$STATUS" = completed ] && [ "$(echo "$BODY" | jq -r .output.greeting)" = "Hello, Ana!" ] && { echo "OK"; exit 0; }
echo "FAILED"; tail -20 "$LOG"; exit 1
