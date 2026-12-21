using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Client.Models;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Services.Invoices;

namespace BTCPayServer.Plugins.Maza.Payments;

public class MazaCheckoutModelExtension : ICheckoutModelExtension
{
    private readonly MazaNetwork _network;
    private readonly PaymentMethodHandlerDictionary _handlers;
    private readonly IPaymentLinkExtension _paymentLinkExtension;

    public MazaCheckoutModelExtension(
        PaymentMethodId paymentMethodId,
        IEnumerable<IPaymentLinkExtension> paymentLinkExtensions,
        MazaNetwork network,
        PaymentMethodHandlerDictionary handlers)
    {
        PaymentMethodId = paymentMethodId;
        _network = network;
        _handlers = handlers;
        _paymentLinkExtension = paymentLinkExtensions.Single(p => p.PaymentMethodId == PaymentMethodId);
    }

    public PaymentMethodId PaymentMethodId { get; }
    public string Image => _network.CryptoImagePath;
    public string Badge => "";

    public void ModifyCheckoutModel(CheckoutModelContext context)
    {
        if (context.Handler is not MazaPaymentMethodHandler handler)
        {
            return;
        }
        context.Model.CheckoutBodyComponentName = BitcoinCheckoutModelExtension.CheckoutBodyComponentName;
        var details = context.InvoiceEntity.GetPayments(true)
            .Where(p => p.PaymentMethodId == PaymentMethodId)
            .Select(p => p.GetDetails<MazaPaymentData>(handler))
            .Where(p => p is not null)
            .FirstOrDefault();
        if (details is not null)
        {
            context.Model.ReceivedConfirmations = details.ConfirmationCount;
            context.Model.RequiredConfirmations = 6;
        }
        context.Model.InvoiceBitcoinUrl = _paymentLinkExtension.GetPaymentLink(context.Prompt, context.UrlHelper);
        context.Model.InvoiceBitcoinUrlQR = context.Model.InvoiceBitcoinUrl;
    }
}
