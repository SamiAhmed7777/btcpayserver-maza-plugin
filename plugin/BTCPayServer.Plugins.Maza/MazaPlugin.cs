using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Hosting;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Maza.Configuration;
using BTCPayServer.Plugins.Maza.Data;
using BTCPayServer.Plugins.Maza.Payments;
using BTCPayServer.Plugins.Maza.Services;
using BTCPayServer.Services.Rates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NBitcoin;

namespace BTCPayServer.Plugins.Maza;

public sealed class MazaPlugin : BaseBTCPayServerPlugin
{
    public override Version Version => new(1, 0, 0);
    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    [
        new() { Identifier = "BTCPayServer", Condition = ">=2.5.1" }
    ];
    public override void Execute(IServiceCollection services)
    {
        var network = new MazaNetwork
        {
            CryptoCode = "MAZA",
            DisplayName = "MazaCoin",
            Divisibility = 8,
            CryptoImagePath = "",
            UriScheme = "maza",
            DefaultRateRules = []
        };
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId("MAZA");
        services.AddDefaultPrettyName(pmi, network.DisplayName);
        services.AddBTCPayNetwork(network);
        services.AddCurrencyData(new CurrencyData
        {
            Code = network.CryptoCode, Name = network.DisplayName,
            Divisibility = network.Divisibility, Symbol = network.CryptoCode, Crypto = true
        });
        services.AddSingleton(ConfigureMaza);
        services.AddSingleton<MazaAddressPool>();
        services.AddSingleton(provider =>
            (IPaymentMethodHandler)ActivatorUtilities.CreateInstance(provider, typeof(MazaPaymentMethodHandler), network));
        services.AddSingleton(provider =>
            (IPaymentLinkExtension)ActivatorUtilities.CreateInstance(provider, typeof(MazaPaymentLinkExtension), network, pmi));
        services.AddSingleton(provider =>
            (ICheckoutModelExtension)ActivatorUtilities.CreateInstance(provider, typeof(MazaCheckoutModelExtension), network, pmi));
        services.AddPluginDbContext<MazaDbContext>();
        services.AddHostedService<MazaListener>();
        services.AddUIExtension("store-category-nav", "/Views/MazaNavExtension.cshtml");
    }
    private static MazaConfiguration ConfigureMaza(IServiceProvider provider)
    {
        var config = provider.GetRequiredService<IConfiguration>();
        var log = provider.GetRequiredService<ILogger<MazaPlugin>>();
        var result = new MazaConfiguration();
        // The host strips the BTCPAY_ prefix. Resolve its actual network using the
        // same configuration function as BTCPay itself (including CLI overrides).
        string? Read(string key) => config[key] ?? config["BTCPAY_" + key];
        static bool IsTrue(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        // Exactly one chain may be enabled, and it must be the chain this BTCPay host runs.
        var enabled = MazaChain.All.Where(c => IsTrue(Read(c.EnableVariable))).ToList();
        var hostNetwork = DefaultConfiguration.GetNetworkType(config);
        Uri.TryCreate(Read("MAZA_DAEMON_URI"), UriKind.Absolute, out var uri);
        var username = Read("MAZA_DAEMON_USERNAME");
        var password = Read("MAZA_DAEMON_PASSWORD");
        var watchOnly = false;
        var reorgWindow = 30;
        if (enabled.Count != 1)
        {
            log.LogWarning("MAZA plugin inactive: enable exactly one of {Variables}",
                string.Join(", ", MazaChain.All.Select(c => c.EnableVariable)));
            return result;
        }
        var chain = enabled[0];
        watchOnly = IsTrue(Read("MAZA_WATCHONLY_" + chain.Name.ToUpperInvariant()));
        if (HostChain(chain) != hostNetwork)
        {
            log.LogWarning("MAZA plugin inactive: {Variable} does not match this host's network {Network}",
                chain.EnableVariable, hostNetwork);
            return result;
        }
        if (!MazaRpcClient.IsAllowedEndpoint(uri) || string.IsNullOrWhiteSpace(username)
            || username.Contains(':') || string.IsNullOrEmpty(password))
        {
            log.LogWarning("MAZA plugin inactive: an authenticated MAZA RPC endpoint is required");
            return result;
        }
        if (int.TryParse(Read("MAZA_REORG_WINDOW_DAYS"), out var days) && days is >= 1 and <= 3650)
        {
            reorgWindow = days;
        }
        result.Items["MAZA"] = new MazaConfigurationItem
        {
            DaemonRpcUri = uri, Username = username, Password = password,
            WatchOnly = watchOnly,
            Chain = chain,
            ReorgWindowDays = reorgWindow
        };
        return result;
    }

    private static ChainName? HostChain(MazaChain chain) => chain.Name switch
    {
        "main" => ChainName.Mainnet,
        "test" => ChainName.Testnet,
        "regtest" => ChainName.Regtest,
        _ => null
    };
}
