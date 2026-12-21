using System;
using System.Collections.Generic;
using System.Globalization;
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
/// Regtest-only wallet discovery; settlement requires a stable canonical block and six confirmations.
/// </summary>
public class MazaListener : BackgroundService
{
    private const int PollSeconds = 10;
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
        if (item?.DaemonRpcUri is null)
        {
            return;
        }

        using var rpc = new MazaRpcClient(item.DaemonRpcUri, item.Username, item.Password, item.WatchOnly);
        await rpc.RequireRegtestAsync(ct);

        var monitored = await _invoiceRepository.GetMonitoredInvoices(pmi);
        var byId = monitored.ToDictionary(i => i.Id);

        // GetMonitoredInvoices stops returning an invoice once its payment is settled
        // and the invoice is complete, so a reorganization after settlement would never
        // be seen. Re-check recent invoices that carry a MAZA payment (reorg window).
        try
        {
            var recent = await _invoiceRepository.GetInvoices(new InvoiceQuery
            {
                StartDate = DateTimeOffset.UtcNow.AddHours(-2),
                IncludeArchived = true,
                Take = 200
            });
            foreach (var inv in recent)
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
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MAZA listener recent-invoice scan failed");
        }

        foreach (var invoice in byId.Values)
        {
            var prompt = invoice.GetPaymentPrompt(pmi);
            if (prompt?.Destination is null || !prompt.Activated)
            {
                continue;
            }
            try
            {
                await CheckInvoiceAsync(invoice, prompt, pmi, handler, rpc, ct);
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

    private record Observation(string Id, MazaPaymentData Data, PaymentStatus Status);
    private async Task CheckInvoiceAsync(
        InvoiceEntity invoice, PaymentPrompt prompt, PaymentMethodId pmi,
        MazaPaymentMethodHandler handler, MazaRpcClient rpc, CancellationToken ct)
    {
        var address = prompt.Destination!;
        await rpc.VerifyOwnedAddressAsync(address, invoice.StoreId, ct);
        var tip = await rpc.RequireRegtestAsync(ct);
        var existing = invoice.GetPayments(false).Where(p => p.PaymentMethodId == pmi)
            .ToDictionary(p => p.Id);
        // Query a bounded account-specific wallet history. Truncation never
        // means absence. Independently recheck every known payment, including
        // conflicted entries omitted from listtransactions.
        var rows = await rpc.CallAsync("listtransactions", [invoice.StoreId, 501, 0, rpc.WatchOnly], ct);
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() >= 501)
            throw new MazaRpcException("MAZA wallet history exceeds bounded lab scan");
        var candidates = new HashSet<string>();
        foreach (var row in rows.EnumerateArray())
            if (MazaEvidence.MatchesReceive(row, address)) candidates.Add(MazaEvidence.Hash(row, "txid"));
        foreach (var prior in existing.Values)
        {
            var data = prior.GetDetails<MazaPaymentData>(handler);
            if (data is null || !MazaEvidence.IsHash(data.TransactionId))
                throw new FormatException("Invalid persisted MAZA payment");
            candidates.Add(data.TransactionId);
        }
        var mempool = (await rpc.CallAsync("getrawmempool", [false], ct))
            .EnumerateArray().Select(x => x.GetString() ?? throw new FormatException("Invalid mempool")).ToHashSet();
        if (mempool.Any(x => !MazaEvidence.IsHash(x)))
            throw new FormatException("Malformed MAZA mempool");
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
            var script = MazaEvidence.RecipientScript(address);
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
        if (existing.Keys.Any(id => !observed.ContainsKey(id)) || await rpc.RequireRegtestAsync(ct) != tip)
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
