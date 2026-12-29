using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace BTCPayServer.Plugins.Maza.Services;

public sealed class MazaRpcException(string message) : Exception(message) { }

public sealed class MazaRpcClient : IDisposable
{
    private const int HistoryPageSize = 500;
    private const int MaxHistoryPages = 400;
    private readonly HttpClient http;
    private readonly Uri uri;
    private readonly string auth;
    private int nextId;
    public MazaChain Chain { get; }
    public bool WatchOnly { get; }
    private static readonly HashSet<string> Methods = new(StringComparer.Ordinal)
    {
        "getblockchaininfo", "getblockhash", "getconnectioncount", "getnewaddress",
        "validateaddress", "listtransactions", "listreceivedbyaddress", "gettransaction",
        "getblock", "getrawmempool", "decoderawtransaction", "getaddressesbyaccount"
    };
    /// <summary>
    /// Plaintext HTTP is accepted only for a literal loopback IP, so a hostname cannot be
    /// remapped to another host. TLS is accepted for any host the operator configured.
    /// </summary>
    public static bool IsAllowedEndpoint(Uri? uri) => uri is { IsAbsoluteUri: true }
        && uri.UserInfo == "" && uri.AbsolutePath == "/" && uri.Query == "" && uri.Fragment == ""
        && (uri.Scheme == "https" || (uri.Scheme == "http"
            && IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip)));

    public MazaRpcClient(Uri uri, string? user, string? password, MazaChain chain, bool watchOnly = false)
    {
        if (!IsAllowedEndpoint(uri) || string.IsNullOrWhiteSpace(user) || user.Contains(':')
            || string.IsNullOrEmpty(password))
            throw new ArgumentException("Only an authenticated MAZA RPC endpoint is accepted");
        this.uri = uri;
        Chain = chain;
        WatchOnly = watchOnly;
        auth = Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password));
        http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 64 * 1024 * 1024 };
    }
    public static bool IsAllowedMethod(string method, bool watchOnly) =>
        Methods.Contains(method) && (!watchOnly || method != "getnewaddress")
        && (watchOnly || method != "getaddressesbyaccount");

    public async Task<JsonElement> CallAsync(string method, object?[] args, CancellationToken ct = default)
    {
        if (!IsAllowedMethod(method, WatchOnly)) throw new ArgumentException("Unsupported RPC method for MAZA wallet mode");
        var id = Interlocked.Increment(ref nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var req = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "1.0", id, method, @params = args }),
                Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", auth);
        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) throw new MazaRpcException($"MAZA RPC {method} failed (HTTP {(int)resp.StatusCode})");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.GetProperty("id").GetString() != id ||
            root.GetProperty("error").ValueKind != JsonValueKind.Null ||
            !root.TryGetProperty("result", out var result) || result.ValueKind == JsonValueKind.Null)
            throw new MazaRpcException($"Invalid MAZA RPC {method} response");
        return result.Clone();
    }

    /// <summary>
    /// Prove the daemon is the chain the operator enabled: same network id, same genesis
    /// block, self-consistent tip, and a usable view of that network. A regtest laboratory
    /// must stay peerless; a public network must be connected and past initial download.
    /// </summary>
    public async Task<(long Height, string Hash)> RequireChainAsync(CancellationToken ct = default)
    {
        var info = await CallAsync("getblockchaininfo", [], ct);
        var hash = MazaEvidence.Hash(info, "bestblockhash");
        var height = info.GetProperty("blocks").GetInt64();
        var peers = (await CallAsync("getconnectioncount", [], ct)).GetInt32();
        var synced = info.TryGetProperty("initialblockdownload", out var ibd) && ibd.ValueKind == JsonValueKind.False;
        if (info.GetProperty("chain").GetString() != Chain.Name || height < 0 ||
            (await CallAsync("getblockhash", [0], ct)).GetString() != Chain.GenesisHash ||
            (await CallAsync("getblockhash", [height], ct)).GetString() != hash ||
            (Chain.RequiresPeers ? peers <= 0 || !synced : peers != 0))
            throw new MazaRpcException($"Not a usable MAZA {Chain.Name} node");
        return (height, hash);
    }

    /// <summary>Current tip, re-read so evidence gathered across a tip change is discarded.</summary>
    public async Task<(long Height, string Hash)> GetTipAsync(CancellationToken ct = default)
    {
        var info = await CallAsync("getblockchaininfo", [], ct);
        var hash = MazaEvidence.Hash(info, "bestblockhash");
        var height = info.GetProperty("blocks").GetInt64();
        if (height < 0 || (await CallAsync("getblockhash", [height], ct)).GetString() != hash)
            throw new MazaRpcException("Changing MAZA chain");
        return (height, hash);
    }

    public async Task<string> GetNewAddressAsync(string account, CancellationToken ct = default)
    {
        if (WatchOnly) throw new MazaRpcException("Watch-only mode cannot create addresses");
        await RequireChainAsync(ct);
        var address = (await CallAsync("getnewaddress", [account, "legacy"], ct)).GetString()
            ?? throw new MazaRpcException("Missing address");
        await VerifyOwnedAddressAsync(address, account, ct);
        return address;
    }
    public async Task VerifyOwnedAddressAsync(string address, string account, CancellationToken ct = default)
    {
        var r = await CallAsync("validateaddress", [address], ct);
        if (!MazaEvidence.MatchesOwnership(r, address, account, WatchOnly, Chain))
            throw new MazaRpcException("Address is not a store-scoped MAZA address of the configured wallet mode");
    }

    /// <summary>
    /// Every address that has received a payment, with the paying transaction ids, from a
    /// single unpaged node response. One call per poll replaces a per-invoice history scan.
    /// </summary>
    public async Task<Dictionary<string, HashSet<string>>> GetReceivedIndexAsync(CancellationToken ct = default)
        => MazaEvidence.ReceivedIndex(await CallAsync("listreceivedbyaddress", [0, false, WatchOnly], ct), Chain);

    /// <summary>
    /// Complete account history, paged to exhaustion. Truncation is never treated as
    /// absence: exceeding the page budget fails closed instead of guessing.
    /// </summary>
    public async Task<IReadOnlyList<JsonElement>> GetAccountHistoryAsync(string account, CancellationToken ct = default)
    {
        var rows = new List<JsonElement>();
        for (var page = 0; page < MaxHistoryPages; page++)
        {
            var result = await CallAsync("listtransactions", [account, HistoryPageSize, page * HistoryPageSize, WatchOnly], ct);
            if (result.ValueKind != JsonValueKind.Array) throw new MazaRpcException("Malformed MAZA account history");
            var count = result.GetArrayLength();
            foreach (var row in result.EnumerateArray()) rows.Add(row.Clone());
            if (count < HistoryPageSize) return rows;
        }
        throw new MazaRpcException("MAZA account history exceeds the bounded scan");
    }

    // The provisioning boundary is outside BTCPay: the node operator imports
    // fresh public addresses under the exact store ID after a completed rescan.
    // Never generate keys, import addresses, or request spending RPCs here.
    public async Task<IReadOnlyList<string>> GetUnusedWatchOnlyAddressesAsync(string account, CancellationToken ct = default)
    {
        if (!WatchOnly) throw new MazaRpcException("Watch-only mode is not enabled");
        var tip = await RequireChainAsync(ct);
        var addresses = await CallAsync("getaddressesbyaccount", [account], ct);
        var history = await GetAccountHistoryAsync(account, ct);
        var unused = MazaEvidence.UnusedWatchOnlyCandidates(addresses, history, Chain);
        foreach (var address in unused) await VerifyOwnedAddressAsync(address, account, ct);
        if (await GetTipAsync(ct) != tip)
            throw new MazaRpcException("Chain changed while discovering MAZA addresses");
        return unused;
    }
    public void Dispose() => http.Dispose();
}
