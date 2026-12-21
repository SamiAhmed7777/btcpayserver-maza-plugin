using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace BTCPayServer.Plugins.Maza.Services;

public static class MazaEvidence
{
    public const decimal UnitsPerMaza = 100000000m;
    public const long MaxUnits = 240000000000000000L;
    public const string RegtestGenesis = "57939ce0a96bf42965fee5956528a456d0edfb879b8bd699bcbb4786d27b979d";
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
    public static string RecipientScript(string address)
    {
        const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        if (address.Length is < 26 or > 35 || address[0] == '1') throw new FormatException("Invalid MAZA regtest address");
        var n = BigInteger.Zero;
        foreach (var c in address)
        {
            var k = alphabet.IndexOf(c);
            if (k < 0) throw new FormatException("Invalid Base58");
            n = n * 58 + k;
        }
        var b = n.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (b.Length != 25 || b[0] != 140
            || !SHA256.HashData(SHA256.HashData(b.AsSpan(0,21))).AsSpan(0,4).SequenceEqual(b.AsSpan(21)))
            throw new FormatException("Not a MAZA regtest legacy P2PKH address");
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
    public static bool MatchesOwnership(JsonElement row, string address, string account, bool watchOnly)
    {
        var script = RecipientScript(address);
        return row.ValueKind == JsonValueKind.Object
            && row.TryGetProperty("isvalid", out var valid) && valid.ValueKind == JsonValueKind.True
            && row.TryGetProperty("ismine", out var mine) && mine.ValueKind == (watchOnly ? JsonValueKind.False : JsonValueKind.True)
            && row.TryGetProperty("iswatchonly", out var watch) && watch.ValueKind == (watchOnly ? JsonValueKind.True : JsonValueKind.False)
            && row.TryGetProperty("address", out var destination) && destination.ValueKind == JsonValueKind.String && destination.GetString() == address
            && row.TryGetProperty("account", out var label) && label.ValueKind == JsonValueKind.String && label.GetString() == account
            && row.TryGetProperty("scriptPubKey", out var spk) && spk.ValueKind == JsonValueKind.String && spk.GetString() == script;
    }

    public static IReadOnlyList<string> UnusedWatchOnlyCandidates(JsonElement addresses, JsonElement history)
    {
        // A full bounded history is required to avoid assigning an address with
        // a previously observed payment. An incomplete page is never evidence of absence.
        if (addresses.ValueKind != JsonValueKind.Array || addresses.GetArrayLength() > 500
            || history.ValueKind != JsonValueKind.Array || history.GetArrayLength() >= 501)
            throw new FormatException("MAZA watch-only account exceeds bounded discovery");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in history.EnumerateArray())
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
            _ = RecipientScript(address);
            if (!unique.Add(address)) throw new FormatException("Duplicate MAZA address");
            if (!seen.Contains(address)) candidates.Add(address);
        }
        return candidates.ToArray();
    }
    public static bool CanSettle(int confirmations) => confirmations >= 6;
}
