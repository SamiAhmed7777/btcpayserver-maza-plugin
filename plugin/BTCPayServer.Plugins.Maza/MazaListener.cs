using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Maza.Configuration;
using BTCPayServer.Plugins.Maza.Payments;
using BTCPayServer.Plugins.Maza.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Maza;

/// <summary>
/// Wallet discovery and settlement for the enabled MAZA chain. A payment counts only while
/// its block is the canonical block at that height, and only at six confirmations.
/// </summary>
public class MazaListener : BackgroundService
{
    private const int PollSeconds = 10;
    private const int PageSize = 200;
    private const int MaxReorgPages = 50;
    private const decimal UnitsPerMaza = MazaEvidence.UnitsPerMaza;

    private readonly InvoiceRepository _invoiceRepository;
    private readonly EventAggregator _eventAggregator;
    private readonly PaymentService _paymentService;
    private readonly PaymentMethodHandlerDictionary _handlers;
    private readonly MazaConfiguration _configuration;
    private readonly ILogger<MazaListener> _logger;

    public MazaListener(
        InvoiceRepository invoiceRepository,
        EventAggregator eventAggregator,
        PaymentService paymentService,
        PaymentMethodHandlerDictionary handlers,
        MazaConfiguration configuration,
        ILogger<MazaListener> logger)
    {
        _invoiceRepository = invoiceRepository;
        _eventAggregator = eventAggregator;
        _paymentService = paymentService;
        _handlers = handlers;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MAZA listener poll failed");
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(PollSeconds), stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId("MAZA");
        if (!_handlers.TryGetValue(pmi, out var h))
        {
            return;
        }
        var handler = (MazaPaymentMethodHandler)h;
        var item = _configuration.Get("MAZA");
        if (item?.DaemonRpcUri is null || item.Chain is null)
        {
            return;
        }

        using var rpc = new MazaRpcClient(item.DaemonRpcUri, item.Username, item.Password, item.Chain, item.WatchOnly);
        await rpc.RequireChainAsync(ct);

        var monitored = await _invoiceRepository.GetMonitoredInvoices(pmi);
        var byId = monitored.ToDictionary(i => i.Id);
        await AddReorgWindowInvoicesAsync(byId, pmi, item, ct);

        // One wallet-wide call per poll yields every address that has ever been paid,
        // with its paying transaction ids; no per-invoice history scan is needed.
        var received = await rpc.GetReceivedIndexAsync(ct);
        var mempool = (await rpc.CallAsync("getrawmempool", [false], ct))
            .EnumerateArray().Select(x => x.GetString() ?? throw new FormatException("Invalid mempool")).ToHashSet();
        if (mempool.Any(x => !MazaEvidence.IsHash(x)))
            throw new FormatException("Malformed MAZA mempool");

        foreach (var invoice in byId.Values)
        {
            var prompt = invoice.GetPaymentPrompt(pmi);
            if (prompt?.Destination is null || !prompt.Activated)
            {
                continue;
            }
            try
            {
                await CheckInvoiceAsync(invoice, prompt, pmi, handler, rpc, received, mempool, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MAZA listener failed for invoice {InvoiceId}", invoice.Id);
            }
        }
    }

    /// <summary>
    /// GetMonitoredInvoices stops returning an invoice once its payment settles and the
    /// invoice completes, so a reorganization after settlement would never be seen. Re-check
    /// every invoice in the reorg window that carries a MAZA payment, however old.
    /// </summary>
    private async Task AddReorgWindowInvoicesAsync(
        Dictionary<string, InvoiceEntity> byId, PaymentMethodId pmi, MazaConfigurationItem item, CancellationToken ct)
    {
        var start = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, item.ReorgWindowDays));
        try
        {
            for (var page = 0; page < MaxReorgPages; page++)
            {
                var batch = await _invoiceRepository.GetInvoices(new InvoiceQuery
                {
                    StartDate = start,
                    IncludeArchived = true,
                    Skip = page * PageSize,
                    Take = PageSize
                }, ct);
                foreach (var inv in batch)
                {
                    if (byId.ContainsKey(inv.Id))
                    {
                        continue;
                    }
                    var p = inv.GetPaymentPrompt(pmi);
                    if (p?.Destination is null || !p.Activated)
                    {
                        continue;
                    }
                    if (!inv.GetPayments(false).Any(x => x.PaymentMethodId == pmi))
                    {
                        continue;
                    }
                    byId[inv.Id] = inv;
                }
                if (batch.Length < PageSize)
                {
                    return;
                }
            }
            _logger.LogWarning(
                "MAZA reorg window scan stopped at {Pages} pages; older invoices are not re-verified this poll",
                MaxReorgPages);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "MAZA listener reorg-window scan failed");
        }
    }

    private record Observation(string Id, MazaPaymentData Data, PaymentStatus Status);
    private async Task CheckInvoiceAsync(
        InvoiceEntity invoice, PaymentPrompt prompt, PaymentMethodId pmi,
        MazaPaymentMethodHandler handler, MazaRpcClient rpc,
        IReadOnlyDictionary<string, HashSet<string>> received, HashSet<string> mempool, CancellationToken ct)
    {
        var address = prompt.Destination!;
        await rpc.VerifyOwnedAddressAsync(address, invoice.StoreId, ct);
        var tip = await rpc.GetTipAsync(ct);
        var existing = invoice.GetPayments(false).Where(p => p.PaymentMethodId == pmi)
            .ToDictionary(p => p.Id);
        // Candidates come from the complete wallet-wide received index plus every
        // payment already persisted, so a conflicted row the index omits is rechecked too.
        var candidates = new HashSet<string>();
        if (received.TryGetValue(address, out var paid)) candidates.UnionWith(paid);
        foreach (var prior in existing.Values)
        {
            var data = prior.GetDetails<MazaPaymentData>(handler);
            if (data is null || !MazaEvidence.IsHash(data.TransactionId))
                throw new FormatException("Invalid persisted MAZA payment");
            candidates.Add(data.TransactionId);
        }
        var observed = new Dictionary<string, Observation>();
        foreach (var txid in candidates)
        {
            var tx = await rpc.CallAsync("gettransaction", [txid, rpc.WatchOnly], ct);
            if (MazaEvidence.Hash(tx, "txid") != txid) throw new FormatException("Wrong wallet transaction");
            var conf = tx.GetProperty("confirmations").GetInt32();
            string blockHash = "";
            long height = 0;
            var status = PaymentStatus.Unaccounted;
            if (conf > 0)
            {
                blockHash = MazaEvidence.Hash(tx, "blockhash");
                var block = await rpc.CallAsync("getblock", [blockHash, 1], ct);
                height = block.GetProperty("height").GetInt64();
                if (height < 0 || height > tip.Height || tip.Height - height + 1 != conf
                    || MazaEvidence.Hash(block, "hash") != blockHash
                    || (await rpc.CallAsync("getblockhash", [height], ct)).GetString() != blockHash
                    || !block.GetProperty("tx").EnumerateArray().Any(i => i.GetString() == txid))
                    throw new MazaRpcException("Unstable or unverified canonical MAZA evidence");
                status = MazaEvidence.CanSettle(conf) ? PaymentStatus.Settled : PaymentStatus.Processing;
            }
            else if (conf == 0 && mempool.Contains(txid)) status = PaymentStatus.Processing;

            // The wallet omits conflicted receives from details. For a known
            // payment, explicit conflict or verified nonmembership is enough to
            // mark it unaccounted; never invent a new row for an orphan.
            if (status == PaymentStatus.Unaccounted)
            {
                foreach (var prior in existing.Values)
                {
                    var data = prior.GetDetails<MazaPaymentData>(handler)!;
                    if (data.TransactionId != txid) continue;
                    observed.Add(prior.Id, new Observation(prior.Id,
                        new MazaPaymentData {
                            TransactionId = txid, OutputIndex = data.OutputIndex,
                            AmountUnits = data.AmountUnits, ConfirmationCount = 0,
                            InvoiceSettledConfirmationThreshold = 6
                        }, status));
                }
                continue;
            }
            // Independently decode the wallet's exact bytes via the pinned native
            // daemon; match a single legacy P2PKH script and the exact atomic value.
            var hex = tx.GetProperty("hex").GetString();
            if (string.IsNullOrEmpty(hex) || hex.Length > 4_000_000) throw new FormatException("Invalid transaction hex");
            var decoded = await rpc.CallAsync("decoderawtransaction", [hex], ct);
            if (MazaEvidence.Hash(decoded, "txid") != txid
                || decoded.GetProperty("vin").EnumerateArray().Any(v => v.TryGetProperty("coinbase", out _)))
                throw new FormatException("Wrong transaction or mining reward");
            var outputs = decoded.GetProperty("vout").EnumerateArray()
                .ToDictionary(v => v.GetProperty("n").GetInt64());
            var script = MazaEvidence.RecipientScript(address, rpc.Chain);
            foreach (var row in tx.GetProperty("details").EnumerateArray())
            {
                if (!MazaEvidence.MatchesReceive(row, address)) continue;
                var index = row.GetProperty("vout").GetInt64();
                var units = MazaEvidence.Units(row.GetProperty("amount"));
                if (index < 0 || !outputs.TryGetValue(index, out var output)
                    || output.GetProperty("scriptPubKey").GetProperty("hex").GetString() != script
                    || MazaEvidence.Units(output.GetProperty("value")) != units)
                    throw new FormatException("MAZA wallet and transaction output disagree");
                var id = $"{txid}#{index}";
                if (existing.TryGetValue(id, out var old) && old.GetDetails<MazaPaymentData>(handler)?.AmountUnits != units)
                    throw new FormatException("Persisted MAZA amount mismatch");
                observed.Add(id, new Observation(id, new MazaPaymentData
                {
                    TransactionId = txid, OutputIndex = index, AmountUnits = units,
                    BlockHash = blockHash, BlockHeight = height,
                    ConfirmationCount = Math.Max(0, conf), InvoiceSettledConfirmationThreshold = 6
                }, status));
            }
        }
        // Do not mutate accounting based on a partial scan, a changing tip, or
        // a historical wallet row disappearing unexpectedly.
        if (existing.Keys.Any(id => !observed.ContainsKey(id)) || await rpc.GetTipAsync(ct) != tip)
            throw new MazaRpcException("Incomplete or changed MAZA payment evidence");
        var updated = new List<PaymentEntity>();
        foreach (var item in observed.Values)
        {
            if (existing.TryGetValue(item.Id, out var prior))
            {
                var before = prior.GetDetails<MazaPaymentData>(handler);
                if (prior.Status != item.Status || before?.ConfirmationCount != item.Data.ConfirmationCount
                    || before?.BlockHash != item.Data.BlockHash)
                {
                    prior.Status = item.Status;
                    prior.Details = JToken.FromObject(item.Data, handler.Serializer);
                    updated.Add(prior);
                }
            }
            else if (item.Status != PaymentStatus.Unaccounted)
            {
                var payment = await _paymentService.AddPayment(new PaymentData
                {
                    Status = item.Status, Amount = item.Data.AmountUnits / UnitsPerMaza,
                    Created = DateTimeOffset.UtcNow, Id = item.Id,
                    Currency = "MAZA", InvoiceDataId = invoice.Id
                }.Set(invoice, handler, item.Data), new HashSet<string> { item.Data.TransactionId });
                if (payment is not null)
                    _eventAggregator.Publish(new InvoiceEvent(invoice, InvoiceEvent.ReceivedPayment) { Payment = payment });
            }
        }
        if (updated.Count > 0) await _paymentService.UpdatePayments(updated);

        // Reconcile automatically settled invoices from persisted host accounting;
        // never reopen manually marked invoices or unrelated payment methods.
        var reopened = false;
        if (existing.Values.Any(x => x.Status != PaymentStatus.Settled))
        {
            var current = await _invoiceRepository.GetInvoice(invoice.Id, true);
            if (current is { Status: InvoiceStatus.Settled } &&
                current.ExceptionStatus != InvoiceExceptionStatus.Marked)
            {
                var unconfirmed = current.GetPayments(false).Where(x => x.Status == PaymentStatus.Processing)
                    .Sum(x => x.InvoicePaidAmount.Net);
                if (current.MinimumNetDue + unconfirmed > 0m)
                {
                    current.Status = InvoiceStatus.Processing;
                    await _invoiceRepository.UpdateInvoiceStatus(current.Id, current.GetInvoiceState());
                    _eventAggregator.Publish(new InvoiceDataChangedEvent(current));
                    reopened = true;
                }
            }
        }
        if (updated.Count > 0 || reopened) _eventAggregator.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
    }
}
