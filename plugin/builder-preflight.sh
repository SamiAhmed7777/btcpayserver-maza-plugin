#!/usr/bin/env bash
# Run the upstream Builder worker locally on a disposable Linux amd64 runner.
# No registry push, hosted Builder login, or deployment.
set -euo pipefail
cd "$(dirname "$0")/.."
worker=5adb980bef898619f1f68cc3ece32868dd6e74e0
host=d77917cc4dc7c67e7be0a2f1694b9c606013209e
id=BTCPayServer.Plugins.Maza
[[ $(git -C work/btcpayserver rev-parse HEAD) == "$host" ]]
[[ -z $(git -C work/btcpayserver status --porcelain --untracked-files=no) ]]
# Candidate source must be committed in a disposable local checkout only.
[[ -z $(git status --porcelain --untracked-files=no) ]]
git ls-files --error-unmatch "plugin/$id/$id.csproj" >/dev/null
scratch=$(mktemp -d)
container=
cleanup() {
    if [[ -n "$container" ]]; then docker rm -fv "$container" >/dev/null || true; fi
    rm -rf "$scratch"
}
trap cleanup EXIT
mkdir -p "$scratch/source/work/btcpayserver" "$scratch/result"
git archive HEAD plugin | tar -xf - -C "$scratch/source"
git -C work/btcpayserver archive HEAD | tar -xf - -C "$scratch/source/work/btcpayserver"
chmod -R a+rX "$scratch/source"
git init -q "$scratch/worker"
git -C "$scratch/worker" fetch --depth=1 https://github.com/btcpayserver/btcpayserver-plugin-builder.git "$worker"
git -C "$scratch/worker" checkout -q --detach "$worker"
docker build --platform linux/amd64 --iidfile "$scratch/image" \
    -f "$scratch/worker/Dockerfile.worker" "$scratch/worker/PluginBuilder"
image=$(cat "$scratch/image")
printf 'MAZA source: %s\nHost source: %s\nWorker source: %s\nWorker image: %s\n' "$(git rev-parse HEAD)" "$host" "$worker" "$image"
[[ $(docker run --rm -e TMPDIR=/tmp --entrypoint dotnet "$image" --version) == 10.0.400 ]]
container=$(docker create --cap-drop=ALL --security-opt=no-new-privileges \
    --mount "type=bind,src=$scratch/source,dst=/source/repository,readonly" \
    -e "PLUGIN_DIR=plugin/$id" -e BUILD_CONFIG=Release "$image")
docker start -a "$container"
[[ $(docker inspect -f '{{.State.ExitCode}}' "$container") == 0 ]]
docker cp "$container:/build/publish" "$scratch/result/publish"
docker cp "$container:/out" "$scratch/result/out"
python3 plugin/verify-package.py "$scratch/result/publish" \
    "$scratch/result/out/$id.btcpay" "$scratch/result/out/$id.btcpay.json"
echo 'PASS local Builder worker package verification (not hosted Builder acceptance)'
