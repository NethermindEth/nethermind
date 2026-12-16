#!/usr/bin/env bash
set -euo pipefail
T=tools/FrameTxBaseCostBench
WORK="${RUNNER_TEMP:-/tmp}/ftb"
ROUNDS="${FTB_ROUNDS:-15}"
FILLERS="${FTB_FILLERS:-2000000}"
SEED="${GITHUB_RUN_ID:-8141}"
echo "== machine"
nproc
lscpu | grep -E 'Model name|^CPU\(s\)|Thread|MHz' || true
free -g
lsblk || true
mkdir -p "${WORK}"
df -h . "${WORK}"
findmnt -T "${WORK}" || true
git log -1 --format='commit %H'
echo "== build"
dotnet build src/Nethermind/Nethermind.Runner/Nethermind.Runner.csproj -c Release -v q -nologo
dotnet build ${T}/FrameTxBaseCostBench.csproj -c Release -v q -nologo
A="--work ${WORK} --nethermind src/Nethermind/artifacts/bin/Nethermind.Runner/release/nethermind.dll --generator tools/artifacts/bin/FrameTxBaseCostBench/release/FrameTxBaseCostBench.dll --template ${T}/genesis-template.json --fillers ${FILLERS} --rounds ${ROUNDS} --warmup 2"
echo "== generate"
python3 ${T}/bench.py generate ${A}
echo "== init"
python3 ${T}/bench.py init ${A}
echo "== build payloads"
python3 ${T}/bench.py build ${A} | tail -3
du -sh "${WORK}/pristine" "${WORK}/genesis.json" "${WORK}/payloads"
echo "== replay"
python3 ${T}/bench.py replay ${A} --drop-cache --seed "${SEED}" --label allcores
python3 ${T}/bench.py replay ${A} --drop-cache --seed "${SEED}" --label 1core --cpus 1
echo "== summary"
python3 ${T}/bench.py analyze --results "${WORK}"/result-allcores.json "${WORK}"/result-1core.json --out "${WORK}/summary.json"
for f in result-allcores result-1core; do
  echo "== ${f}.json.gz.b64"
  gzip -c "${WORK}/${f}.json" | base64 -w0
  echo
done
echo "== end"
