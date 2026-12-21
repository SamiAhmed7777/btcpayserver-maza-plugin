using System.Text.Json;
using System.Security.Cryptography;
using System.Numerics;
using BTCPayServer.Plugins.Maza.Services;

int passed = 0;
void Check(bool value, string name) {
    if (!value) throw new Exception(name);
    Console.WriteLine("PASS " + name);
    passed++;
}
JsonElement J(string s) => JsonDocument.Parse(s).RootElement.Clone();
bool Reject(Action a) { try { a(); return false; } catch (FormatException) { return true; } }
string Address(byte prefix)
{
    const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    var bytes = Enumerable.Repeat((byte)0x12, 21).ToArray();
    bytes[0] = prefix;
    var payload = bytes.Concat(SHA256.HashData(SHA256.HashData(bytes)).Take(4)).ToArray();
    var n = new BigInteger(payload, true, true);
    var s = "";
    while (n > 0) { n = BigInteger.DivRem(n, 58, out var r); s = alphabet[(int)r] + s; }
    return s;
}
var addr = Address(140);
Check(MazaEvidence.RecipientScript(addr) == "76a914" + string.Concat(Enumerable.Repeat("12",20)) + "88ac", "regtest P2PKH");
Check(Reject(() => MazaEvidence.RecipientScript(Address(50))), "reject mainnet");
Check(Reject(() => MazaEvidence.RecipientScript(addr[..^1] + (addr[^1] == '1' ? '2' : '1'))), "reject checksum mutation");
Check(MazaEvidence.Units(J("1.00000001")) == 100000001L, "exact one atom");
Check(MazaEvidence.Units(J("0.00000001")) == 1L, "minimum atom");
Check(Reject(() => MazaEvidence.Units(J("0.000000001"))), "reject fractional atom");
Check(Reject(() => MazaEvidence.Units(J("-1"))), "reject negative");
Check(Reject(() => MazaEvidence.Units(J("2400000000.00000001"))), "reject above supply");
Check(MazaEvidence.MatchesReceive(J($"{{\"category\":\"receive\",\"ishoney\":false,\"address\":\"{addr}\"}}"),addr), "ordinary receive");
Check(!MazaEvidence.MatchesReceive(J("{\"category\":\"generate\",\"ishoney\":false}"),addr), "ignore reward");
Check(!MazaEvidence.MatchesReceive(J("{\"category\":\"send\",\"ishoney\":false}"),addr), "ignore send row");
Check(Reject(() => MazaEvidence.MatchesReceive(J($"{{\"category\":\"receive\",\"ishoney\":true,\"address\":\"{addr}\"}}"),addr)), "reject Hive reward");
Check(!MazaEvidence.CanSettle(0) && !MazaEvidence.CanSettle(5) && MazaEvidence.CanSettle(6) && !MazaEvidence.CanSettle(-1), "six-confirmation gate");
Check(MazaRpcClient.IsAllowedEndpoint(new Uri("http://127.0.0.1:19443/")), "allow literal loopback");
foreach (var url in new[] { "http://localhost:19443/", "http://192.0.2.1/", "https://127.0.0.1/", "http://user@127.0.0.1/", "http://127.0.0.1/path", "http://127.0.0.1/?q=1", "http://127.0.0.1/#fragment" })
    Check(!MazaRpcClient.IsAllowedEndpoint(new Uri(url)), "reject " + url);
JsonElement Owned(bool mine, bool watched, string account) => JsonSerializer.SerializeToElement(new {
    isvalid = true, ismine = mine, iswatchonly = watched, address = addr, account,
    scriptPubKey = MazaEvidence.RecipientScript(addr)
});
Check(MazaEvidence.MatchesOwnership(Owned(false,true,"storeA"), addr, "storeA", true), "accept exact watch-only store address");
Check(!MazaEvidence.MatchesOwnership(Owned(true,false,"storeA"), addr, "storeA", true), "reject spendable address in watch-only mode");
Check(!MazaEvidence.MatchesOwnership(Owned(true,true,"storeA"), addr, "storeA", true), "reject ambiguous ownership");
Check(!MazaEvidence.MatchesOwnership(Owned(false,true,"storeB"), addr, "storeA", true), "reject another store");
Check(!MazaEvidence.MatchesOwnership(Owned(false,true,"storeA"), addr, "storeA", false), "reject watch-only in wallet mode");
Check(MazaEvidence.MatchesOwnership(Owned(true,false,"storeA"), addr, "storeA", false), "retain lab wallet mode");
Check(!MazaEvidence.MatchesOwnership(J("{}"), addr, "storeA", true), "reject incomplete ownership");
var addrList = JsonSerializer.SerializeToElement(new[] { addr });
Check(MazaEvidence.UnusedWatchOnlyCandidates(addrList,J("[]")).SequenceEqual(new[] { addr }), "unused address candidate");
Check(MazaEvidence.UnusedWatchOnlyCandidates(addrList,JsonSerializer.SerializeToElement(new[] { new { category="receive", address=addr } })).Count == 0, "exclude already funded address");
Check(Reject(() => MazaEvidence.UnusedWatchOnlyCandidates(addrList,J("[{}]"))), "reject missing history category");
Check(Reject(() => MazaEvidence.UnusedWatchOnlyCandidates(addrList,JsonSerializer.SerializeToElement(Enumerable.Repeat(new {category="move"},501)))), "reject capped history");
Check(Reject(() => MazaEvidence.UnusedWatchOnlyCandidates(JsonSerializer.SerializeToElement(new[] {addr,addr}),J("[]"))), "reject duplicates");
Check(!MazaRpcClient.IsAllowedMethod("getnewaddress",true) && MazaRpcClient.IsAllowedMethod("getnewaddress",false), "watch-only discovery cannot generate wallet keys");
Check(MazaRpcClient.IsAllowedMethod("getaddressesbyaccount",true) && !MazaRpcClient.IsAllowedMethod("getaddressesbyaccount",false), "watch-only account discovery only");
foreach (var command in new[] {"importaddress", "dumpprivkey", "sendtoaddress", "sendrawtransaction", "walletpassphrase", "signrawtransaction"})
    Check(!MazaRpcClient.IsAllowedMethod(command,true) && !MazaRpcClient.IsAllowedMethod(command,false), "deny " + command);
Console.WriteLine($"{passed} MAZA evidence tests passed");
