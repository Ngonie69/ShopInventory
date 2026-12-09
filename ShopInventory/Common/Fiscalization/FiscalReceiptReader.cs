using Microsoft.Extensions.Logging;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Common.Fiscalization;

/// <summary>
/// Asks the fiscalisation platform what it holds for one SAP document.
/// </summary>
/// <remarks>
/// The read-back counterpart to <see cref="IFiscalizationService"/>. REVMax, the device that filed before the
/// platform, was removed on 2026-12-08 and is never asked: a document only REVMax filed reads as not fiscalised
/// on the platform, as it did when REVMax was switched off.
/// </remarks>
public interface IFiscalReceiptReader
{
    /// <summary>
    /// Looks a document up by its SAP document number.
    /// </summary>
    /// <returns>
    /// A snapshot when the device answered — which may say the document is not fiscalised. Null when
    /// the lookup itself failed, which is different: "we could not find out" must not be recorded as
    /// "not fiscalised".
    /// </returns>
    Task<FiscalReceiptSnapshot?> TryLookupAsync(
        int docNum,
        ReceiptType receiptType,
        ILogger logger,
        CancellationToken cancellationToken);
}

/// <summary>Read-back against the in-house Fiscalisation platform.</summary>
internal sealed class PlatformFiscalReceiptReader : IFiscalReceiptReader
{
    private readonly IFiscalisationApiClient _client;
    private readonly IFiscalDeviceConfigCache _configCache;

    public PlatformFiscalReceiptReader(
        IFiscalisationApiClient client,
        IFiscalDeviceConfigCache configCache)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _configCache = configCache ?? throw new ArgumentNullException(nameof(configCache));
    }

    public Task<FiscalReceiptSnapshot?> TryLookupAsync(
        int docNum,
        ReceiptType receiptType,
        ILogger logger,
        CancellationToken cancellationToken)
        => FiscalReceiptLookup.TryLookupAsync(
            _client, _configCache, docNum, receiptType, logger, cancellationToken);
}
