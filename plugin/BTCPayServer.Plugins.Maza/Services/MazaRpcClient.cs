using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace BTCPayServer.Plugins.Maza.Services;

public sealed class MazaRpcException(string message) : Exception(message) { }

public sealed class MazaRpcClient : IDisposable
{
    private readonly HttpClient http;
    private readonly Uri uri;
    private readonly string auth;
    private int nextId;
    public bool WatchOnly { get; }
    private static readonly HashSet<string> Methods = new(StringComparer.Ordinal)
    {
        "getblockchaininfo", "getblockhash", "getconnectioncount", "getnewaddress",
        "validateaddress", "listtransactions", "gettransaction", "getblock",
        "getrawmempool", "decoderawtransaction", "getaddressesbyaccount"
    };
    // Literal loopback only: do not permit a hostname that could be remapped.
    public static bool IsAllowedEndpoint(Uri? uri) => uri is { IsAbsoluteUri: true }
        && uri.Scheme == "http" && uri.Host == "127.0.0.1" && uri.IsLoopback
        && uri.UserInfo == "" && uri.AbsolutePath == "/" && uri.Query == "" && uri.Fragment == "";

    public MazaRpcClient(Uri uri, string? user, string? password, bool watchOnly = false)
    {
        if (!IsAllowedEndpoint(uri) || string.IsNullOrWhiteSpace(user) || user.Contains(':')
            || string.IsNullOrEmpty(password))
            throw new ArgumentException("Only authenticated loopback MAZA regtest RPC is accepted");
        this.uri = uri;
        WatchOnly = watchOnly;
        auth = Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password));
        http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 8 * 1024 * 1024 };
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
    public async Task<(long Height, string Hash)> RequireRegtestAsync(CancellationToken ct = default)
    {
        var info = await CallAsync("getblockchaininfo", [], ct);
        var hash = MazaEvidence.Hash(info, "bestblockhash");
        var height = info.GetProperty("blocks").GetInt64();
        if (info.GetProperty("chain").GetString() != "regtest" || height < 0 ||
            (await CallAsync("getblockhash", [0], ct)).GetString() != MazaEvidence.RegtestGenesis ||
            (await CallAsync("getconnectioncount", [], ct)).GetInt32() != 0 ||
            (await CallAsync("getblockhash", [height], ct)).GetString() != hash)
            throw new MazaRpcException("Wrong, changing or connected MAZA test chain");
        return (height, hash);
    }
    public async Task<string> GetNewAddressAsync(string account, CancellationToken ct = default)
    {
        if (WatchOnly) throw new MazaRpcException("Watch-only mode cannot create addresses");
        await RequireRegtestAsync(ct);
        var address = (await CallAsync("getnewaddress", [account, "legacy"], ct)).GetString()
            ?? throw new MazaRpcException("Missing address");
        await VerifyOwnedAddressAsync(address, account, ct);
        return address;
    }
    public async Task VerifyOwnedAddressAsync(string address, string account, CancellationToken ct = default)
    {
        var r = await CallAsync("validateaddress", [address], ct);
        if (!MazaEvidence.MatchesOwnership(r, address, account, WatchOnly))
            throw new MazaRpcException("Address is not a store-scoped MAZA regtest address of the configured wallet mode");
    }
    // The provisioning boundary is outside BTCPay: the node operator imports
    // fresh public addresses under the exact store ID after a completed rescan.
    // Never generate keys, import addresses, or request spending RPCs here.
    public async Task<IReadOnlyList<string>> GetUnusedWatchOnlyAddressesAsync(string account, CancellationToken ct = default)
    {
        if (!WatchOnly) throw new MazaRpcException("Watch-only mode is not enabled");
        var tip = await RequireRegtestAsync(ct);
        var addresses = await CallAsync("getaddressesbyaccount", [account], ct);
        var history = await CallAsync("listtransactions", [account, 501, 0, true], ct);
        var unused = MazaEvidence.UnusedWatchOnlyCandidates(addresses, history);
        foreach (var address in unused) await VerifyOwnedAddressAsync(address, account, ct);
        if (await RequireRegtestAsync(ct) != tip)
            throw new MazaRpcException("Chain changed while discovering MAZA addresses");
        return unused;
    }
    public void Dispose() => http.Dispose();
}
