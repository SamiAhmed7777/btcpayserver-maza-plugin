"""Disposable native plugin acceptance; no production URLs or money."""
import base64
from decimal import Decimal
import json
import hashlib
import os
from pathlib import Path
import secrets
import subprocess
import sys
import time
from urllib.request import build_opener, ProxyHandler, Request
from urllib.error import URLError

tmp = Path(sys.argv[1])
mode = sys.argv[2]
http = build_opener(ProxyHandler({}))
email = "fixture@example.invalid"
password = secrets.token_hex(24) + "Aa1!"
auth = base64.b64encode(f"{email}:{password}".encode()).decode()
key = None
watchonly = os.environ.get("BTCPAY_MAZA_WATCHONLY_REGTEST") == "true"
used_addresses = set()

def public_address():
    # Only an ephemeral 20-byte hash; no real keys, wallet or funds are used.
    alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz"
    payload = bytes([140]) + secrets.token_bytes(20)
    value = int.from_bytes(payload + hashlib.sha256(hashlib.sha256(payload).digest()).digest()[:4], "big")
    address = ""
    while value:
        value, r = divmod(value, 58)
        address = alphabet[r] + address
    return address

def provision_watchonly(store):
    addresses = sorted(public_address() for _ in range(3))
    for address in addresses:
        rpc("importaddress", address, store, "false")
        owner = json.loads(rpc("validateaddress", address))
        assert owner["iswatchonly"] and not owner["ismine"] and owner["account"] == store
    # A previously paid address must never become a new invoice destination.
    rpc("sendtoaddress", addresses[0], "0.1")
    rpc("generate", "1")
    used_addresses.add(addresses[0])
    return addresses[1:]

def api(path, data=None, method=None):
    req = Request("http://127.0.0.1:23002/api/v1/" + path,
                  None if data is None else json.dumps(data).encode(), method=method,
                  headers={"Content-Type": "application/json"})
    if path != "users":
        req.add_header("Authorization", "token " + key if key else "Basic " + auth)
    with http.open(req, timeout=15) as response:
        return json.loads(response.read() or b"null", parse_float=Decimal)

def rpc(*args):
    return subprocess.check_output(["work/core/src/maza-cli", "-regtest",
                                    f"-datadir={tmp}/data", f"-conf={tmp}/data/maza.conf", *args],
                                   text=True, timeout=20).strip()

def wait_for(condition, message):
    deadline = time.monotonic() + 100
    while time.monotonic() < deadline:
        try:
            if condition():
                return
        except URLError:
            pass
        time.sleep(2)
    raise RuntimeError(message)

def ready():
    with http.open("http://127.0.0.1:23002/", timeout=5) as response:
        return response.status == 200

def method(path):
    matches = [m for m in api(path + "/payment-methods?onlyAccountedPayments=false") if m["paymentMethodId"] == "MAZA-CHAIN"]
    assert len(matches) == 1
    return matches[0]

def create(store, amount):
    path = "stores/" + store + "/invoices"
    invoice = api(path, {"amount": amount, "currency": "MAZA"})
    path += "/" + invoice["id"]
    m = method(path)
    assert m["activated"] and Decimal(str(m["amount"])) == Decimal(amount)
    assert not m["payments"] and api(path)["status"] == "New"
    address = m["destination"]
    ownership = json.loads(rpc("validateaddress", address))
    assert ownership["isvalid"] and ownership["ismine"] == (not watchonly) and ownership["iswatchonly"] == watchonly and ownership["account"] == store
    assert address not in used_addresses
    assert m["paymentLink"] == f"maza:{address}?amount={amount}", m["paymentLink"]
    return {"path": path, "address": address, "amount": amount}

def verify(item, conf, status):
    txid = item["txid"]
    assert json.loads(rpc("gettransaction", txid))["confirmations"] == conf
    def observed():
        invoice = api(item["path"])
        if invoice["status"] != status:
            return False
        if Decimal(str(invoice["paidAmount"])) != Decimal(item["amount"]):
            return False
        m = method(item["path"])
        if m["destination"] != item["address"] or len(m["payments"]) != 1:
            return False
        payment, = m["payments"]
        return (Decimal(str(m["paymentMethodPaid"])) == Decimal(item["amount"])
                and payment["id"].startswith(txid + "#")
                and Decimal(str(payment["value"])) == Decimal(item["amount"])
                and payment["status"] == status)
    wait_for(observed, f"Expected exactly one {status} payment at {conf} confirmations")
    print(f"PASS {item['amount']} MAZA at {conf}: {status}; one exact payment row", flush=True)

assert json.loads(rpc("getblockchaininfo"))["chain"] == "regtest"
wait_for(ready, "Stock BTCPay host did not respond")
if mode == "create":
    api("users", {"email": email, "password": password, "isAdministrator": True})
    stores = [api("stores", {"name": name, "defaultCurrency": "MAZA"})["id"]
              for name in ("MAZA fixture A", "MAZA fixture B")]
    provisioned = {s: provision_watchonly(s) for s in stores} if watchonly else {}
    for store in stores:
        api("stores/" + store + "/payment-methods/MAZA-CHAIN",
            {"enabled": True, "config": {"invoiceSettledConfirmationThreshold": 6}}, "PUT")
    permissions = [p + ":" + store for store in stores for p in
                   ("btcpay.store.canviewinvoices", "btcpay.store.cancreateinvoice")]
    result = api("api-keys", {"label": "Disposable MAZA fixture", "permissions": permissions,
                              "expiresAt": int(time.time()) + 7200})
    assert set(result["permissions"]) == set(permissions)
    key = result["apiKey"]
    items = [create(s, a) for s, a in zip(stores, ("1.00000001", "2.5"), strict=True)]
    assert len({i["address"] for i in items}) == 2
    if watchonly:
        for store, invoice in zip(stores, items, strict=True):
            assert invoice["address"] in provisioned[store]
        print("PASS: watch-only addresses scoped to stores; previously paid addresses excluded")
    for item in items:
        item["txid"] = rpc("sendtoaddress", item["address"], item["amount"])
        verify(item, 0, "Processing")
        blocks = json.loads(rpc("generate", "5"))
        verify(item, 5, "Processing")
        if item is items[1]:
            # Preserve the original pre-settlement reorg scenario.
            rpc("invalidateblock", blocks[2])
            verify(item, 2, "Processing")
            blocks = blocks[:2] + json.loads(rpc("generate", "3"))
            verify(item, 5, "Processing")
        rpc("generate", "1")
        verify(item, 6, "Settled")
        if item is items[1]:
            rpc("invalidateblock", blocks[2])
            verify(item, 2, "Processing")
            rpc("generate", "4")
            verify(item, 6, "Settled")
    state = tmp / "state.json"
    state.write_text(json.dumps({"key": key, "items": items, "stores": stores, "provisioned": provisioned, "used_addresses": sorted(used_addresses)}))
    state.chmod(0o600)
    print("PASS: settled, pre- and post-settlement depth retraction and reconfirmation")
elif mode == "restart":
    saved = json.loads((tmp / "state.json").read_text())
    key = saved["key"]
    used_addresses.update(saved["used_addresses"])
    for item in saved["items"]:
        conf = json.loads(rpc("gettransaction", item["txid"]))["confirmations"]
        assert conf >= 6
        verify(item, conf, "Settled")
    fresh = create(saved["stores"][0], "0.00000001")
    assert fresh["address"] not in {i["address"] for i in saved["items"]}
    if watchonly:
        assert fresh["address"] in saved["provisioned"][saved["stores"][0]]
    print("PASS: persisted invoices and fresh one-atom reservation after BTCPay restart")
else:
    raise ValueError("unknown test mode")
