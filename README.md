# MazaCoin payment plugin for BTCPay Server

Receive-only MAZA (MAZA) payment plugin for BTCPay Server v2.5.1, published in the official BTCPay Server Plugin Builder directory as `mazacoin`. Not endorsed by BTCPay Server. The plugin never spends: it creates addresses, observes canonical confirmations and records payments.

## What 1.0.0 adds over the 0.2.0 regtest candidate

- **Chain activation.** Mainnet, testnet and regtest are each enabled explicitly (`MAZA_ENABLE_MAIN`, `MAZA_ENABLE_TEST`, `MAZA_ENABLE_REGTEST` — exactly one, and it must match the host's `BTCPAY_NETWORK`). Every daemon connection is verified against the pinned chain identity: chain name, genesis hash and Base58 address version byte (mainnet 50, testnet 88, regtest 140) must agree with the enabled chain. Public networks additionally require connected peers and a completed initial block download; the plugin stays inactive, with a logged warning, rather than running against the wrong chain.
- **Scalable discovery.** Payment discovery uses one wallet-wide `listreceivedbyaddress` index per poll cycle instead of per-invoice history scans; watch-only address discovery pages wallet history instead of bounding it.
- **Long-horizon reorg safety.** Settled invoices are re-verified against canonical blocks for a configurable window (default 30 days, `ReorgWindowDays`) and retracted — payment marked unaccounted, invoice reopened — when a block stops being canonical at its height.
- **Settlement (unchanged contract).** Six canonical confirmations, exact integer atoms only, store-scoped addresses, durable reservations, restart recovery, watch-only and wallet modes.

## Configuration

Environment variables, each readable as `MAZA_*` or `BTCPAY_MAZA_*`:

- `BTCPAY_MAZA_ENABLE_MAIN` / `BTCPAY_MAZA_ENABLE_TEST` / `BTCPAY_MAZA_ENABLE_REGTEST` — exactly one `true`, matching `BTCPAY_NETWORK`.
- `BTCPAY_MAZA_DAEMON_URI` — plaintext RPC is accepted only on a literal loopback address; remote daemons must use TLS.
- `BTCPAY_MAZA_DAEMON_USERNAME` / `BTCPAY_MAZA_DAEMON_PASSWORD`.
- `BTCPAY_MAZA_WATCHONLY_MAIN` / `_TEST` / `_REGTEST` — `true` uses operator-provisioned watch-only addresses (imported outside BTCPay); unset/`false` uses wallet-generated addresses.
- `BTCPAY_MAZA_REORG_WINDOW_DAYS` — how far back settled invoices are re-verified for reorganizations (1–3650, default 30).

## Verification status

Exercised:

- 53 offline evidence vectors: chain identity and pinned genesis hashes, address version bytes and checksums (including cross-network rejection), exact-integer amount parsing, six-confirmation settlement policy, store ownership matching, RPC method allow-list.
- Isolated native regtest acceptance in **both** wallet and watch-only modes, no external peers: exact settlement at six confirmations, pre- and post-settlement reorg retraction and reconfirmation, restart recovery with persisted invoices, and the exact package DLL loaded by stock BTCPay.
- Chain-identity probes against the real Maza Core daemon binaries for **mainnet and testnet** (fresh datadirs, isolated network namespace, zero peers): chain name, genesis hash, legacy address version byte and checksum, `validateaddress`.
- PluginPacker package build and manifest verification (version 1.0.0, host dependency `BTCPayServer >= 2.5.1`).

Never exercised — stated plainly:

- A live-value mainnet economic pilot (real funds, production merchant). Nothing in this release moves value on mainnet; that pilot requires explicit owner authorization.
- Production-scale load, and reorganization horizons beyond the 30-day re-verification window.
- The hosted Builder archive for this version until the repository's hosted acceptance lane runs against it.

## Reproduce development checks

Clone with `--recurse-submodules` (the stock BTCPay source pin is tracked as a submodule). Run `python3 -m unittest discover -s plugin/tests -p 'test_*.py' -v` and `dotnet run --project plugin/tests`. The GitHub Actions workflow builds the pinned host and exact plugin package, audits NuGet dependencies, runs both disposable native regtest payment lifecycles and runs the pinned official Builder worker locally. The deliberately patched native fixture is only for the isolated tests; it must never be deployed as a production node.

### Hosted Builder configuration

- Project: `plugin/BTCPayServer.Plugins.Maza`
- Configuration: Release
- Version: 1.0.0
- Host: BTCPay Server v2.5.1, pinned via submodule

See the official [BTCPay plugin publishing guide](https://docs.btcpayserver.org/Developers/plugins/publishing/). A local build is not hosted acceptance, a security audit or a production certification.

The plugin's adapted TRI scaffolding is attributed in [plugin/NOTICE.md](plugin/NOTICE.md); the native Core fixture patch is separately attributed in [regtest/NOTICE.md](regtest/NOTICE.md).
