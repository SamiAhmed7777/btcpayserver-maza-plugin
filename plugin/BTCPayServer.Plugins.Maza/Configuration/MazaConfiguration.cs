using BTCPayServer.Plugins.Maza.Services;

namespace BTCPayServer.Plugins.Maza.Configuration;

public class MazaConfigurationItem
{
    public Uri? DaemonRpcUri { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public bool WatchOnly { get; set; }
    public MazaChain? Chain { get; set; }
    /// <summary>How far back settled invoices are re-verified for reorganizations.</summary>
    public int ReorgWindowDays { get; set; } = 30;
}

public class MazaConfiguration
{
    public Dictionary<string, MazaConfigurationItem> Items { get; } = new();

    public MazaConfigurationItem? Get(string cryptoCode)
    {
        return Items.TryGetValue(cryptoCode, out var item) ? item : null;
    }
}
