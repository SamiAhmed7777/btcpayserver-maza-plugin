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
var regtest = MazaChain.Regtest;
var mainnet = MazaChain.Mainnet;
var testnet = MazaChain.Testnet;
var addr = Address(140);
Check(MazaEvidence.RecipientScript(addr, regtest) == "76a914" + string.Concat(Enumerable.Repeat("12",20)) + "88ac", "regtest P2PKH");
Check(MazaEvidence.RecipientScript(Address(50), mainnet) == "76a914" + string.Concat(Enumerable.Repeat("12",20)) + "88ac", "mainnet P2PKH");
Check(MazaEvidence.RecipientScript(Address(88), testnet) == "76a914" + string.Concat(Enumerable.Repeat("12",20)) + "88ac", "testnet P2PKH");
Check(Reject(() => MazaEvidence.RecipientScript(Address(50), regtest)), "reject mainnet address on regtest");
Check(Reject(() => MazaEvidence.RecipientScript(Address(140), mainnet)), "reject regtest address on mainnet");
Check(Reject(() => MazaEvidence.RecipientScript(Address(88), mainnet)), "reject testnet address on mainnet");
Check(Reject(() => MazaEvidence.RecipientScript(addr[..^1] + (addr[^1] == '1' ? '2' : '1'), regtest)), "reject checksum mutation");
Check(MazaChain.ByName("main") == mainnet && MazaChain.ByName("REGTEST") == regtest && MazaChain.ByName("signet") is null, "chain lookup");
Check(mainnet.GenesisHash == "00000c7c73d8ce604178dae13f0fc6ec0be3275614366d44b1b4b5c6e238c60c"
    && testnet.GenesisHash == "000003ae7f631de18a457fa4fa078e6fa8aff38e258458f8189810de5d62cede"
    && regtest.GenesisHash == "57939ce0a96bf42965fee5956528a456d0edfb879b8bd699bcbb4786d27b979d", "pinned genesis hashes");
Check(mainnet.RequiresPeers && testnet.RequiresPeers && !regtest.RequiresPeers, "peer policy");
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
Check(MazaRpcClient.IsAllowedEndpoint(new Uri("https://node.example.com:19443/")), "allow TLS endpoint");
foreach (var url in new[] { "http://localhost:19443/", "http://192.0.2.1/", "http://user@127.0.0.1/", "http://127.0.0.1/path", "http://127.0.0.1/?q=1", "http://127.0.0.1/#fragment", "ftp://127.0.0.1/" })
    Check(!MazaRpcClient.IsAllowedEndpoint(new Uri(url)), "reject " + url);
JsonElement Owned(bool mine, bool watched, string account) => JsonSerializer.SerializeToElement(new {
    isvalid = true, ismine = mine, iswatchonly = watched, address = addr, account,
    scriptPubKey = MazaEvidence.RecipientScript(addr, regtest)
});
Check(MazaEvidence.MatchesOwnership(Owned(false,true,"storeA"), addr, "storeA", true, regtest), "accept exact watch-only store address");
Check(!MazaEvidence.MatchesOwnership(Owned(true,false,"storeA"), addr, "storeA", true, regtest), "reject spendable address in watch-only mode");
Check(!MazaEvidence.MatchesOwnership(Owned(true,true,"storeA"), addr, "storeA", true, regtest), "reject ambiguous ownership");
Check(!MazaEvidence.MatchesOwnership(Owned(false,true,"storeB"), addr, "storeA", true, regtest), "reject another store");
Check(!MazaEvidence.MatchesOwnership(Owned(false,true,"storeA"), addr, "storeA", false, regtest), "reject watch-only in wallet mode");
Check(MazaEvidence.MatchesOwnership(Owned(true,false,"storeA"), addr, "storeA", false, regtest), "retain wallet mode");
Check(!MazaEvidence.MatchesOwnership(J("{}"), addr, "storeA", true, regtest), "reject incomplete ownership");
var addrList = JsonSerializer.SerializeToElement(new[] { addr });
var emptyHistory = new List<JsonElement>();
Check(MazaEvidence.UnusedWatchOnlyCandidates(addrList, emptyHistory, regtest).SequenceEqual(new[] { addr }), "unused address candidate");
Check(MazaEvidence.UnusedWatchOnlyCandidates(addrList, new List<JsonElement> { J($"{{\"category\":\"receive\",\"address\":\"{addr}\"}}") }, regtest).Count == 0, "exclude already funded address");
Check(Reject(() => MazaEvidence.UnusedWatchOnlyCandidates(addrList, new List<JsonElement> { J("{}") }, regtest)), "reject missing history category");
Check(Reject(() => MazaEvidence.UnusedWatchOnlyCandidates(JsonSerializer.SerializeToElement(new[] {addr,addr}), emptyHistory, regtest)), "reject duplicates");
var received = MazaEvidence.ReceivedIndex(J($"[{{\"address\":\"{addr}\",\"txids\":[\"{new string('a',64)}\"]}}]"), regtest);
Check(received.Count == 1 && received[addr].Count == 1, "received index maps address to txids");
Check(MazaEvidence.ReceivedIndex(J($"[{{\"address\":\"{Address(50)}\",\"txids\":[]}}]"), regtest).Count == 0, "skip foreign-network address in received index");
Check(Reject(() => MazaEvidence.ReceivedIndex(J($"[{{\"address\":\"{addr}\",\"txids\":[\"nope\"]}}]"), regtest)), "reject malformed received txid");
Check(Reject(() => MazaEvidence.ReceivedIndex(J("[{\"address\":\"x\"}]"), regtest)), "reject malformed received row");
Check(!MazaRpcClient.IsAllowedMethod("getnewaddress",true) && MazaRpcClient.IsAllowedMethod("getnewaddress",false), "watch-only discovery cannot generate wallet keys");
Check(MazaRpcClient.IsAllowedMethod("getaddressesbyaccount",true) && !MazaRpcClient.IsAllowedMethod("getaddressesbyaccount",false), "watch-only account discovery only");
Check(MazaRpcClient.IsAllowedMethod("listreceivedbyaddress",true) && MazaRpcClient.IsAllowedMethod("listreceivedbyaddress",false), "received index readable in both modes");
foreach (var command in new[] {"importaddress", "dumpprivkey", "sendtoaddress", "sendrawtransaction", "walletpassphrase", "signrawtransaction"})
    Check(!MazaRpcClient.IsAllowedMethod(command,true) && !MazaRpcClient.IsAllowedMethod(command,false), "deny " + command);
Console.WriteLine($"{passed} MAZA evidence tests passed");
