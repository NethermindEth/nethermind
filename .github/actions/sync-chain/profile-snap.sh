#!/usr/bin/env bash
# Samples the Nethermind process during the snap ranges phase: a CPU sampling trace, runtime counters and per-thread
# CPU at a few progress points. Runs in the background; writes everything to $1 and touches $1/done when finished.
set -u

out="$1"
container="${2:-sedge-execution-client}"
window_seconds="${3:-120}"
thresholds=(10 35 60 85)
mkdir -p "$out"
log="$out/profiler.log"
exec >>"$log" 2>&1

tools="$out/tools"
dotnet tool install dotnet-trace --version '9.*' --tool-path "$tools" || echo "dotnet-trace install failed"
dotnet tool install dotnet-counters --version '9.*' --tool-path "$tools" || echo "dotnet-counters install failed"

dll() { find "$tools/.store/$1" -name "$1.dll" -path '*tools*' | head -n 1; }
trace_dll=$(dll dotnet-trace)
counters_dll=$(dll dotnet-counters)
echo "trace: $trace_dll counters: $counters_dll"

until docker inspect "$container" >/dev/null 2>&1; do sleep 10; done
docker cp "$tools/.store" "$container:/tmp/profile-tools" || echo "copy tools failed"
c_trace="/tmp/profile-tools/${trace_dll#"$tools/.store/"}"
c_counters="/tmp/profile-tools/${counters_dll#"$tools/.store/"}"

in_container() { docker exec -e DOTNET_ROLL_FORWARD=Major "$container" dotnet "$@"; }

pid=""
until [ -n "$pid" ]; do
  sleep 10
  pid=$(in_container "$c_trace" ps 2>/dev/null | grep -i nethermind | grep -o '[0-9]\+' | head -n 1)
done
echo "nethermind pid in container: $pid"

thread_stats() { docker exec "$container" sh -c "cat /proc/$pid/task/*/stat; echo; cat /proc/stat | head -n 1; cat /proc/$pid/io 2>/dev/null; cat /proc/loadavg" > "$1"; }

progress() {
  docker logs --since 2m "$container" 2>&1 | sed 's/\x1b\[[0-9;]*m//g' | grep -o 'State Ranges (Phase 1 of 2): ( *[0-9.]*' | tail -n 1 | grep -o '[0-9.]*$'
}

deadline=$(( $(date +%s) + 8 * 3600 ))
for threshold in "${thresholds[@]}"; do
  while :; do
    [ "$(date +%s)" -gt "$deadline" ] && { echo "deadline reached"; touch "$out/done"; exit 0; }
    if docker logs --since 2m "$container" 2>&1 | sed 's/\x1b\[[0-9;]*m//g' | grep -q 'State Ranges (Phase 1 of 2) finished'; then
      echo "ranges finished before $threshold %"; touch "$out/done"; exit 0
    fi
    p=$(progress)
    if [ -n "$p" ] && awk -v p="$p" -v t="$threshold" 'BEGIN { exit !(p >= t) }'; then break; fi
    sleep 20
  done

  name="w$threshold"
  echo "$(date -u +%FT%TZ) window $name at $p %"
  thread_stats "$out/$name-threads-start.txt"
  in_container "$c_counters" collect -p "$pid" --refresh-interval 5 --format csv \
    --counters System.Runtime,System.Threading.ThreadPool \
    --duration "00:00:$(printf '%02d' $((window_seconds / 60))):$(printf '%02d' $((window_seconds % 60)))" \
    -o "/tmp/$name-counters.csv" >/dev/null 2>&1 &
  counters_job=$!
  in_container "$c_trace" collect -p "$pid" --profile dotnet-sampled-thread-time,dotnet-common \
    --duration "00:00:$(printf '%02d' $((window_seconds / 60))):$(printf '%02d' $((window_seconds % 60)))" \
    -o "/tmp/$name.nettrace" || echo "trace $name failed"
  wait "$counters_job"
  thread_stats "$out/$name-threads-end.txt"
  docker logs --since "$((window_seconds + 30))s" "$container" > "$out/$name-node.log" 2>&1
  docker cp "$container:/tmp/$name.nettrace" "$out/" && docker exec "$container" rm -f "/tmp/$name.nettrace"
  docker cp "$container:/tmp/$name-counters.csv" "$out/" || true
  echo "$(date -u +%FT%TZ) window $name done"
done

touch "$out/done"
