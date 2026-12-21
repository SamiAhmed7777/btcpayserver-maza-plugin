#!/usr/bin/env bash
# Requires a disposable loopback-only network namespace. Not a deployment.
set -euo pipefail
cd "$(dirname "$0")/.."
# sysfs can retain the parent mount's network namespace after unshare --net.
# Query kernel netlink instead, refusing all non-loopback interfaces and routes.
python3 plugin/verify-isolation.py
export LD_LIBRARY_PATH="$PWD/work/core/runtime:${LD_LIBRARY_PATH:-/usr/local/lib}"
tmp=$(mktemp -d)
export PGHOST=127.0.0.1 PGPORT=55432 PGUSER=maza_test HOME="$tmp" DOTNET_CLI_HOME="$tmp"
unset NETWORK
mode="${1:-wallet}"
case "$mode" in
  wallet) export BTCPAY_MAZA_WATCHONLY_REGTEST=false ;;
  watchonly) export BTCPAY_MAZA_WATCHONLY_REGTEST=true ;;
  *) echo 'Unknown wallet test mode' >&2; exit 1 ;;
esac
mkdir "$tmp"/{data,bt,plugins}
corepid= btp=-1
cleanup() {
  result=$?
  set +e
  if (( result )); then
    for log in "$tmp"/{bt,core,pg}.log; do [[ ! -f "$log" ]] || tail -40 "$log"; done
  fi
  [[ "$btp" == -1 ]] || kill "$btp" 2>/dev/null
  [[ -z "$corepid" ]] || kill "$corepid" 2>/dev/null
  wait
  pg_ctl -D "$tmp/pg" -m fast stop >/dev/null 2>&1
  rm -rf -- "$tmp"
}
trap cleanup EXIT
initdb -D "$tmp/pg" -U "$PGUSER" -A trust --locale=C --encoding=UTF8 >/dev/null
pg_ctl -D "$tmp/pg" -o "-h 127.0.0.1 -k '' -p $PGPORT" -l "$tmp/pg.log" start
createdb merchant
rpcpass=$(python3 -c 'import secrets; print(secrets.token_hex(32))')
(umask 077; printf 'rpcuser=fixture\nrpcpassword=%s\n' "$rpcpass" > "$tmp/data/maza.conf")
work/core/src/mazad -regtest -datadir="$tmp/data" -conf="$tmp/data/maza.conf" -server -txindex \
  -rpcbind=127.0.0.1 -bind=127.0.0.1 -connect=0 -dnsseed=0 -discover=0 -listenonion=0 \
  -printtoconsole >"$tmp/core.log" 2>&1 &
corepid=$!
cli=(work/core/src/maza-cli -regtest -datadir="$tmp/data" -conf="$tmp/data/maza.conf")
timeout 60 "${cli[@]}" -rpcwait getblockcount
[[ $("${cli[@]}" getblockhash 0) == 57939ce0a96bf42965fee5956528a456d0edfb879b8bd699bcbb4786d27b979d ]]
[[ $("${cli[@]}" getconnectioncount) == 0 ]]
"${cli[@]}" generate 105 >/dev/null
id=BTCPayServer.Plugins.Maza
archive="$PWD/work/plugin-package/$id/0.2.0/$id.btcpay"
unzip -p "$archive" "$id.dll" > "$tmp/expected.dll"
cp "$archive" "$tmp/plugins/"
printf 'install:%s\n' "$id" > "$tmp/plugins/commands"
export BTCPAY_NODEFAULTCHAIN=true BTCPAY_CHAINS="" BTCPAY_NETWORK=regtest BTCPAY_BIND=127.0.0.1:23002
export BTCPAY_DATADIR="$tmp/bt" BTCPAY_PLUGINDIR="$tmp/plugins"
export BTCPAY_POSTGRES="Host=127.0.0.1;Port=$PGPORT;Username=$PGUSER;Database=merchant"
export BTCPAY_MAZA_ENABLE_REGTEST=true BTCPAY_MAZA_DAEMON_URI=http://127.0.0.1:19443/
export BTCPAY_MAZA_DAEMON_USERNAME=fixture BTCPAY_MAZA_DAEMON_PASSWORD="$rpcpass"
start_btcpay() {
  (
    cd work/btcpayserver/BTCPayServer
    exec dotnet bin/Release/net10.0/BTCPayServer.dll
  ) >"$tmp/bt.log" 2>&1 &
  btp=$!
  for attempt in {1..90}; do
    kill -0 "$btp" || break
    if grep -F "Running plugin $id - 0.2.0" "$tmp/bt.log" >/dev/null &&
       test -s "$tmp/plugins/$id/$id.dll"; then break; fi
    sleep 2
  done
  grep -F "Running plugin $id - 0.2.0" "$tmp/bt.log"
  cmp "$tmp/expected.dll" "$tmp/plugins/$id/$id.dll"
  echo 'PASS: stock BTCPay loaded exact MAZA package DLL'
}
start_btcpay
python3 plugin/checkout.py "$tmp" create
kill "$btp"
wait "$btp" || true
btp=-1
start_btcpay
python3 plugin/checkout.py "$tmp" restart
[[ $("${cli[@]}" getconnectioncount) == 0 ]]
echo 'PASS: isolated native MAZA plugin checkout and restart, no external peers'
