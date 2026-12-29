namespace BTCPayServer.Plugins.Maza.Services;

/// <summary>
/// MAZA chain parameters copied from the pinned Maza Core <c>src/chainparams.cpp</c>
/// (mainnet / testnet / regtest). The plugin refuses to run against a daemon whose
/// reported chain name, genesis hash or address version byte disagrees with the
/// chain the operator explicitly enabled.
/// </summary>
public sealed record MazaChain(string Name, string GenesisHash, byte PubKeyHashPrefix, bool RequiresPeers)
{
    public static readonly MazaChain Mainnet = new(
        "main", "00000c7c73d8ce604178dae13f0fc6ec0be3275614366d44b1b4b5c6e238c60c", 50, true);
    public static readonly MazaChain Testnet = new(
        "test", "000003ae7f631de18a457fa4fa078e6fa8aff38e258458f8189810de5d62cede", 88, true);
    public static readonly MazaChain Regtest = new(
        "regtest", "57939ce0a96bf42965fee5956528a456d0edfb879b8bd699bcbb4786d27b979d", 140, false);

    public static IReadOnlyList<MazaChain> All { get; } = [Mainnet, Testnet, Regtest];

    public static MazaChain? ByName(string? name) =>
        All.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Environment variable that must be <c>true</c> to enable this chain.</summary>
    public string EnableVariable => "MAZA_ENABLE_" + Name.ToUpperInvariant();
}
