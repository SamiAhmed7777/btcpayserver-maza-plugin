# MazaCoin payment plugin for BTCPay Server

Development source for a receive-only MAZA plugin. **Do not install on production or use real funds.** Published in the official BTCPay Server Plugin Builder directory as `mazacoin` v0.2.0 (host BTCPay Server 2.5.1); not endorsed by BTCPay Server.

This candidate packs against pinned stock BTCPay Server v2.5.1 and includes an isolated regtest laboratory for two wallet modes: wallet-generated fixture addresses and operator-provisioned watch-only addresses. Only the explicit regtest opt-in is available. The watch-only path forbids address creation and spending calls, rejects previously observed addresses, checks exact store labels and output scripts, monitors canonical confirmations, and uses durable invoice/address reservations. Full production activation, scalability, long-horizon reorganization and mainnet consensus acceptance remain outstanding.

## Reproduce development checks

Clone with `--recurse-submodules` (the stock BTCPay source pin is tracked as a submodule). Run `python3 -m unittest discover -s plugin/tests -p 'test_*.py' -v`. The GitHub Actions workflow builds the pinned host and exact plugin package, audits NuGet dependencies, runs both disposable native regtest payment lifecycles and runs the pinned official Builder worker locally. The deliberately patched native fixture is only for the isolated tests; it must never be deployed as a production node.

### Hosted Builder configuration (once the candidate is verified)

- Project: `plugin/BTCPayServer.Plugins.Maza`
- Configuration: Release
- Version: 0.2.0 development candidate
- Host: BTCPay Server v2.5.1, pinned via submodule

See the official [BTCPay plugin publishing guide](https://docs.btcpayserver.org/Developers/plugins/publishing/). A local build is not hosted acceptance, a security audit or a production certification.

The plugin's adapted TRI scaffolding is attributed in [plugin/NOTICE.md](plugin/NOTICE.md); the native Core fixture patch is separately attributed in [regtest/NOTICE.md](regtest/NOTICE.md).
