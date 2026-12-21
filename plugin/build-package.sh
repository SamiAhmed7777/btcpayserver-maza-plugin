#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
host=work/btcpayserver
id=BTCPayServer.Plugins.Maza
project=plugin/$id
packer=$host/BTCPayServer.PluginPacker
[[ "$(git -C "$host" rev-parse HEAD)" == d77917cc4dc7c67e7be0a2f1694b9c606013209e ]]
[[ -z "$(git -C "$host" status --porcelain --untracked-files=no)" ]]
dotnet run --project plugin/tests -c Release
dotnet build "$project/$id.csproj" -c Release -m:1 -p:CopyLocalLockFileAssemblies=true
dotnet build "$packer/BTCPayServer.PluginPacker.csproj" -c Release -m:1 -p:StaticWebAssetsEnabled=false
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
for name in "$id.dll" "$id.deps.json"; do
  install -m 0644 "$project/bin/Release/net10.0/$name" "$stage/$name"
done
out="$PWD/work/plugin-package"
test ! -e "$out"
mkdir "$out"
dotnet "$packer/bin/Release/net10.0/BTCPayServer.PluginPacker.dll" "$stage" "$id" "$out"
package="$out/$id/0.2.0"
(cd "$package"; sha256sum -c SHA256SUMS)
python3 -m unittest discover -s plugin/tests -p 'test_*.py' -v
python3 plugin/verify-package.py "$stage" "$package/$id.btcpay" "$package/$id.btcpay.json"
printf 'MAZA plugin source %s\nBTCPay host source %s\n' "$(git rev-parse HEAD)" "$(git -C "$host" rev-parse HEAD)" > "$package/BUILD-INFO.txt"
