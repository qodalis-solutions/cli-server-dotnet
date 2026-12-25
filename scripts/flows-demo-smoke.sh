#!/usr/bin/env bash
# A real start of the demo server and its examples over HTTP: the eleven example flows and hello-from-code are loaded without source errors, roll-dice runs to
# completion, employee-onboarding is started and its tasks are completed as ann and bob, and the five example runtime jobs are listed. Run by hand:
#   scripts/flows-demo-smoke.sh       (builds nothing: run `dotnet build demo/Demo.csproj` first)
# The server listens on an OS-free port and is stopped by its PID at the end (TERM, then KILL).
set -u
cd "$(dirname "$0")/.."
export DOTNET_ROLL_FORWARD=Major MSBUILDDISABLENODEREUSE=1

PORT=$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()')
DATA=$(mktemp -d)
LOG="$DATA/server.log"
BASE="http://127.0.0.1:$PORT"
API="$BASE/api/v1/qcli"
PID=""
FAILS=0
cleanup() {
  if [ -n "$PID" ] && kill -0 "$PID" 2>/dev/null; then
    kill -TERM "$PID" 2>/dev/null
    for _ in 1 2 3 4 5 6 7 8 9 10; do kill -0 "$PID" 2>/dev/null || break; sleep 0.5; done
    kill -0 "$PID" 2>/dev/null && kill -9 "$PID" 2>/dev/null
  fi
  for p in $(lsof -ti tcp:"$PORT" -sTCP:LISTEN 2>/dev/null); do kill -TERM "$p" 2>/dev/null; sleep 1; kill -9 "$p" 2>/dev/null; done
  rm -rf "$DATA"
}
trap cleanup EXIT
check() { # check <description> <condition: 0 = ok>
  if [ "$2" = 0 ]; then echo "  ok   $1"; else echo "  FAIL $1"; FAILS=$((FAILS+1)); fi
}

echo "starting the demo on port $PORT"
DLL="$PWD/demo/bin/Debug/net10.0/Demo.dll"
# the content root is the working directory: the example flows, jobs, docs and reports go with it
cp -R demo/docs demo/reports demo/flows demo/Jobs "$DATA"/ 2>/dev/null
(cd "$DATA" && exec dotnet "$DLL" --urls "$BASE" --environment Production) >"$LOG" 2>&1 &
PID=$!
for _ in $(seq 1 240); do
  curl -sf "$BASE/api/v1/qcli/version" >/dev/null 2>&1 && break
  kill -0 "$PID" 2>/dev/null || { echo "the server exited:"; tail -30 "$LOG"; exit 1; }
  sleep 0.5
done
curl -sf "$API/version" >/dev/null || { echo "the server did not start"; tail -30 "$LOG"; exit 1; }
echo "up: $(curl -s "$API/version")"

login() { curl -s -X POST "$API/sessions" -H 'content-type: application/json' -d "{\"username\":\"$1\",\"password\":\"$2\"}" | jq -r .token; }
ROOT=$(login root root); ANN=$(login ann demo); BOB=$(login bob demo)
for t in "$ROOT" "$ANN" "$BOB"; do [ -n "$t" ] && [ "$t" != null ] || { echo "login failed (root, ann, bob): ${ROOT:0:8} ${ANN:0:8} ${BOB:0:8}"; tail -20 "$LOG"; exit 1; }; done
echo "logged in as root, ann and bob"
get() { curl -s -H "authorization: Bearer $1" "${@:3}" "$2"; }
post() { curl -s -H "authorization: Bearer $1" -H 'content-type: application/json' -X POST "$2" -d "${3:-{\}}"; }

echo "== flows"
FLOWS=$(get "$ROOT" "$API/flows?size=100")
echo "flows loaded: $(echo "$FLOWS" | jq -r '[.items[].name] | sort | join(" ")')"
WANT="employee-onboarding failed-job-alert hello hello-from-code incident-response nightly-report notify-on-call order-fulfilment refund-approval roll-dice weather-check welcome-user"
HAVE=$(echo "$FLOWS" | jq -r '[.items[].name] | sort | join(" ")')
for n in $WANT; do case " $HAVE " in *" $n "*) ;; *) echo "  missing flow $n"; FAILS=$((FAILS+1));; esac; done
check "all 11 examples and hello-from-code are loaded ($(echo "$FLOWS" | jq .total) flows)" "$([ "$(echo "$FLOWS" | jq '[.items[].name] | map(select(IN("employee-onboarding","failed-job-alert","hello","hello-from-code","incident-response","nightly-report","notify-on-call","order-fulfilment","refund-approval","roll-dice","weather-check","welcome-user"))) | length')" = 12 ]; echo $?)"
SRC=$(get "$ROOT" "$API/flows/sources")
echo "sources: $(echo "$SRC" | jq -c '[.[] | {id, flows, error}]')"
check "no source has an error" "$([ "$(echo "$SRC" | jq '[.[] | select(.error != null)] | length')" = 0 ]; echo $?)"

wait_run() { # wait_run <runId> <seconds>: waits for a final status, prints the run
  local body status
  for _ in $(seq 1 $(($2*5))); do
    body=$(get "$ROOT" "$API/flows/runs/$1"); status=$(echo "$body" | jq -r .status)
    case "$status" in completed|failed|cancelled|timed_out) break ;; esac
    sleep 0.2
  done
  echo "$body"
}

echo "== roll-dice"
RUN=$(post "$ROOT" "$API/flows/roll-dice/run" '{"input":{}}' | jq -r .runId)
BODY=$(wait_run "$RUN" 20)
echo "run $RUN: $(echo "$BODY" | jq -c '{status, output}')"
echo "steps: $(get "$ROOT" "$API/flows/runs/$RUN/steps" | jq -c '[.items[] | {nodeId, status}]')"
check "roll-dice completed" "$([ "$(echo "$BODY" | jq -r .status)" = completed ]; echo $?)"

echo "== employee-onboarding (tasks as ann and bob)"
INPUT='{"name":"Eve","email":"eve@example.com","team":"finance","startDate":"2020-01-01T00:00:00Z","manager":"ann"}'
RUN=$(post "$ROOT" "$API/flows/employee-onboarding/run" "{\"input\":$INPUT}" | jq -r .runId)
echo "run: $RUN"
DONE=0
for _ in $(seq 1 120); do
  BODY=$(get "$ROOT" "$API/flows/runs/$RUN"); ST=$(echo "$BODY" | jq -r .status)
  case "$ST" in completed|failed|cancelled|timed_out) break ;; esac
  for who in ANN BOB; do
    TOK=${!who}
    for row in $(get "$TOK" "$API/flows/tasks?run=$RUN" | jq -r '.items[] | select(.status=="open") | "\(.id)|\(.outcomes[0].name // .outcomes[0])"'); do
      id=${row%%|*}; outcome=${row##*|}
      R=$(post "$TOK" "$API/flows/tasks/$id/complete" "{\"outcome\":\"$outcome\"}")
      echo "  $who completed task $id ($outcome): $(echo "$R" | jq -c '{status, outcome: .output.outcome}' 2>/dev/null | cut -c1-120)"
      DONE=$((DONE+1))
    done
  done
  sleep 0.4
done
BODY=$(wait_run "$RUN" 20)
echo "run status: $(echo "$BODY" | jq -c '{status, output}')"
echo "steps: $(get "$ROOT" "$API/flows/runs/$RUN/steps?size=100" | jq -c '[.items[] | {nodeId, status}]' | cut -c1-600)"
check "employee-onboarding completed after $DONE tasks (expected 4: manager + 3 checklist items)" "$([ "$(echo "$BODY" | jq -r .status)" = completed ] && [ "$DONE" = 4 ]; echo $?)"

echo "== runtime jobs"
JOBS=$(get "$ROOT" "$API/jobs")
echo "jobs: $(echo "$JOBS" | jq -c '[(if type=="array" then . else .items end)[] | {id, origin}]' | cut -c1-500)"
check "the 5 example runtime jobs are listed" "$([ "$(echo "$JOBS" | jq '[(if type=="array" then . else .items end)[] | select(.origin=="file")] | length')" = 5 ]; echo $?)"

[ "$FAILS" = 0 ] && { echo "OK"; exit 0; }
echo "FAILED ($FAILS)"; tail -20 "$LOG"; exit 1
