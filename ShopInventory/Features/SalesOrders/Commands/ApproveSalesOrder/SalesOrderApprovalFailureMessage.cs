using ShopInventory.Services;

namespace ShopInventory.Features.SalesOrders.Commands.ApproveSalesOrder;

/// <summary>
/// What an approver is told when SAP does not take an order they approved: the wording the approve
/// call has always used, now shared with the background post that reports it later.
/// </summary>
internal static class SalesOrderApprovalFailureMessage
{
    /// <summary>
    /// The reason for a failed approval, as the approve call answered it: a credit refusal and a
    /// rule the order broke in their own words, anything else cleaned of SAP's wrapping.
    /// </summary>
    internal static string Describe(Exception failure, string? customerName, string? customerCode) =>
        failure switch
        {
            CreditLimitExceededException => failure.Message,
            InvalidOperationException => failure.Message,
            _ => Build(failure.GetBaseException().Message, customerName, customerCode)
        };

    internal static string Build(
        string? rawMessage,
        string? customerName = null,
        string? customerCode = null)
    {
        var message = rawMessage?.Trim();
        if (string.IsNullOrWhiteSpace(message))
        {
            return "This sales order could not be approved right now. Please try again.";
        }

        const string createSalesOrderPrefix = "Failed to create sales order:";
        if (message.StartsWith(createSalesOrderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            message = message[createSalesOrderPrefix.Length..].Trim();
        }

        var separatorIndex = message.IndexOf(" - ", StringComparison.Ordinal);
        if (separatorIndex > 0 && int.TryParse(message[..separatorIndex].Trim(), out _))
        {
            message = message[(separatorIndex + 3)..].Trim();
        }

        if (IsInactiveCustomerMessage(message))
        {
            var customerDisplayName = BuildCustomerDisplayName(customerName, customerCode);
            if (!string.IsNullOrWhiteSpace(customerDisplayName))
            {
                return $"This sales order could not be approved because customer {customerDisplayName} is inactive.";
            }
        }

        if (LooksLikeSerializedPayload(message))
        {
            return "This sales order could not be approved because SAP rejected the request. Please review the order details and try again.";
        }

        return $"This sales order could not be approved because {ToSentenceFragment(message)}.";
    }

    private static bool LooksLikeSerializedPayload(string message)
        => message.Contains('{', StringComparison.Ordinal) ||
           message.Contains('}', StringComparison.Ordinal) ||
           message.Contains("\"error\"", StringComparison.OrdinalIgnoreCase);

    private static bool IsInactiveCustomerMessage(string message)
        => message.Contains("customer", StringComparison.OrdinalIgnoreCase)
           && message.Contains("inactive", StringComparison.OrdinalIgnoreCase);

    private static string BuildCustomerDisplayName(string? customerName, string? customerCode)
    {
        var normalizedName = customerName?.Trim();
        var normalizedCode = customerCode?.Trim();

        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            return normalizedCode ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(normalizedCode))
        {
            return normalizedName;
        }

        if (normalizedName.Contains(normalizedCode, StringComparison.OrdinalIgnoreCase))
        {
            return normalizedName;
        }

        return $"{normalizedName} {normalizedCode}";
    }

    private static string ToSentenceFragment(string value)
    {
        var trimmedValue = value.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(trimmedValue))
        {
            return "the request could not be completed";
        }

        return trimmedValue.Length == 1
            ? trimmedValue.ToLowerInvariant()
            : char.ToLowerInvariant(trimmedValue[0]) + trimmedValue[1..];
    }
}
