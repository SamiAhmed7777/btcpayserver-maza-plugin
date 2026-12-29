using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace BTCPayServer.Plugins.Maza.Services;

public static class MazaEvidence
{
    public const decimal UnitsPerMaza = 100000000m;
    public const long MaxUnits = 240000000000000000L;
    public static bool IsHash(string? s) => s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static string Hash(JsonElement obj, string key)
    {
        var s = obj.GetProperty(key).GetString();
        if (!IsHash(s)) throw new FormatException("Invalid MAZA hash");
        return s!;
    }
    public static long Units(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var coins)
            || coins <= 0 || coins > MaxUnits / UnitsPerMaza)
            throw new FormatException("Invalid MAZA amount");
        var atoms = coins * UnitsPerMaza;
        if (atoms != decimal.Truncate(atoms)) throw new FormatException("Fractional MAZA atom");
        return checked((long)atoms);
    }
    /// <summary>
    /// Decode a legacy P2PKH address of <paramref name="chain"/> into its output script.
    /// The decoded version byte must equal the chain's own prefix; an address of another
    /// network is rejected instead of being accepted on a leading-character shortcut.
    /// </summary>
    public static string RecipientScript(string address, MazaChain chain)
    {
        const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        if (address.Length is < 26 or > 35 || address[0] == '1') throw new FormatException("Invalid MAZA address");
        var n = BigInteger.Zero;
        foreach (var c in address)
        {
            var k = alphabet.IndexOf(c);
            if (k < 0) throw new FormatException("Invalid Base58");
            n = n * 58 + k;
        }
        var b = n.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (b.Length != 25 || b[0] != chain.PubKeyHashPrefix
            || !SHA256.HashData(SHA256.HashData(b.AsSpan(0,21))).AsSpan(0,4).SequenceEqual(b.AsSpan(21)))
            throw new FormatException($"Not a MAZA {chain.Name} legacy P2PKH address");
        return "76a914" + Convert.ToHexString(b.AsSpan(1,20)).ToLowerInvariant() + "88ac";
    }
    public static bool MatchesReceive(JsonElement row, string address)
    {
        if (row.ValueKind != JsonValueKind.Object) throw new FormatException("Malformed wallet row");
        var category = row.GetProperty("category").GetString();
        if (category != "receive") return false;
        if (!row.TryGetProperty("ishoney", out var honey) || honey.ValueKind != JsonValueKind.False)
            throw new FormatException("Unexpected reward or missing Hive flag");
        return row.TryGetProperty("address", out var destination) && destination.GetString() == address;
    }
    public static bool MatchesOwnership(JsonElement row, string address, string account, bool watchOnly, MazaChain chain)
    {
        var script = RecipientScript(address, chain);
        return row.ValueKind == JsonValueKind.Object
            && row.TryGetProperty("isvalid", out var valid) && valid.ValueKind == JsonValueKind.True
            && row.TryGetProperty("ismine", out var mine) && mine.ValueKind == (watchOnly ? JsonValueKind.False : JsonValueKind.True)
            && row.TryGetProperty("iswatchonly", out var watch) && watch.ValueKind == (watchOnly ? JsonValueKind.True : JsonValueKind.False)
            && row.TryGetProperty("address", out var destination) && destination.ValueKind == JsonValueKind.String && destination.GetString() == address
            && row.TryGetProperty("account", out var label) && label.ValueKind == JsonValueKind.String && label.GetString() == account
            && row.TryGetProperty("scriptPubKey", out var spk) && spk.ValueKind == JsonValueKind.String && spk.GetString() == script;
    }

    /// <summary>
    /// Address -> transaction ids that paid it, taken from one complete
    /// <c>listreceivedbyaddress</c> response (the node returns every wallet address in a
    /// single unpaged array, so absence here is evidence of absence). Wallet addresses
    /// that are not legacy P2PKH addresses of this chain are skipped: they can never be
    /// an invoice destination, and every destination is validated separately.
    /// </summary>
    public static Dictionary<string, HashSet<string>> ReceivedIndex(JsonElement rows, MazaChain chain)
    {
        if (rows.ValueKind != JsonValueKind.Array) throw new FormatException("Malformed MAZA received list");
        var index = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object
                || !row.TryGetProperty("address", out var destination) || destination.ValueKind != JsonValueKind.String
                || !row.TryGetProperty("txids", out var txids) || txids.ValueKind != JsonValueKind.Array)
                throw new FormatException("Malformed MAZA received row");
            var address = destination.GetString()!;
            try
            {
                _ = RecipientScript(address, chain);
            }
            catch (FormatException)
            {
                continue;
            }
            if (!index.TryGetValue(address, out var set))
                index[address] = set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var txid in txids.EnumerateArray())
            {
                var id = txid.GetString();
                if (!IsHash(id)) throw new FormatException("Malformed MAZA received txid");
                set.Add(id!);
            }
        }
        return index;
    }

    /// <summary>
    /// Watch-only candidates are the store's own addresses that appear nowhere in the
    /// complete account history. The caller pages that history to exhaustion, so an
    /// address absent from it has never been observed in any wallet transaction.
    /// </summary>
    public static IReadOnlyList<string> UnusedWatchOnlyCandidates(
        JsonElement addresses, IReadOnlyList<JsonElement> history, MazaChain chain)
    {
        if (addresses.ValueKind != JsonValueKind.Array) throw new FormatException("Malformed MAZA address list");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in history)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("category", out var category)
                || category.ValueKind != JsonValueKind.String)
                throw new FormatException("Malformed MAZA account history");
            if (row.TryGetProperty("address", out var destination))
            {
                if (destination.ValueKind != JsonValueKind.String) throw new FormatException("Malformed MAZA history address");
                seen.Add(destination.GetString()!);
            }
            else if (category.GetString() != "move")
                throw new FormatException("Missing MAZA history address");
        }
        var candidates = new SortedSet<string>(StringComparer.Ordinal);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in addresses.EnumerateArray())
        {
            var address = entry.GetString() ?? throw new FormatException("Missing MAZA address");
            _ = RecipientScript(address, chain);
            if (!unique.Add(address)) throw new FormatException("Duplicate MAZA address");
            if (!seen.Contains(address)) candidates.Add(address);
        }
        return candidates.ToArray();
    }
    public static bool CanSettle(int confirmations) => confirmations >= 6;
}
