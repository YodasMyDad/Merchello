using Merchello.Core.Checkout.Services;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Merchello.Filters;

/// <summary>
/// Remembers when a payment request arrived, for <see cref="Merchello.Services.QuoteTotalGuard"/>.
/// Runs as a resource filter: before model binding reads the body.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class RecordPaymentArrivalAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context) => PaymentArrival.Record(context.HttpContext);

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
