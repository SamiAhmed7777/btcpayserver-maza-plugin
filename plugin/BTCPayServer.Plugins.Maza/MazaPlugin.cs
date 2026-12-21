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
    public override Version Version => new(0, 2, 0);
    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    [
        new() { Identifier = "BTCPayServer", Condition = ">=2.5.1" }
    ];
    public override void Execute(IServiceCollection services)
    {
        var network = new MazaNetwork
        {
            CryptoCode = "MAZA",
            DisplayName = "MazaCoin (regtest)",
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
        var enabled = Read("MAZA_ENABLE_REGTEST");
        var watchOnly = string.Equals(Read("MAZA_WATCHONLY_REGTEST"), "true", StringComparison.OrdinalIgnoreCase);
        var hostNetwork = DefaultConfiguration.GetNetworkType(config);
        Uri.TryCreate(Read("MAZA_DAEMON_URI"), UriKind.Absolute, out var uri);
        var username = Read("MAZA_DAEMON_USERNAME");
        var password = Read("MAZA_DAEMON_PASSWORD");
        if (!string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase)
            || hostNetwork != ChainName.Regtest
            || !MazaRpcClient.IsAllowedEndpoint(uri) || string.IsNullOrWhiteSpace(username)
            || username.Contains(':') || string.IsNullOrEmpty(password))
        {
            log.LogWarning("MAZA plugin inactive: explicit regtest-only loopback RPC configuration required");
            return result;
        }
        result.Items["MAZA"] = new MazaConfigurationItem
        {
            DaemonRpcUri = uri, Username = username, Password = password, WatchOnly = watchOnly
        };
        return result;
    }
}
