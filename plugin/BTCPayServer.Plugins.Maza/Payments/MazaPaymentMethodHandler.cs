using System;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Maza.Configuration;
using BTCPayServer.Plugins.Maza.Data;
using BTCPayServer.Plugins.Maza.Services;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Maza.Payments;

public class MazaPaymentMethodHandler : IPaymentMethodHandler
{
    private readonly MazaNetwork _network;
    private readonly MazaConfiguration _configuration;
    private readonly MazaAddressPool _pool;
    private readonly ILogger<MazaPaymentMethodHandler> _logger;

    public MazaPaymentMethodHandler(
        MazaNetwork network,
        MazaConfiguration configuration,
        MazaAddressPool pool,
        ILogger<MazaPaymentMethodHandler> logger)
    {
        _network = network;
        _configuration = configuration;
        _pool = pool;
        _logger = logger;
        PaymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);
    }

    public JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;
    public PaymentMethodId PaymentMethodId { get; }

    public bool IsConfigured => _configuration.Get(_network.CryptoCode)?.DaemonRpcUri is not null;

    private MazaRpcClient? CreateClient()
    {
        var item = _configuration.Get(_network.CryptoCode);
        if (item?.DaemonRpcUri is null || item.Chain is null)
        {
            return null;
        }
        return new MazaRpcClient(item.DaemonRpcUri, item.Username, item.Password, item.Chain, item.WatchOnly);
    }

    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = _network.CryptoCode;
        context.Prompt.Divisibility = _network.Divisibility;
        return Task.CompletedTask;
    }

    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        using var rpc = CreateClient();
        if (rpc is null)
        {
            throw new PaymentMethodUnavailableException("BTCPAY_MAZA_DAEMON_URI is not configured");
        }

        try
        {
            await rpc.RequireChainAsync();
        }
        catch (Exception ex)
        {
            throw new PaymentMethodUnavailableException($"MAZA node is not available: {ex.Message}");
        }

        var invoice = context.InvoiceEntity;
        var address = rpc.WatchOnly
            ? await _pool.FindReservationAsync(invoice.StoreId, invoice.Id)
            : await _pool.ReserveAsync(invoice.StoreId, invoice.Id);
        if (address is null)
        {
            if (rpc.WatchOnly)
            {
                // Only operator-preimported public addresses of this store are
                // eligible; a concurrent reservation cannot reuse an address.
                foreach (var fresh in await rpc.GetUnusedWatchOnlyAddressesAsync(invoice.StoreId))
                {
                    await _pool.AddWatchOnlyAsync(invoice.StoreId, fresh);
                    address = await _pool.ReserveAsync(invoice.StoreId, invoice.Id, onlyAddress: fresh);
                    if (address is not null) break;
                }
            }
            else
            {
                var fresh = await rpc.GetNewAddressAsync(invoice.StoreId);
                await _pool.AddAsync(invoice.StoreId, fresh);
                address = await _pool.ReserveAsync(invoice.StoreId, invoice.Id);
            }
        }
        if (address is null)
        {
            throw new PaymentMethodUnavailableException("No free MAZA address could be reserved");
        }

        await rpc.VerifyOwnedAddressAsync(address, invoice.StoreId);
        var details = new MazaPaymentPromptDetails
        {
            InvoiceSettledConfirmationThreshold = 6
        };

        context.Prompt.Destination = address;
        context.Prompt.Details = JObject.FromObject(details, Serializer);
        context.TrackedDestinations.Add(address);
        _logger.LogInformation("MAZA invoice {InvoiceId} reserved address {Address}", invoice.Id, address);
    }

    public MazaPaymentPromptDetails ParsePaymentMethodConfig(JToken config)
    {
        return new MazaPaymentPromptDetails { InvoiceSettledConfirmationThreshold = 6 };
    }

    object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config) => ParsePaymentMethodConfig(config);

    public MazaPaymentPromptDetails ParsePaymentPromptDetails(JToken details)
    {
        return new MazaPaymentPromptDetails { InvoiceSettledConfirmationThreshold = 6 };
    }

    object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details) => ParsePaymentPromptDetails(details);

    public MazaPaymentData ParsePaymentDetails(JToken details)
    {
        return details.ToObject<MazaPaymentData>(Serializer)
               ?? throw new FormatException($"Invalid {nameof(MazaPaymentData)}");
    }

    object IPaymentMethodHandler.ParsePaymentDetails(JToken details) => ParsePaymentDetails(details);
}
