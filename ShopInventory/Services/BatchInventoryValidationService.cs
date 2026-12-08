using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ShopInventory.Services;

/// <summary>
/// What pending reservations hold, for netting off SAP's figures. See <see cref="ReservedQuantityProvider"/>.
/// </summary>
public interface IReservedQuantityProvider
{
    /// <summary>
    /// Gets the total reserved quantity for an item in a warehouse, leaving out the named reservations.
    /// </summary>
    Task<decimal> GetReservedQuantityAsync(
        string itemCode,
        string warehouseCode,
        IReadOnlyCollection<string> disregardedReservationIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the reserved quantity for a specific batch, leaving out the named reservations.
    /// </summary>
    Task<decimal> GetReservedBatchQuantityAsync(
        string itemCode,
        string warehouseCode,
        string batchNumber,
        IReadOnlyCollection<string> disregardedReservationIds,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, decimal>> GetReservedBatchQuantitiesAsync(
        string itemCode,
        string warehouseCode,
        IEnumerable<string> batchNumbers,
        IReadOnlyCollection<string> disregardedReservationIds,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// One reading of each warehouse, shared across the several documents of one posting run.
/// </summary>
/// <remarks>
/// Ordinarily every validation pass reads the warehouses it touches, which is right for a single
/// document and wasteful for a job posting a queue of them: a till pass invoices a minute of sales
/// off the same few items, and read them again per sale. These reads are the ones known to hang for
/// minutes while holding one of six process-wide Service Layer slots.
///
/// <para>
/// What makes sharing safe is <see cref="RecordIssued"/>. Each sale is in SAP before the next is
/// allocated, so a reading held across them is wrong the moment one posts — unless what it took is
/// taken off the reading, which is what the caller does once SAP has confirmed the document. A
/// reading nobody has decremented would hand the next sale stock the last one already had.
/// </para>
///
/// <para>
/// It is a local ledger over one SAP reading, not a substitute for reading SAP. It cannot see what
/// anything outside this run does to the warehouse, and it is not meant to: that was equally true
/// of the per-sale read it replaces, which was stale by the time its own post landed.
/// </para>
/// </remarks>
public interface IStockReadWindow : IDisposable
{
    /// <summary>
    /// Takes what a document has actually issued off the shared reading.
    /// </summary>
    /// <remarks>
    /// Called only once SAP has confirmed the document. Calling it for a post that failed would
    /// understate the warehouse for the rest of the run and refuse a later sale that is fine;
    /// not calling it for one that succeeded is the error that matters, and hands the next sale
    /// stock that is gone.
    /// </remarks>
    void RecordIssued(IReadOnlyList<AllocatedBatchLine> allocatedLines);

    /// <summary>
    /// Throws the shared reading away, so the next document reads SAP afresh.
    /// </summary>
    /// <remarks>
    /// For the case the ledger cannot describe: a post was issued and its outcome is unknown, so
    /// neither deducting nor not deducting is defensible. Guessing either way would be a guess
    /// about stock; re-reading is not.
    /// </remarks>
    void Discard();
}

/// <summary>
/// The window a caller that is posting one document at a time holds: every reading is its own, and
/// there is nothing to decrement or discard.
/// </summary>
public sealed class NoStockReadWindow : IStockReadWindow
{
    public static readonly IStockReadWindow Instance = new NoStockReadWindow();

    private NoStockReadWindow()
    {
    }

    public void RecordIssued(IReadOnlyList<AllocatedBatchLine> allocatedLines)
    {
    }

    public void Discard()
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Service for batch-level inventory validation and auto-allocation for SAP B1 invoicing.
/// Implements FIFO/FEFO strategies and prevents negative batch quantities.
/// </summary>
public interface IBatchInventoryValidationService
{
    /// <summary>
    /// Holds one reading of each warehouse until the returned window is disposed, instead of
    /// reading afresh for every document. See <see cref="IStockReadWindow"/> for what the caller
    /// takes on by asking for this.
    /// </summary>
    IStockReadWindow BeginSharedReadWindow();

    /// <summary>
    /// Stops the named reservations being netted off stock until the returned scope is disposed.
    /// </summary>
    /// <remarks>
    /// For a caller posting the very sales those reservations hold stock for. Pending reservations are
    /// taken off what SAP shows, which is right for every other document and wrong for the one the
    /// reservation belongs to: its own units would be counted as held against itself, and a warehouse
    /// holding exactly enough would refuse it. End-of-day consolidation is that caller, because a
    /// queued invoice keeps its reservation Pending until it expires.
    /// </remarks>
    IDisposable DisregardReservations(IEnumerable<string> reservationIds);

    /// <summary>
    /// Validates and optionally auto-allocates batches for invoice lines.
    /// This is the main entry point for batch validation before posting to SAP.
    /// </summary>
    /// <param name="request">The invoice request to validate</param>
    /// <param name="autoAllocate">Whether to auto-allocate batches using FIFO/FEFO</param>
    /// <param name="strategy">Allocation strategy (FEFO or FIFO)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <param name="checkNonBatchStock">
    /// Whether a line that is neither batch- nor serial-managed is checked against the warehouse's
    /// stock. Off only for a sale that has already happened — a till, vending or van sale, paid for
    /// and fiscalised — where the check cannot prevent anything and a hung read only holds the
    /// invoice back. On for anything asked <i>before</i> the sale exists, including
    /// <c>CounterSapStockCheck</c>: SAP refuses a non-batch line that goes below zero just as it
    /// refuses a batch one, and there the refusal can still stop the receipt. Batch and serial lines
    /// are read either way: there the reading is the selection SAP requires.
    /// </param>
    /// <param name="claimedAhead">
    /// Units SAP still shows in a warehouse that are already spoken for by documents it has not
    /// received — sales taken at a till and not yet posted. Taken off before this document is
    /// allocated, because those documents will reach SAP first and take them: drawn from the batches
    /// soonest to expire first for a batch line, and straight off the issuable figure for a
    /// non-batch one. Only a check made before a sale exists passes this; a document being posted is
    /// allocated against SAP as it stands.
    /// </param>
    /// <returns>Validation result with allocated batches</returns>
    Task<BatchAllocationResult> ValidateAndAllocateBatchesAsync(
        CreateInvoiceRequest request,
        bool autoAllocate = true,
        BatchAllocationStrategy strategy = BatchAllocationStrategy.FEFO,
        CancellationToken cancellationToken = default,
        bool checkNonBatchStock = true,
        IReadOnlyList<StockLedgerLine>? claimedAhead = null);

    /// <summary>
    /// Validates that batch allocations match line quantities (with UoM conversion).
    /// </summary>
    Task<List<BatchValidationErrorDto>> ValidateBatchQuantityMatchAsync(
        CreateInvoiceRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets available batches for an item in a warehouse, sorted by FIFO/FEFO.
    /// </summary>
    Task<List<AvailableBatchDto>> GetAvailableBatchesAsync(
        string itemCode,
        string warehouseCode,
        BatchAllocationStrategy strategy = BatchAllocationStrategy.FEFO,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Performs final pre-post validation with locking.
    /// This should be called immediately before posting to SAP.
    /// </summary>
    /// <param name="request">The invoice about to be posted.</param>
    /// <param name="previouslyAllocatedBatches">
    /// What an earlier pass allocated, for reporting what moved since. It is not a way to skip the
    /// check: passing an allocation used to return success without reading any stock at all, which
    /// left the locks guarding a decision taken before they were held.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<BatchStockValidationResponseDto> PrePostValidationAsync(
        CreateInvoiceRequest request,
        List<AllocatedBatchLine>? previouslyAllocatedBatches = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets UoM conversion factor for an item.
    /// </summary>
    Task<UoMInfoDto?> GetUoMConversionAsync(
        string itemCode,
        string? uomCode,
        int? uomEntry,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks if an item is batch-managed. Throws when SAP cannot answer, rather than reporting
    /// an unmanaged item that would be posted without its batches.
    /// </summary>
    Task<bool> IsBatchManagedItemAsync(
        string itemCode,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks if an item is serial-managed, on the same terms as <see cref="IsBatchManagedItemAsync"/>.
    /// </summary>
    Task<bool> IsSerialManagedItemAsync(
        string itemCode,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Implementation of batch inventory validation service
/// </summary>
public class BatchInventoryValidationService : IBatchInventoryValidationService
{
    private readonly ApplicationDbContext _dbContext;
    private readonly ISAPServiceLayerClient _sapClient;
    private readonly IInventoryLockService _lockService;
    private readonly IOptions<SAPSettings> _settings;
    private readonly ILogger<BatchInventoryValidationService> _logger;
    private readonly IReservedQuantityProvider? _reservedQuantityProvider;
    private readonly HashSet<string> _disregardedReservationIds = new(StringComparer.Ordinal);
    private SharedReadWindow? _sharedWindow;
    private const decimal QuantityTolerance = 0.0001m;

    // Management flags are not cached here: the item read they come from is cached with a
    // lifetime, where a process-wide dictionary held its first answer — right or wrong — until
    // the application restarted.

    /// <param name="dbContext">The application database.</param>
    /// <param name="sapClient">The SAP Service Layer client batch stock is read from.</param>
    /// <param name="lockService">Serialises concurrent claims on the same item and warehouse.</param>
    /// <param name="settings">The SAP settings.</param>
    /// <param name="logger">Where the service logs.</param>
    /// <param name="reservedQuantityProvider">
    /// Null only where a test constructs the service by hand and has no reservations to net off. The
    /// application registers one (<see cref="StockReservationServiceCollectionExtensions.AddStockReservations"/>),
    /// and it must arrive here rather than through a setter: the setter reached one startup instance
    /// of a scoped service, and every instance that did any work netted nothing off.
    /// </param>
    public BatchInventoryValidationService(
        ApplicationDbContext dbContext,
        ISAPServiceLayerClient sapClient,
        IInventoryLockService lockService,
        IOptions<SAPSettings> settings,
        ILogger<BatchInventoryValidationService> logger,
        IReservedQuantityProvider? reservedQuantityProvider = null)
    {
        _dbContext = dbContext;
        _sapClient = sapClient;
        _lockService = lockService;
        _settings = settings;
        _logger = logger;
        _reservedQuantityProvider = reservedQuantityProvider;
    }

    /// <inheritdoc/>
    public IDisposable DisregardReservations(IEnumerable<string> reservationIds)
    {
        var added = reservationIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Where(_disregardedReservationIds.Add)
            .ToList();

        return new DisregardedReservations(_disregardedReservationIds, added);
    }

    private sealed class DisregardedReservations(HashSet<string> disregarded, List<string> added) : IDisposable
    {
        public void Dispose()
        {
            // Only what this scope added, so a nested scope ending does not re-admit an outer one's.
            foreach (var id in added)
            {
                disregarded.Remove(id);
            }

            added.Clear();
        }
    }

    /// <summary>
    /// Gets the reserved quantity for an item, using the provider if available
    /// </summary>
    private async Task<decimal> GetReservedQuantityInternalAsync(
        string itemCode, string warehouseCode, CancellationToken cancellationToken)
    {
        if (_reservedQuantityProvider == null)
            return 0;

        return await _reservedQuantityProvider.GetReservedQuantityAsync(
            itemCode, warehouseCode, _disregardedReservationIds, cancellationToken);
    }

    /// <summary>
    /// Gets the reserved batch quantity for an item, using the provider if available
    /// </summary>
    private async Task<decimal> GetReservedBatchQuantityInternalAsync(
        string itemCode, string warehouseCode, string batchNumber, CancellationToken cancellationToken)
    {
        if (_reservedQuantityProvider == null)
            return 0;

        return await _reservedQuantityProvider.GetReservedBatchQuantityAsync(
            itemCode, warehouseCode, batchNumber, _disregardedReservationIds, cancellationToken);
    }

    private Task<IReadOnlyDictionary<string, decimal>> GetReservedBatchQuantitiesInternalAsync(
        string itemCode,
        string warehouseCode,
        IEnumerable<string> batchNumbers,
        CancellationToken cancellationToken)
    {
        if (_reservedQuantityProvider == null)
        {
            return Task.FromResult<IReadOnlyDictionary<string, decimal>>(
                new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase));
        }

        return _reservedQuantityProvider.GetReservedBatchQuantitiesAsync(
            itemCode,
            warehouseCode,
            batchNumbers,
            _disregardedReservationIds,
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<BatchAllocationResult> ValidateAndAllocateBatchesAsync(
        CreateInvoiceRequest request,
        bool autoAllocate = true,
        BatchAllocationStrategy strategy = BatchAllocationStrategy.FEFO,
        CancellationToken cancellationToken = default,
        bool checkNonBatchStock = true,
        IReadOnlyList<StockLedgerLine>? claimedAhead = null)
    {
        var result = new BatchAllocationResult
        {
            StrategyUsed = strategy,
            BatchesAutoAllocated = autoAllocate
        };

        // Each call is one pass, and each pass reads stock afresh. PrePostValidationAsync runs a
        // second pass under the inventory locks for exactly that reason, so nothing may be carried
        // over from the first.
        BeginStockReadPass();

        if (request.Lines == null || request.Lines.Count == 0)
        {
            return result;
        }

        // Process lines SEQUENTIALLY to avoid EF Core DbContext concurrency issues.
        // DbContext is not thread-safe, so concurrent async operations on the same
        // instance (via Task.WhenAll) cause "A second operation was started on this
        // context instance" errors.
        // A serial number is one physical unit, so no two lines of the document may claim the
        // same one. Batch quantities are reconciled across lines further down, in the aggregate
        // pass; serials have no quantity to aggregate and are tracked here instead.
        var claimedSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (checkNonBatchStock)
        {
            await PrefetchWarehouseStockAsync(request.Lines, cancellationToken);
        }

        await PrefetchWarehouseBatchesAsync(request.Lines, cancellationToken);

        var lineResults = new List<LineValidationResult>();
        for (int i = 0; i < request.Lines.Count; i++)
        {
            var lineResult = await ValidateLineAsync(
                request.Lines[i], i + 1, autoAllocate, strategy, claimedSerials, checkNonBatchStock, cancellationToken);
            lineResults.Add(lineResult);
        }

        // Aggregate results from all validations
        var allocatedLines = new List<AllocatedBatchLine>();
        var errors = new List<BatchValidationErrorDto>();
        var warnings = new List<string>();

        foreach (var lineResult in lineResults.OrderBy(r => r.LineNumber))
        {
            errors.AddRange(lineResult.Errors);
            warnings.AddRange(lineResult.Warnings);
            if (lineResult.AllocatedLine != null)
            {
                allocatedLines.Add(lineResult.AllocatedLine);
            }
        }

        if (errors.Count == 0)
        {
            var aggregateResult = await ValidateAggregateInvoiceAllocationAsync(
                request,
                allocatedLines,
                autoAllocate,
                strategy,
                checkNonBatchStock,
                claimedAhead,
                cancellationToken);

            allocatedLines = aggregateResult.AllocatedLines;
            errors.AddRange(aggregateResult.Errors);
            warnings.AddRange(aggregateResult.Warnings);
        }

        result.TotalLinesValidated = request.Lines.Count;
        result.LinesPassedValidation = allocatedLines.Count;
        result.ValidationErrors = errors;
        result.Warnings = warnings;
        result.AllocatedLines = allocatedLines;

        if (errors.Count > 0)
        {
            result.Suggestions = GenerateSuggestions(errors);
        }

        return result;
    }

    /// <summary>
    /// Validates a single invoice line - called in parallel for each line
    /// </summary>
    private async Task<LineValidationResult> ValidateLineAsync(
        CreateInvoiceLineRequest line,
        int lineNumber,
        bool autoAllocate,
        BatchAllocationStrategy strategy,
        HashSet<string> claimedSerials,
        bool checkNonBatchStock,
        CancellationToken cancellationToken)
    {
        var result = new LineValidationResult { LineNumber = lineNumber };

        // Rule 5: Require explicit WarehouseCode
        if (string.IsNullOrWhiteSpace(line.WarehouseCode))
        {
            result.Errors.Add(CreateError(
                BatchValidationErrorCode.WarehouseRequired,
                lineNumber,
                line.ItemCode ?? "",
                null,
                "",
                line.Quantity,
                0,
                "Warehouse code is required for each invoice line",
                "Specify a warehouse code for this line"));
            return result;
        }

        // A serial-managed item is allocated by unit, not by quantity, and SAP rejects the
        // document unless every unit is named.
        if (await IsSerialManagedItemAsync(line.ItemCode ?? "", cancellationToken))
        {
            return await ValidateSerialLineAsync(
                line, lineNumber, autoAllocate, claimedSerials, cancellationToken);
        }

        // Check if item is batch-managed
        var isBatchManaged = await IsBatchManagedItemAsync(line.ItemCode ?? "", cancellationToken);

        if (!isBatchManaged && !checkNonBatchStock)
        {
            // A sale that has already happened. There is no selection to make for this line, and a
            // stock reading could only hold back the invoice for goods that have left the shop —
            // CON020 sat unposted behind a stock read that hung, for an item SAP needs nothing
            // chosen for. What SAP does with a line that takes stock below zero is SAP's own call.
            var uomInfo = await GetUoMConversionAsync(
                line.ItemCode ?? "",
                line.UoMCode,
                null,
                cancellationToken);
            var conversionFactor = uomInfo?.ConversionFactor ?? 1.0m;

            result.AllocatedLine = new AllocatedBatchLine
            {
                LineNumber = lineNumber,
                ItemCode = line.ItemCode ?? "",
                WarehouseCode = line.WarehouseCode,
                IsBatchManaged = false,
                OriginalRequestedQuantity = line.Quantity,
                TotalQuantityAllocated = line.Quantity * conversionFactor,
                UoMConversionFactor = conversionFactor,
                Batches = new List<AllocatedBatch>()
            };
            return result;
        }

        if (!isBatchManaged)
        {
            // Non-batch item - just validate stock availability
            var stockCheck = await ValidateNonBatchItemStockAsync(
                line.ItemCode ?? "",
                line.WarehouseCode,
                line.Quantity,
                line.UoMCode,
                lineNumber,
                cancellationToken);

            if (stockCheck.error != null)
            {
                result.Errors.Add(stockCheck.error);
            }
            else
            {
                result.AllocatedLine = new AllocatedBatchLine
                {
                    LineNumber = lineNumber,
                    ItemCode = line.ItemCode ?? "",
                    WarehouseCode = line.WarehouseCode,
                    IsBatchManaged = false,
                    OriginalRequestedQuantity = line.Quantity,
                    TotalQuantityAllocated = stockCheck.inventoryQuantity,
                    UoMConversionFactor = stockCheck.conversionFactor,
                    Batches = new List<AllocatedBatch>()
                };
            }
            return result;
        }

        // Rule 1: For batch-managed items, BatchNumbers must be present or auto-allocated
        if (line.BatchNumbers == null || line.BatchNumbers.Count == 0)
        {
            if (!autoAllocate || strategy == BatchAllocationStrategy.Manual)
            {
                result.Errors.Add(CreateError(
                    BatchValidationErrorCode.BatchAllocationRequired,
                    lineNumber,
                    line.ItemCode ?? "",
                    null,
                    line.WarehouseCode,
                    line.Quantity,
                    0,
                    "Batch allocation is required for batch-managed items",
                    "Specify batch numbers or enable auto-allocation"));
                return result;
            }

            var uomInfo = await GetUoMConversionAsync(
                line.ItemCode ?? "",
                line.UoMCode,
                null,
                cancellationToken);
            var conversionFactor = uomInfo?.ConversionFactor ?? 1.0m;

            result.AllocatedLine = new AllocatedBatchLine
            {
                LineNumber = lineNumber,
                ItemCode = line.ItemCode ?? "",
                WarehouseCode = line.WarehouseCode,
                IsBatchManaged = true,
                OriginalRequestedQuantity = line.Quantity,
                TotalQuantityAllocated = line.Quantity * conversionFactor,
                UoMConversionFactor = conversionFactor,
                Batches = new List<AllocatedBatch>()
            };
        }
        else
        {
            // Rule 2: Validate explicit batch allocations
            var validationResult = await ValidateExplicitBatchAllocationsAsync(
                line,
                lineNumber,
                cancellationToken);

            result.Errors.AddRange(validationResult.errors);
            result.Warnings.AddRange(validationResult.warnings);

            if (validationResult.allocatedLine != null && validationResult.errors.Count == 0)
            {
                result.AllocatedLine = validationResult.allocatedLine;
            }
        }

        return result;
    }

    /// <summary>
    /// Helper class to hold individual line validation results for parallel processing
    /// </summary>
    /// <summary>
    /// Validates and, when asked, allocates the serial numbers of one line. SAP counts a serial
    /// number as one unit, so the line needs exactly as many of them as it has units, and no two
    /// lines of the document may name the same one.
    /// </summary>
    /// <remarks>
    /// Unlike batches, serial numbers are not reserved: <see cref="StockReservationEntity"/> holds
    /// batch quantities only. Two documents built at the same time can therefore choose the same
    /// serial number, and the second one to post is the one SAP rejects.
    /// </remarks>
    private async Task<LineValidationResult> ValidateSerialLineAsync(
        CreateInvoiceLineRequest line,
        int lineNumber,
        bool autoAllocate,
        HashSet<string> claimedSerials,
        CancellationToken cancellationToken)
    {
        var result = new LineValidationResult { LineNumber = lineNumber };
        var itemCode = line.ItemCode ?? "";
        var warehouseCode = line.WarehouseCode!;

        var uomInfo = await GetUoMConversionAsync(itemCode, line.UoMCode, null, cancellationToken);
        var conversionFactor = uomInfo?.ConversionFactor ?? 1.0m;
        var unitsNeeded = line.Quantity * conversionFactor;

        if (unitsNeeded != Math.Truncate(unitsNeeded) || unitsNeeded <= 0)
        {
            result.Errors.Add(CreateError(
                BatchValidationErrorCode.InvalidQuantity,
                lineNumber,
                itemCode,
                null,
                warehouseCode,
                unitsNeeded,
                0,
                $"Item {itemCode} is serial-managed, so its quantity must be a whole number of units " +
                $"(got {unitsNeeded})",
                "Order a whole number of units of this item"));
            return result;
        }

        var requiredUnits = (int)unitsNeeded;
        string SerialKey(string serialNumber) => $"{itemCode}|{warehouseCode}|{serialNumber}";

        List<AllocatedSerial> allocated;

        if (line.SerialNumbers is { Count: > 0 })
        {
            allocated = [];
            foreach (var requested in line.SerialNumbers)
            {
                var serialNumber = requested.InternalSerialNumber?.Trim();
                if (string.IsNullOrWhiteSpace(serialNumber))
                {
                    result.Errors.Add(CreateError(
                        BatchValidationErrorCode.BatchAllocationRequired,
                        lineNumber, itemCode, null, warehouseCode, requiredUnits, allocated.Count,
                        $"A serial number is required for every unit of item {itemCode}",
                        "Name each unit being sold"));
                    return result;
                }

                if (!claimedSerials.Add(SerialKey(serialNumber)))
                {
                    result.Errors.Add(CreateError(
                        BatchValidationErrorCode.InsufficientBatchQuantity,
                        lineNumber, itemCode, serialNumber, warehouseCode, requiredUnits, allocated.Count,
                        $"Serial number '{serialNumber}' for item {itemCode} is already allocated to " +
                        $"another line of this document",
                        "A serial number stands for one unit and can be sold once"));
                    return result;
                }

                allocated.Add(new AllocatedSerial
                {
                    InternalSerialNumber = serialNumber,
                    SystemSerialNumber = requested.SystemSerialNumber
                });
            }

            if (allocated.Count != requiredUnits)
            {
                result.Errors.Add(CreateError(
                    BatchValidationErrorCode.BatchQuantityMismatch,
                    lineNumber, itemCode, null, warehouseCode, requiredUnits, allocated.Count,
                    $"The serial selection for item {itemCode} covers {allocated.Count} of {requiredUnits} " +
                    $"units. SAP requires one serial number per unit",
                    $"Name {requiredUnits} serial numbers, or reduce the quantity to {allocated.Count}"));
                return result;
            }
        }
        else if (!autoAllocate)
        {
            result.Errors.Add(CreateError(
                BatchValidationErrorCode.BatchAllocationRequired,
                lineNumber, itemCode, null, warehouseCode, requiredUnits, 0,
                $"Item {itemCode} is serial-managed and requires {requiredUnits} serial number(s)",
                "Name the units being sold, or enable automatic allocation"));
            return result;
        }
        else
        {
            var available = await GetAvailableSerialsAsync(itemCode, warehouseCode, cancellationToken);
            allocated = available
                .Where(serial => claimedSerials.Add(SerialKey(serial.InternalSerialNumber)))
                .Take(requiredUnits)
                .ToList();

            if (allocated.Count < requiredUnits)
            {
                // Put back what this line could not use, so a later line for the same item still
                // sees the serials this one only looked at.
                foreach (var serial in allocated)
                {
                    claimedSerials.Remove(SerialKey(serial.InternalSerialNumber));
                }

                result.Errors.Add(CreateError(
                    BatchValidationErrorCode.InsufficientTotalStock,
                    lineNumber, itemCode, null, warehouseCode, requiredUnits, allocated.Count,
                    $"Insufficient serial numbers for item {itemCode} in warehouse {warehouseCode}. " +
                    $"Need {requiredUnits}, available {allocated.Count}",
                    $"Reduce the quantity to {allocated.Count} or receive more stock"));
                return result;
            }
        }

        result.AllocatedLine = new AllocatedBatchLine
        {
            LineNumber = lineNumber,
            ItemCode = itemCode,
            WarehouseCode = warehouseCode,
            IsBatchManaged = false,
            IsSerialManaged = true,
            OriginalRequestedQuantity = line.Quantity,
            TotalQuantityAllocated = allocated.Count,
            UoMConversionFactor = conversionFactor,
            Serials = allocated
        };
        return result;
    }

    /// <summary>
    /// The serial numbers SAP holds for an item in a warehouse, in a stable order so that two runs
    /// over the same stock allocate the same units.
    /// </summary>
    private async Task<List<AllocatedSerial>> GetAvailableSerialsAsync(
        string itemCode,
        string warehouseCode,
        CancellationToken cancellationToken)
    {
        List<SerialNumber> serials;
        try
        {
            serials = await _sapClient.GetSerialNumbersForItemInWarehouseAsync(
                itemCode, warehouseCode, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not read the serial numbers of item {itemCode} in warehouse {warehouseCode}, " +
                $"so the line cannot be allocated.", ex);
        }

        return serials
            .Where(serial => serial.Quantity > 0)
            .Select(serial => new
            {
                Number = serial.InternalSerialNumber ?? serial.DistNumber,
                serial.SystemNumber
            })
            .Where(serial => !string.IsNullOrWhiteSpace(serial.Number))
            .OrderBy(serial => serial.Number, StringComparer.OrdinalIgnoreCase)
            .Select(serial => new AllocatedSerial
            {
                InternalSerialNumber = serial.Number!,
                SystemSerialNumber = serial.SystemNumber > 0 ? serial.SystemNumber : null
            })
            .ToList();
    }

    private class LineValidationResult
    {
        public int LineNumber { get; set; }
        public List<BatchValidationErrorDto> Errors { get; } = new();
        public List<string> Warnings { get; } = new();
        public AllocatedBatchLine? AllocatedLine { get; set; }
    }

    private sealed class AggregateAllocationResult
    {
        public List<BatchValidationErrorDto> Errors { get; } = new();
        public List<string> Warnings { get; } = new();
        public List<AllocatedBatchLine> AllocatedLines { get; set; } = new();
    }

    private sealed class BatchAvailabilityState
    {
        public AvailableBatchDto Batch { get; set; } = new();
        public decimal EffectiveAvailable { get; set; }
        public decimal RemainingQuantity { get; set; }
    }

    private async Task<AggregateAllocationResult> ValidateAggregateInvoiceAllocationAsync(
        CreateInvoiceRequest request,
        List<AllocatedBatchLine> allocatedLines,
        bool autoAllocate,
        BatchAllocationStrategy strategy,
        bool checkNonBatchStock,
        IReadOnlyList<StockLedgerLine>? claimedAhead,
        CancellationToken cancellationToken)
    {
        var result = new AggregateAllocationResult
        {
            AllocatedLines = allocatedLines.OrderBy(line => line.LineNumber).ToList()
        };

        if (request.Lines == null || request.Lines.Count == 0 || allocatedLines.Count == 0)
            return result;

        var requestLinesByNumber = request.Lines
            .Select((line, index) => new { LineNumber = index + 1, Line = line })
            .ToDictionary(item => item.LineNumber, item => item.Line);

        if (checkNonBatchStock)
        {
            await ValidateAggregateNonBatchStockAsync(result, claimedAhead, cancellationToken);
        }
        await ValidateAndNormalizeAggregateBatchAllocationsAsync(
            result,
            requestLinesByNumber,
            autoAllocate,
            strategy,
            claimedAhead,
            cancellationToken);

        return result;
    }

    /// <param name="claimedAhead">
    /// Units SAP still shows that documents it has not received will take first — the batch side's
    /// <c>claimedAhead</c>, applied here for the same reason. A non-batch line has no batches to draw
    /// them from, so they come straight off the issuable figure. Without this a till checked against
    /// SAP would count the same units twice: once for the sale still waiting to post, and again for
    /// the one at the counter.
    /// </param>
    /// <param name="result">The allocation so far; any shortfall is added to its errors.</param>
    /// <param name="cancellationToken">Cancels the SAP stock reads this makes.</param>
    private async Task ValidateAggregateNonBatchStockAsync(
        AggregateAllocationResult result,
        IReadOnlyList<StockLedgerLine>? claimedAhead,
        CancellationToken cancellationToken)
    {
        // Serial-managed lines are left out: every unit they carry is a serial number claimed once
        // across the whole document, which says more than a quantity comparison could.
        var nonBatchGroups = result.AllocatedLines
            .Where(line => !line.IsBatchManaged && !line.IsSerialManaged)
            .GroupBy(line => BuildStockKey(line.ItemCode, line.WarehouseCode));

        foreach (var nonBatchGroup in nonBatchGroups)
        {
            var groupLines = nonBatchGroup.OrderBy(line => line.LineNumber).ToList();
            if (groupLines.Count == 0)
                continue;

            var itemCode = groupLines[0].ItemCode;
            var warehouseCode = groupLines[0].WarehouseCode;
            var requestedQuantity = groupLines.Sum(line => line.TotalQuantityAllocated);

            try
            {
                // Groups are already one per (item, warehouse), so this asks for the single item it
                // is about. It used to scan OITM/OITW for the whole warehouse and page 500 rows at
                // a time to pick one row out of the result — once per group. Served from the pass
                // memo, because the per-line check above has already asked.
                var stock = await ReadWarehouseStockAsync(itemCode, warehouseCode, cancellationToken);

                if (stock == null)
                {
                    result.Errors.Add(CreateError(
                        BatchValidationErrorCode.ItemNotFound,
                        groupLines[^1].LineNumber,
                        itemCode,
                        null,
                        warehouseCode,
                        requestedQuantity,
                        0,
                        $"Item '{itemCode}' not found in warehouse '{warehouseCode}'",
                        "Check item code and warehouse"));
                    continue;
                }

                var reservedQuantity = await GetReservedQuantityInternalAsync(
                    itemCode,
                    warehouseCode,
                    cancellationToken);
                var issuableQuantity = stock.Issuable;

                // Documents SAP has not received yet will take from this figure before the one being
                // checked reaches it. Floored at zero: a warehouse already oversold has nothing left
                // to promise, and a negative available would read as stock owed rather than absent.
                var claimedAheadQuantity = (claimedAhead ?? [])
                    .Where(claim => string.Equals(claim.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(claim.WarehouseCode, warehouseCode, StringComparison.OrdinalIgnoreCase))
                    .Sum(claim => claim.Quantity);

                var effectiveAvailable = Math.Max(0m, issuableQuantity - reservedQuantity - claimedAheadQuantity);

                if (requestedQuantity > effectiveAvailable + QuantityTolerance)
                {
                    var lineNumbers = string.Join(", ", groupLines.Select(line => line.LineNumber));
                    var held = new List<string> { $"In stock: {issuableQuantity:N4}" };
                    if (reservedQuantity > 0)
                    {
                        held.Add($"Reserved: {reservedQuantity:N4}");
                    }
                    if (claimedAheadQuantity > 0)
                    {
                        held.Add($"Already sold but not yet in SAP: {claimedAheadQuantity:N4}");
                    }

                    var message = held.Count > 1
                        ? $"Combined invoice quantity for item {itemCode} in warehouse {warehouseCode} across lines {lineNumbers} is {requestedQuantity:N4}, available {effectiveAvailable:N4} ({string.Join(", ", held)})"
                        : $"Combined invoice quantity for item {itemCode} in warehouse {warehouseCode} across lines {lineNumbers} is {requestedQuantity:N4}, available {issuableQuantity:N4}";

                    result.Errors.Add(CreateError(
                        BatchValidationErrorCode.InsufficientTotalStock,
                        groupLines[^1].LineNumber,
                        itemCode,
                        stock.ItemName,
                        warehouseCode,
                        requestedQuantity,
                        effectiveAvailable,
                        message,
                        $"Reduce the combined quantity to {Math.Max(0, effectiveAvailable):N4} or transfer more stock"));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "Failed aggregate stock validation for item {ItemCode} in warehouse {WarehouseCode}",
                    itemCode,
                    warehouseCode);

                if (!FailClosed)
                {
                    LogInvoicingBlind(itemCode, warehouseCode, ex);
                    result.Warnings.Add(BuildStockUnknownMessage(itemCode, warehouseCode, ex));
                    continue;
                }

                result.Errors.Add(CreateError(
                    BatchValidationErrorCode.StockUnknown,
                    groupLines[^1].LineNumber,
                    itemCode,
                    null,
                    warehouseCode,
                    requestedQuantity,
                    0,
                    BuildStockUnknownMessage(itemCode, warehouseCode, ex),
                    StockUnknownSuggestion));
            }
        }
    }

    private async Task ValidateAndNormalizeAggregateBatchAllocationsAsync(
        AggregateAllocationResult result,
        Dictionary<int, CreateInvoiceLineRequest> requestLinesByNumber,
        bool autoAllocate,
        BatchAllocationStrategy strategy,
        IReadOnlyList<StockLedgerLine>? claimedAhead,
        CancellationToken cancellationToken)
    {
        var batchGroups = result.AllocatedLines
            .Where(line => line.IsBatchManaged)
            .GroupBy(line => BuildStockKey(line.ItemCode, line.WarehouseCode));

        foreach (var batchGroup in batchGroups)
        {
            var groupLines = batchGroup.OrderBy(line => line.LineNumber).ToList();
            if (groupLines.Count == 0)
                continue;

            var itemCode = groupLines[0].ItemCode;
            var warehouseCode = groupLines[0].WarehouseCode;
            var availableBatches = await GetAvailableBatchesAsync(
                itemCode,
                warehouseCode,
                strategy,
                cancellationToken);

            // A batch read that failed comes back as an empty list, and every line below would then
            // read it as a warehouse with nothing in it: "Insufficient remaining batch stock", which
            // SapFailureClassifier parks in front of a person as a document to re-cut. It is a
            // document to retry. Say so.
            //
            // Not subject to StockGuardFailClosed, unlike the non-batch check. Invoicing blind is an
            // option there because the line can still post without the reading; here the reading IS
            // the selection, and a batch-managed line SAP will refuse cannot be waved through.
            if (availableBatches.Count == 0 &&
                TryGetBatchReadFailure(itemCode, warehouseCode, out var readFailure))
            {
                result.Errors.Add(CreateError(
                    BatchValidationErrorCode.StockUnknown,
                    groupLines[^1].LineNumber,
                    itemCode,
                    null,
                    warehouseCode,
                    groupLines.Sum(line => line.TotalQuantityAllocated),
                    0,
                    BuildStockUnknownMessage(itemCode, warehouseCode, readFailure),
                    StockUnknownSuggestion));
                continue;
            }

            var reservedQuantities = await GetReservedBatchQuantitiesInternalAsync(
                itemCode,
                warehouseCode,
                availableBatches
                    .Select(batch => batch.BatchNumber)
                    .Where(batchNumber => !string.IsNullOrWhiteSpace(batchNumber))
                    .Select(batchNumber => batchNumber!),
                cancellationToken);

            var availabilityStates = new List<BatchAvailabilityState>();
            var availabilityByBatch = new Dictionary<string, BatchAvailabilityState>(StringComparer.OrdinalIgnoreCase);

            foreach (var batch in availableBatches)
            {
                if (string.IsNullOrWhiteSpace(batch.BatchNumber))
                    continue;

                var reservedQuantity = reservedQuantities.GetValueOrDefault(batch.BatchNumber);
                var effectiveAvailable = Math.Max(0, batch.AvailableQuantity - reservedQuantity);
                var state = new BatchAvailabilityState
                {
                    Batch = batch,
                    EffectiveAvailable = effectiveAvailable,
                    RemainingQuantity = effectiveAvailable
                };

                availabilityStates.Add(state);
                availabilityByBatch[batch.BatchNumber] = state;
            }

            // What documents SAP has not yet received will take from these batches before this one
            // reaches it. Drawn from RemainingQuantity, soonest to expire first as their own posts will
            // draw, so the lines below are allocated from what will actually be left.
            var claimedAheadQuantity = (claimedAhead ?? [])
                .Where(claim => string.Equals(claim.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(claim.WarehouseCode, warehouseCode, StringComparison.OrdinalIgnoreCase))
                .Sum(claim => claim.Quantity);

            if (claimedAheadQuantity > 0)
            {
                AllocateFromRemainingBatches(availabilityStates, claimedAheadQuantity);
            }

            var errorsBeforeGroup = result.Errors.Count;
            var explicitLines = groupLines
                .Where(line => HasExplicitBatchNumbers(requestLinesByNumber, line.LineNumber))
                .ToList();

            var explicitBatchRequests = explicitLines
                .SelectMany(line => line.Batches.Select(batch => new
                {
                    line.LineNumber,
                    batch.BatchNumber,
                    Quantity = batch.QuantityAllocated
                }))
                .Where(batch => !string.IsNullOrWhiteSpace(batch.BatchNumber))
                .GroupBy(batch => batch.BatchNumber, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var batchRequestGroup in explicitBatchRequests)
            {
                var requestedQuantity = batchRequestGroup.Sum(batch => batch.Quantity);
                var firstLineNumber = batchRequestGroup.Min(batch => batch.LineNumber);
                var lineNumbers = string.Join(", ", batchRequestGroup
                    .Select(batch => batch.LineNumber)
                    .Distinct()
                    .OrderBy(lineNumber => lineNumber));

                if (!availabilityByBatch.TryGetValue(batchRequestGroup.Key, out var state))
                {
                    result.Errors.Add(CreateError(
                        BatchValidationErrorCode.BatchNotFound,
                        firstLineNumber,
                        itemCode,
                        null,
                        warehouseCode,
                        requestedQuantity,
                        0,
                        $"Batch '{batchRequestGroup.Key}' not found for item {itemCode} in warehouse {warehouseCode}",
                        "Select a valid batch from available batches",
                        availableBatches));
                    continue;
                }

                if (requestedQuantity > state.EffectiveAvailable + QuantityTolerance)
                {
                    result.Errors.Add(CreateError(
                        BatchValidationErrorCode.InsufficientBatchQuantity,
                        firstLineNumber,
                        itemCode,
                        null,
                        warehouseCode,
                        requestedQuantity,
                        state.EffectiveAvailable,
                        $"Combined invoice quantity for batch '{batchRequestGroup.Key}' across lines {lineNumbers} is {requestedQuantity:N4}, available {state.EffectiveAvailable:N4}",
                        $"Reduce the combined batch quantity to {state.EffectiveAvailable:N4} or select another batch",
                        availableBatches));
                    continue;
                }

                state.RemainingQuantity -= requestedQuantity;
            }

            if (result.Errors.Count > errorsBeforeGroup)
                continue;

            var autoAllocatedLines = groupLines
                .Where(line => !HasExplicitBatchNumbers(requestLinesByNumber, line.LineNumber))
                .OrderBy(line => line.LineNumber)
                .ToList();

            if (!autoAllocate || autoAllocatedLines.Count == 0)
                continue;

            foreach (var allocatedLine in autoAllocatedLines)
            {
                var requestedQuantity = allocatedLine.TotalQuantityAllocated;
                var totalRemaining = availabilityStates.Sum(state => state.RemainingQuantity);

                if (requestedQuantity > totalRemaining + QuantityTolerance)
                {
                    result.Errors.Add(CreateError(
                        BatchValidationErrorCode.InsufficientTotalStock,
                        allocatedLine.LineNumber,
                        itemCode,
                        null,
                        warehouseCode,
                        requestedQuantity,
                        totalRemaining,
                        claimedAheadQuantity > 0
                            ? $"Insufficient remaining batch stock for line {allocatedLine.LineNumber}. Need {requestedQuantity:N4}, available {totalRemaining:N4} after other invoice lines and {claimedAheadQuantity:N4} already sold but not yet in SAP"
                            : $"Insufficient remaining batch stock for line {allocatedLine.LineNumber}. Need {requestedQuantity:N4}, available {totalRemaining:N4} after other invoice lines",
                        $"Reduce quantity to {totalRemaining:N4} or transfer more stock",
                        availableBatches));
                    continue;
                }

                allocatedLine.Batches = AllocateFromRemainingBatches(availabilityStates, requestedQuantity);
                allocatedLine.TotalQuantityAllocated = allocatedLine.Batches.Sum(batch => batch.QuantityAllocated);
            }
        }

        result.AllocatedLines = result.AllocatedLines
            .OrderBy(line => line.LineNumber)
            .ToList();
    }

    private static List<AllocatedBatch> AllocateFromRemainingBatches(
        List<BatchAvailabilityState> availabilityStates,
        decimal requestedQuantity)
    {
        var allocatedBatches = new List<AllocatedBatch>();
        var remainingQuantity = requestedQuantity;
        var allocationOrder = 1;

        foreach (var state in availabilityStates)
        {
            if (remainingQuantity <= QuantityTolerance)
                break;

            if (state.RemainingQuantity <= QuantityTolerance)
                continue;

            var quantityToAllocate = Math.Min(state.RemainingQuantity, remainingQuantity);
            allocatedBatches.Add(new AllocatedBatch
            {
                BatchNumber = state.Batch.BatchNumber,
                QuantityAllocated = quantityToAllocate,
                AvailableBeforeAllocation = state.RemainingQuantity,
                RemainingAfterAllocation = state.RemainingQuantity - quantityToAllocate,
                ExpiryDate = state.Batch.ExpiryDate,
                AdmissionDate = state.Batch.AdmissionDate,
                AllocationOrder = allocationOrder++
            });

            state.RemainingQuantity -= quantityToAllocate;
            remainingQuantity -= quantityToAllocate;
        }

        return allocatedBatches;
    }

    private static bool HasExplicitBatchNumbers(
        Dictionary<int, CreateInvoiceLineRequest> requestLinesByNumber,
        int lineNumber) =>
        requestLinesByNumber.TryGetValue(lineNumber, out var requestLine) &&
        requestLine.BatchNumbers is { Count: > 0 };

    private static string BuildStockKey(string itemCode, string warehouseCode) =>
        $"{itemCode.Trim().ToUpperInvariant()}|{warehouseCode.Trim().ToUpperInvariant()}";

    /// <inheritdoc/>
    public async Task<List<BatchValidationErrorDto>> ValidateBatchQuantityMatchAsync(
        CreateInvoiceRequest request,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<BatchValidationErrorDto>();

        if (request.Lines == null)
            return errors;

        for (int i = 0; i < request.Lines.Count; i++)
        {
            var line = request.Lines[i];
            var lineNumber = i + 1;

            if (line.BatchNumbers == null || line.BatchNumbers.Count == 0)
                continue;

            // Get UoM conversion
            var conversionFactor = 1.0m;
            if (!string.IsNullOrEmpty(line.UoMCode))
            {
                var uomInfo = await GetUoMConversionAsync(
                    line.ItemCode ?? "",
                    line.UoMCode,
                    null,
                    cancellationToken);

                if (uomInfo != null)
                {
                    conversionFactor = uomInfo.ConversionFactor;
                }
            }

            // Calculate expected inventory quantity
            var expectedInventoryQty = line.Quantity * conversionFactor;
            var batchTotal = line.BatchNumbers.Sum(b => b.Quantity);

            // Rule 1: Sum of batch quantities must equal line quantity (in inventory UoM)
            if (Math.Abs(batchTotal - expectedInventoryQty) > 0.0001m)
            {
                errors.Add(CreateError(
                    BatchValidationErrorCode.BatchQuantityMismatch,
                    lineNumber,
                    line.ItemCode ?? "",
                    null,
                    line.WarehouseCode ?? "",
                    expectedInventoryQty,
                    batchTotal,
                    $"Batch quantities total ({batchTotal:N4}) does not match line quantity ({expectedInventoryQty:N4} in inventory UoM)",
                    $"Adjust batch quantities to total {expectedInventoryQty:N4}"));
            }
        }

        return errors;
    }

    /// <inheritdoc/>
    public async Task<List<AvailableBatchDto>> GetAvailableBatchesAsync(
        string itemCode,
        string warehouseCode,
        BatchAllocationStrategy strategy = BatchAllocationStrategy.FEFO,
        CancellationToken cancellationToken = default)
    {
        var batches = await ReadWarehouseBatchesAsync(itemCode, warehouseCode, cancellationToken);

        // Fresh instances every call, projected from the memo rather than shared with it.
        // AvailableBatchDto is mutable and this method writes IsRecommended on what it returns, so
        // handing two callers the same objects would let the second see the first edits, and the
        // memo itself would drift away from what SAP said. TakeIssuedOffReadings is the one thing
        // that may write to the memo, and it writes what a posted document actually took.
        var result = batches
            .Select(batch => new AvailableBatchDto
            {
                BatchNumber = batch.BatchNumber,
                AvailableQuantity = batch.AvailableQuantity,
                ExpiryDate = batch.ExpiryDate,
                AdmissionDate = batch.AdmissionDate
            })
            .ToList();

        // Sorted per call rather than in the memo: the strategy belongs to the caller, and two
        // callers within one pass need not want the same order.
        result = ApplySortingStrategy(result, strategy);

        // Mark recommended batches
        var runningTotal = 0m;
        foreach (var batch in result)
        {
            batch.IsRecommended = runningTotal < 1000000; // Mark first batches as recommended
            runningTotal += batch.AvailableQuantity;
        }

        return result;
    }

    /// <summary>
    /// Reads one item batches in one warehouse, at most once per pass, unsorted.
    /// </summary>
    /// <remarks>
    /// The batch counterpart of <see cref="ReadWarehouseStockAsync"/>, and memoised for the same
    /// reason. A document whose lines name their own batches is validated line by line, and each
    /// line read the warehouse again: twenty such lines over five items spent twenty of these reads
    /// to learn what five would have said, each one holding one of six process-wide Service Layer
    /// slots, on the reads already known to hang for minutes.
    ///
    /// <para>
    /// A failed read is memoised alongside a successful one, and still answered the way it always
    /// was: with an empty list. Five callers read that list to show an operator what is available,
    /// and empty is a reasonable answer to give them. It is not a reasonable thing to allocate from,
    /// because per-warehouse batch quantities live only in OBTQ and there is no second source, so
    /// the failure is kept for the allocator to find rather than turned into a zero.
    /// </para>
    ///
    /// <para>
    /// <b>SAP, and only SAP.</b> This used to read the local <c>ProductBatches</c> table first and ask
    /// SAP only when it came back empty — with, despite the comment that said "or stale", no staleness
    /// test of any kind. Nothing in this codebase has ever written that table, so in practice SAP was
    /// always read; the danger was that a single row would have been enough to silence it. That matters
    /// here more than anywhere else in the class, because <c>CounterSapStockCheck</c> is built on this
    /// read: its whole purpose is to refuse a till sale SAP cannot supply <i>before</i> the sale is
    /// fiscalised, and a guard satisfied by a stale local row would pass the sale and let the ZIMRA
    /// receipt print anyway. A second source for a figure that has only one true home is worse than no
    /// cache, so there is no longer one.
    /// </para>
    ///
    /// <para>
    /// Cleared by <see cref="BeginStockReadPass"/>, so it lives exactly one pass and no longer. That
    /// boundary is load-bearing in two directions. <see cref="PrePostValidationAsync"/> runs a second
    /// pass under the inventory locks precisely so that it reads afresh, and carrying an answer into
    /// it would leave the locks guarding a decision taken before they were held. And a job that posts
    /// several sales in a row, as the till pass does, puts each one in SAP before the next is
    /// allocated, so sharing a reading between them would hand the second sale stock the first has
    /// already taken.
    /// </para>
    /// </remarks>
    private async Task<IReadOnlyList<AvailableBatchDto>> ReadWarehouseBatchesAsync(
        string itemCode,
        string warehouseCode,
        CancellationToken cancellationToken)
    {
        var key = BuildStockKey(itemCode, warehouseCode);
        if (_passBatchReads.TryGetValue(key, out var memoised))
        {
            return memoised.Batches;
        }

        List<BatchNumber>? sapBatches = null;
        Exception? failure = null;

        try
        {
            sapBatches = await _sapClient.GetBatchNumbersForItemInWarehouseAsync(
                itemCode, warehouseCode, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not memoised for a cancellation, which is the caller hanging up rather than
            // anything about this warehouse.
            failure = ex;

            _logger.LogWarning(ex, "Failed to fetch batches from SAP for {ItemCode} in {Warehouse}",
                itemCode, warehouseCode);
        }

        var batches = sapBatches is { Count: > 0 } ? ToAvailableBatches(sapBatches) : [];

        _passBatchReads[key] = (batches, failure);
        return batches;
    }

    /// <summary>What the memo holds of SAP's batches: those with stock, as the allocator reads them.</summary>
    private static List<AvailableBatchDto> ToAvailableBatches(IEnumerable<BatchNumber> sapBatches) =>
        sapBatches
            .Where(b => b.Quantity > 0)
            .Select(b => new AvailableBatchDto
            {
                BatchNumber = b.BatchNum ?? "",
                AvailableQuantity = b.Quantity,
                ExpiryDate = ParseDate(b.ExpiryDate),
                AdmissionDate = ParseDate(b.AdmissionDate)
            })
            .ToList();

    /// <summary>
    /// The exception this warehouse batch read failed with during this pass, if it failed.
    /// </summary>
    private bool TryGetBatchReadFailure(string itemCode, string warehouseCode, out Exception failure)
    {
        if (_passBatchReads.TryGetValue(BuildStockKey(itemCode, warehouseCode), out var memoised) &&
            memoised.Failure is { } recorded)
        {
            failure = recorded;
            return true;
        }

        failure = null!;
        return false;
    }

    /// <inheritdoc/>
    public async Task<BatchStockValidationResponseDto> PrePostValidationAsync(
        CreateInvoiceRequest request,
        List<AllocatedBatchLine>? previouslyAllocatedBatches = null,
        CancellationToken cancellationToken = default)
    {
        var response = new BatchStockValidationResponseDto();

        if (request.Lines == null || request.Lines.Count == 0)
        {
            response.IsValid = true;
            response.Message = "No lines to validate";
            return response;
        }

        // Build lock requests for all items being invoiced
        var lockRequests = new List<InventoryLockRequest>();
        foreach (var line in request.Lines)
        {
            if (string.IsNullOrWhiteSpace(line.ItemCode) || string.IsNullOrWhiteSpace(line.WarehouseCode))
                continue;

            // Lock at item+warehouse level
            lockRequests.Add(new InventoryLockRequest
            {
                ItemCode = line.ItemCode,
                WarehouseCode = line.WarehouseCode
            });

            // Also lock specific batches if specified
            if (line.BatchNumbers != null)
            {
                foreach (var batch in line.BatchNumbers)
                {
                    if (!string.IsNullOrEmpty(batch.BatchNumber))
                    {
                        lockRequests.Add(new InventoryLockRequest
                        {
                            ItemCode = line.ItemCode,
                            WarehouseCode = line.WarehouseCode,
                            BatchNumber = batch.BatchNumber
                        });
                    }
                }
            }
        }

        // Deduplicate lock requests
        lockRequests = lockRequests
            .GroupBy(r => r.ToLockKey())
            .Select(g => g.First())
            .ToList();

        // Rule 4: Acquire locks to prevent concurrent consumption
        var lockResult = await _lockService.TryAcquireMultipleLocksAsync(
            lockRequests,
            TimeSpan.FromSeconds(30),
            cancellationToken);

        if (!lockResult.AllAcquired)
        {
            response.IsValid = false;
            response.Message = "Could not acquire inventory locks - concurrent access detected";
            response.Errors = lockResult.FailedLocks.Select(f => CreateError(
                BatchValidationErrorCode.LockAcquisitionFailed,
                0,
                f.ItemCode,
                null,
                f.WarehouseCode,
                0,
                0,
                f.Reason,
                f.RetryAfter.HasValue
                    ? $"Retry after {f.RetryAfter.Value.TotalSeconds:N0} seconds"
                    : "Please try again")).ToList();

            response.Suggestions = new List<string>
            {
                "Another user may be processing an invoice for the same items",
                "Please wait a moment and try again",
                "If the problem persists, check for stuck transactions"
            };

            return response;
        }

        try
        {
            // Re-validate stock with locks held.
            //
            // This used to be skipped whenever the caller passed an allocation, which is every
            // well-formed invoice: the method acquired the locks, returned "Stock validation
            // successful" without reading anything, and the only stock read that ever informed a web
            // invoice was the one taken before the locks existed. The window between that read and
            // the POST was exactly where a concurrent consumer could take the stock, and this is the
            // check that was meant to close it.
            //
            // The re-read is not free, but it is not an extra read either: within a pass the
            // per-line and aggregate checks now share one answer, so an invoice makes the same
            // number of SAP stock calls it made before this changed. See BeginStockReadPass.
            //
            // Discarded rather than left to BeginStockReadPass, which defers to an open shared
            // window. This is the read the locks exist to hold, so it is the one place that must
            // read SAP whoever is asking.
            DiscardStockReadings();

            var validationResult = await ValidateAndAllocateBatchesAsync(
                request,
                autoAllocate: true,
                BatchAllocationStrategy.FEFO,
                cancellationToken);

            if (!validationResult.IsValid)
            {
                if (lockResult.LockTokens.Count > 0)
                {
                    await _lockService.ReleaseMultipleLocksAsync(lockResult.LockTokens);
                }

                response.IsValid = false;
                response.Message = "Stock validation failed during pre-post check";
                response.Errors = validationResult.ValidationErrors;
                response.Warnings = validationResult.Warnings;
                response.Suggestions = validationResult.Suggestions;
                return response;
            }

            // What moved between the two passes. Reachable for the first time now that the pass
            // above always runs — the early return made this dead code for every invoice that had
            // been allocated.
            //
            // Still a warning, not a refusal, and deliberately. By this point the second pass has
            // already validated the exact batches the request carries against current stock, so a
            // shortage has been refused above; what is left here is stock that moved and is still
            // sufficient. Refusing on that would reject a correct invoice every time any concurrent
            // movement touched the same batch, which is most of a trading day. The value of the
            // comparison is that it says how close the document came.
            if (previouslyAllocatedBatches != null)
            {
                var discrepancies = CompareAllocations(previouslyAllocatedBatches, validationResult.AllocatedLines);
                if (discrepancies.Count > 0)
                {
                    response.Warnings.AddRange(discrepancies);
                    _logger.LogWarning("Stock changed between initial validation and pre-post: {Discrepancies}",
                        string.Join("; ", discrepancies));
                }
            }

            response.IsValid = true;
            response.Message = "Stock validation successful";
            response.AllocatedBatches = validationResult.AllocatedLines;
            response.LockToken = lockResult.CombinedLockToken;
            response.LockTokens = lockResult.LockTokens;
            response.LockExpiresAt = lockResult.EarliestExpiry;

            // Note: Locks will be held until invoice is posted or lock expires
            // Caller should release locks after successful SAP post or on error
        }
        catch
        {
            // Release locks on error
            if (lockResult.LockTokens.Count > 0)
            {
                await _lockService.ReleaseMultipleLocksAsync(lockResult.LockTokens);
            }
            throw;
        }

        return response;
    }

    /// <inheritdoc/>
    public async Task<UoMInfoDto?> GetUoMConversionAsync(
        string itemCode,
        string? uomCode,
        int? uomEntry,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(uomCode) && !uomEntry.HasValue)
        {
            return null;
        }

        // Try to get from local database
        var product = await _dbContext.Products
            .FirstOrDefaultAsync(p => p.ItemCode == itemCode, cancellationToken);

        if (product == null)
        {
            // Try to get from SAP
            try
            {
                var item = await _sapClient.GetItemByCodeAsync(itemCode, cancellationToken);
                if (item != null)
                {
                    var inventoryUoM = item.InventoryUOM ?? "PC";

                    // If the requested UoM is the same as inventory UoM, factor is 1
                    if (string.Equals(uomCode, inventoryUoM, StringComparison.OrdinalIgnoreCase))
                    {
                        return new UoMInfoDto
                        {
                            UoMCode = uomCode ?? inventoryUoM,
                            InventoryUoMCode = inventoryUoM,
                            ConversionFactor = 1.0m
                        };
                    }

                    // TODO: Query SAP for UoM group conversion factors
                    // For now, return 1:1 conversion
                    return new UoMInfoDto
                    {
                        UoMCode = uomCode ?? inventoryUoM,
                        InventoryUoMCode = inventoryUoM,
                        ConversionFactor = 1.0m
                    };
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to get UoM info from SAP for {ItemCode}", itemCode);
            }
        }

        // Default: assume 1:1 conversion
        return new UoMInfoDto
        {
            UoMCode = uomCode ?? "PC",
            InventoryUoMCode = product?.InventoryUOM ?? "PC",
            ConversionFactor = 1.0m
        };
    }

    /// <inheritdoc/>
    public async Task<bool> IsBatchManagedItemAsync(
        string itemCode,
        CancellationToken cancellationToken = default)
    {
        // SAP is the only authority on this. The local Products row used to be consulted first,
        // but nothing in the application ever writes ProductEntity.ManageBatchNumbers, so every
        // stored item read as "not batch-managed" whatever SAP said — the batches were then never
        // allocated and SAP rejected the invoice with "Cannot add row without complete selection
        // of batch/serial numbers". The item read behind this is itself cached, so asking SAP
        // costs a request per item per cache lifetime.
        Item? item;
        try
        {
            item = await _sapClient.GetItemByCodeAsync(itemCode, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Guessing here is what produced an unallocated document. The caller is on its way to
            // SAP anyway, so a failure now is better than one it cannot read afterwards.
            throw new InvalidOperationException(
                $"Could not read the batch management setting for item {itemCode} from SAP, so its " +
                $"batch allocation cannot be determined.", ex);
        }

        if (item is null)
        {
            throw new InvalidOperationException(
                $"Item {itemCode} was not found in SAP, so its batch allocation cannot be determined.");
        }

        return item.ManageBatchNumbers is "tYES" or "Y" or "true";
    }

    /// <inheritdoc/>
    public async Task<bool> IsSerialManagedItemAsync(
        string itemCode,
        CancellationToken cancellationToken = default)
    {
        Item? item;
        try
        {
            item = await _sapClient.GetItemByCodeAsync(itemCode, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not read the serial management setting for item {itemCode} from SAP, so its " +
                $"serial allocation cannot be determined.", ex);
        }

        if (item is null)
        {
            throw new InvalidOperationException(
                $"Item {itemCode} was not found in SAP, so its serial allocation cannot be determined.");
        }

        return item.ManageSerialNumbers is "tYES" or "Y" or "true";
    }

    #region Private Helper Methods

    private async Task<(BatchValidationErrorDto? error, AllocatedBatchLine? allocatedLine)> AutoAllocateBatchesAsync(
        string itemCode,
        string warehouseCode,
        decimal requestedQuantity,
        string? uomCode,
        BatchAllocationStrategy strategy,
        int lineNumber,
        CancellationToken cancellationToken)
    {
        // Get UoM conversion
        var uomInfo = await GetUoMConversionAsync(itemCode, uomCode, null, cancellationToken);
        var conversionFactor = uomInfo?.ConversionFactor ?? 1.0m;
        var inventoryQuantityNeeded = requestedQuantity * conversionFactor;

        // Get available batches sorted by strategy
        var availableBatches = await GetAvailableBatchesAsync(
            itemCode, warehouseCode, strategy, cancellationToken);

        if (availableBatches.Count == 0)
        {
            return (CreateError(
                BatchValidationErrorCode.InsufficientTotalStock,
                lineNumber,
                itemCode,
                null,
                warehouseCode,
                inventoryQuantityNeeded,
                0,
                $"No batches available for item {itemCode} in warehouse {warehouseCode}",
                "Check stock or transfer inventory to this warehouse"), null);
        }

        // Adjust available quantities by subtracting reserved quantities
        var effectiveAvailableBatches = new List<(AvailableBatchDto batch, decimal effectiveQty)>();
        foreach (var batch in availableBatches)
        {
            var reservedQty = await GetReservedBatchQuantityInternalAsync(
                itemCode, warehouseCode, batch.BatchNumber ?? "", cancellationToken);
            var effectiveQty = batch.AvailableQuantity - reservedQty;
            if (effectiveQty > 0)
            {
                effectiveAvailableBatches.Add((batch, effectiveQty));
            }
        }

        var totalEffectiveAvailable = effectiveAvailableBatches.Sum(b => b.effectiveQty);
        if (totalEffectiveAvailable < inventoryQuantityNeeded)
        {
            var totalPhysical = availableBatches.Sum(b => b.AvailableQuantity);
            var totalReserved = totalPhysical - totalEffectiveAvailable;
            var message = totalReserved > 0
                ? $"Insufficient stock. Need {inventoryQuantityNeeded:N4}, available {totalEffectiveAvailable:N4} (Physical: {totalPhysical:N4}, Reserved: {totalReserved:N4})"
                : $"Insufficient total stock. Need {inventoryQuantityNeeded:N4}, available {totalEffectiveAvailable:N4}";

            return (CreateError(
                BatchValidationErrorCode.InsufficientTotalStock,
                lineNumber,
                itemCode,
                null,
                warehouseCode,
                inventoryQuantityNeeded,
                totalEffectiveAvailable,
                message,
                $"Reduce quantity to {totalEffectiveAvailable:N4} or transfer more stock",
                availableBatches), null);
        }

        // Allocate batches using FIFO/FEFO (using effective available quantities)
        var allocatedBatches = new List<AllocatedBatch>();
        var remainingQty = inventoryQuantityNeeded;
        var allocationOrder = 1;

        foreach (var (batch, effectiveQty) in effectiveAvailableBatches)
        {
            if (remainingQty <= 0)
                break;

            var allocateFromBatch = Math.Min(effectiveQty, remainingQty);

            allocatedBatches.Add(new AllocatedBatch
            {
                BatchNumber = batch.BatchNumber,
                QuantityAllocated = allocateFromBatch,
                AvailableBeforeAllocation = effectiveQty,
                RemainingAfterAllocation = effectiveQty - allocateFromBatch,
                ExpiryDate = batch.ExpiryDate,
                AdmissionDate = batch.AdmissionDate,
                AllocationOrder = allocationOrder++
            });

            remainingQty -= allocateFromBatch;
        }

        var allocatedLine = new AllocatedBatchLine
        {
            LineNumber = lineNumber,
            ItemCode = itemCode,
            WarehouseCode = warehouseCode,
            IsBatchManaged = true,
            OriginalRequestedQuantity = requestedQuantity,
            TotalQuantityAllocated = inventoryQuantityNeeded,
            UoMConversionFactor = conversionFactor,
            Batches = allocatedBatches
        };

        _logger.LogInformation(
            "Auto-allocated {BatchCount} batches for {ItemCode} using {Strategy}: {Batches}",
            allocatedBatches.Count,
            itemCode,
            strategy,
            string.Join(", ", allocatedBatches.Select(b => $"{b.BatchNumber}:{b.QuantityAllocated:N2}")));

        return (null, allocatedLine);
    }

    private async Task<(List<BatchValidationErrorDto> errors, List<string> warnings, AllocatedBatchLine? allocatedLine)>
        ValidateExplicitBatchAllocationsAsync(
            CreateInvoiceLineRequest line,
            int lineNumber,
            CancellationToken cancellationToken)
    {
        var errors = new List<BatchValidationErrorDto>();
        var warnings = new List<string>();

        // Get UoM conversion
        var uomInfo = await GetUoMConversionAsync(
            line.ItemCode ?? "", line.UoMCode, null, cancellationToken);
        var conversionFactor = uomInfo?.ConversionFactor ?? 1.0m;
        var expectedInventoryQty = line.Quantity * conversionFactor;

        // Validate batch total matches line quantity
        var batchTotal = line.BatchNumbers!.Sum(b => b.Quantity);
        if (Math.Abs(batchTotal - expectedInventoryQty) > 0.0001m)
        {
            errors.Add(CreateError(
                BatchValidationErrorCode.BatchQuantityMismatch,
                lineNumber,
                line.ItemCode ?? "",
                null,
                line.WarehouseCode ?? "",
                expectedInventoryQty,
                batchTotal,
                $"Batch quantities total ({batchTotal:N4}) does not match line quantity ({expectedInventoryQty:N4})",
                $"Adjust batch quantities to total {expectedInventoryQty:N4}"));
        }

        // Get available batches for validation
        var availableBatches = await GetAvailableBatchesAsync(
            line.ItemCode ?? "",
            line.WarehouseCode ?? "",
            BatchAllocationStrategy.FEFO,
            cancellationToken);

        // Same distinction the auto-allocating path makes, on the path that validates a selection
        // somebody else already made. An unread warehouse holds no batches as far as the lookup
        // below can tell, so every batch the caller named reads as BatchNotFound: a refusal that
        // sends a person to go and look for a batch that is sitting right there, and that
        // SapFailureClassifier will not retry.
        if (availableBatches.Count == 0 &&
            TryGetBatchReadFailure(line.ItemCode ?? "", line.WarehouseCode ?? "", out var readFailure))
        {
            errors.Add(CreateError(
                BatchValidationErrorCode.StockUnknown,
                lineNumber,
                line.ItemCode ?? "",
                null,
                line.WarehouseCode ?? "",
                expectedInventoryQty,
                0,
                BuildStockUnknownMessage(line.ItemCode ?? "", line.WarehouseCode ?? "", readFailure),
                StockUnknownSuggestion));

            return (errors, warnings, null);
        }

        var batchLookup = availableBatches.ToDictionary(
            b => b.BatchNumber,
            StringComparer.OrdinalIgnoreCase);

        var allocatedBatches = new List<AllocatedBatch>();
        var allocationOrder = 1;

        foreach (var batchRequest in line.BatchNumbers!)
        {
            // Validate quantity is positive
            if (batchRequest.Quantity <= 0)
            {
                errors.Add(CreateError(
                    BatchValidationErrorCode.InvalidQuantity,
                    lineNumber,
                    line.ItemCode ?? "",
                    batchRequest.BatchNumber,
                    line.WarehouseCode ?? "",
                    0,
                    batchRequest.Quantity,
                    "Batch quantity must be greater than zero",
                    "Specify a positive quantity"));
                continue;
            }

            // Check batch exists and has sufficient quantity
            if (!batchLookup.TryGetValue(batchRequest.BatchNumber ?? "", out var availableBatch))
            {
                errors.Add(CreateError(
                    BatchValidationErrorCode.BatchNotFound,
                    lineNumber,
                    line.ItemCode ?? "",
                    batchRequest.BatchNumber,
                    line.WarehouseCode ?? "",
                    batchRequest.Quantity,
                    0,
                    $"Batch '{batchRequest.BatchNumber}' not found in warehouse '{line.WarehouseCode}'",
                    "Select a valid batch from available batches",
                    availableBatches));
                continue;
            }

            if (batchRequest.Quantity > availableBatch.AvailableQuantity)
            {
                errors.Add(CreateError(
                    BatchValidationErrorCode.InsufficientBatchQuantity,
                    lineNumber,
                    line.ItemCode ?? "",
                    batchRequest.BatchNumber,
                    line.WarehouseCode ?? "",
                    batchRequest.Quantity,
                    availableBatch.AvailableQuantity,
                    $"Insufficient quantity in batch '{batchRequest.BatchNumber}'. Requested: {batchRequest.Quantity:N4}, Available: {availableBatch.AvailableQuantity:N4}",
                    $"Reduce quantity to {availableBatch.AvailableQuantity:N4} or use multiple batches",
                    availableBatches));
                continue;
            }

            // Check for expired batches
            if (availableBatch.ExpiryDate.HasValue && availableBatch.ExpiryDate.Value < DateTime.Today)
            {
                warnings.Add($"Line {lineNumber}: Batch '{batchRequest.BatchNumber}' expired on {availableBatch.ExpiryDate:yyyy-MM-dd}");
            }

            allocatedBatches.Add(new AllocatedBatch
            {
                BatchNumber = batchRequest.BatchNumber ?? "",
                QuantityAllocated = batchRequest.Quantity,
                AvailableBeforeAllocation = availableBatch.AvailableQuantity,
                RemainingAfterAllocation = availableBatch.AvailableQuantity - batchRequest.Quantity,
                ExpiryDate = availableBatch.ExpiryDate,
                AdmissionDate = availableBatch.AdmissionDate,
                AllocationOrder = allocationOrder++
            });
        }

        if (errors.Count > 0)
        {
            return (errors, warnings, null);
        }

        var allocatedLine = new AllocatedBatchLine
        {
            LineNumber = lineNumber,
            ItemCode = line.ItemCode ?? "",
            WarehouseCode = line.WarehouseCode ?? "",
            IsBatchManaged = true,
            OriginalRequestedQuantity = line.Quantity,
            TotalQuantityAllocated = expectedInventoryQty,
            UoMConversionFactor = conversionFactor,
            Batches = allocatedBatches
        };

        return (errors, warnings, allocatedLine);
    }

    private async Task<(BatchValidationErrorDto? error, decimal inventoryQuantity, decimal conversionFactor)>
        ValidateNonBatchItemStockAsync(
            string itemCode,
            string warehouseCode,
            decimal requestedQuantity,
            string? uomCode,
            int lineNumber,
            CancellationToken cancellationToken)
    {
        // Get UoM conversion
        var uomInfo = await GetUoMConversionAsync(itemCode, uomCode, null, cancellationToken);
        var conversionFactor = uomInfo?.ConversionFactor ?? 1.0m;
        var inventoryQuantityNeeded = requestedQuantity * conversionFactor;

        // Get available quantity from SAP
        try
        {
            // One item, asked for by name — this is called per line, and used to scan the whole
            // warehouse each time. Read through the pass memo: the aggregate check below asks the
            // same question again, and the two must in any case agree on one answer.
            var stock = await ReadWarehouseStockAsync(itemCode, warehouseCode, cancellationToken);

            if (stock == null)
            {
                return (CreateError(
                    BatchValidationErrorCode.ItemNotFound,
                    lineNumber,
                    itemCode,
                    null,
                    warehouseCode,
                    inventoryQuantityNeeded,
                    0,
                    $"Item '{itemCode}' not found in warehouse '{warehouseCode}'",
                    "Check item code and warehouse"), 0, 1);
            }

            // Account for reserved quantities from pending reservations
            var reservedQty = await GetReservedQuantityInternalAsync(itemCode, warehouseCode, cancellationToken);
            var issuableQuantity = stock.Issuable;
            var effectiveAvailable = issuableQuantity - reservedQty;

            if (inventoryQuantityNeeded > effectiveAvailable)
            {
                var message = reservedQty > 0
                    ? $"Insufficient stock. Requested: {inventoryQuantityNeeded:N4}, Available: {effectiveAvailable:N4} (In stock: {issuableQuantity:N4}, Reserved: {reservedQty:N4})"
                    : $"Insufficient stock. Requested: {inventoryQuantityNeeded:N4}, Available: {issuableQuantity:N4}";

                return (CreateError(
                    BatchValidationErrorCode.InsufficientTotalStock,
                    lineNumber,
                    itemCode,
                    null,
                    warehouseCode,
                    inventoryQuantityNeeded,
                    effectiveAvailable,
                    message,
                    $"Reduce quantity to {effectiveAvailable:N4}"), 0, 1);
            }

            return (null, inventoryQuantityNeeded, conversionFactor);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to validate stock for non-batch item {ItemCode}", itemCode);

            if (!FailClosed)
            {
                LogInvoicingBlind(itemCode, warehouseCode, ex);
                return (null, inventoryQuantityNeeded, conversionFactor);
            }

            return (CreateError(
                BatchValidationErrorCode.StockUnknown,
                lineNumber,
                itemCode,
                null,
                warehouseCode,
                inventoryQuantityNeeded,
                0,
                BuildStockUnknownMessage(itemCode, warehouseCode, ex),
                StockUnknownSuggestion), 0, conversionFactor);
        }
    }

    private bool FailClosed => _settings.Value.StockGuardFailClosed;

    /// <summary>
    /// The warehouse stock read once per validation pass, so the per-line check and the aggregate
    /// check that follows it do not ask SAP the same question twice.
    /// </summary>
    /// <remarks>
    /// Scoped to a single <see cref="ValidateAndAllocateBatchesAsync"/> call and cleared at its
    /// start — never across calls. That distinction is the whole point: the pass that runs under the
    /// inventory locks in <see cref="PrePostValidationAsync"/> exists precisely to see stock the
    /// earlier pass could not, so caching between passes would put back the hole it was opened to
    /// close.
    ///
    /// <para>
    /// A plain field rather than anything thread-safe, matching the rest of this service: lines are
    /// processed sequentially because the DbContext is not thread-safe, and the service is scoped to
    /// one request.
    /// </para>
    ///
    /// <para>
    /// Failures are memoised alongside successes. During a Service Layer outage a twenty-line
    /// document would otherwise spend twenty hung reads — each holding one of six process-wide
    /// slots — to reach the same verdict the first one already gave.
    /// </para>
    /// </remarks>
    private Dictionary<string, (StockQuantityDto? Stock, Exception? Failure)> _passStockReads = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One warehouse batch reading per item per pass, and whether reading it failed.
    /// </summary>
    /// <remarks>
    /// See <see cref="ReadWarehouseBatchesAsync"/> for what this saves and why it must not outlive
    /// the pass. Held the same way as <see cref="_passStockReads"/>, and for the same reason: a plain
    /// field, because lines are processed sequentially and the service is scoped to one request.
    /// </remarks>
    private Dictionary<string, (IReadOnlyList<AvailableBatchDto> Batches, Exception? Failure)> _passBatchReads =
        new(StringComparer.OrdinalIgnoreCase);

    private void BeginStockReadPass()
    {
        // A shared window owns the readings and says when they end. This is the one place that
        // distinction lives, so every reader below is unchanged by it.
        if (_sharedWindow is not null)
        {
            return;
        }

        DiscardStockReadings();
    }

    private void DiscardStockReadings()
    {
        _passStockReads = new Dictionary<string, (StockQuantityDto?, Exception?)>(StringComparer.OrdinalIgnoreCase);
        _passBatchReads =
            new Dictionary<string, (IReadOnlyList<AvailableBatchDto>, Exception?)>(StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public IStockReadWindow BeginSharedReadWindow()
    {
        if (_sharedWindow is not null)
        {
            // Nesting would give the inner window the outer readings and end them on the inner
            // dispose, which is a lifetime nobody wrote down and nobody wants.
            throw new InvalidOperationException(
                "A shared stock read window is already open on this service.");
        }

        DiscardStockReadings();
        _sharedWindow = new SharedReadWindow(this);
        return _sharedWindow;
    }

    /// <summary>
    /// Takes an issued document off the shared reading, so the next one allocates from what is left.
    /// </summary>
    /// <remarks>
    /// The one sanctioned writer to the memos. Everything else projects out of them.
    ///
    /// <para>
    /// Serial-managed lines are not deducted, because no reading of them is memoised to deduct from
    /// — serials are claimed within a document, not carried between them. No item in the company is
    /// serial-managed, and if one ever is, that is the gap to close rather than a silent wrong
    /// answer here.
    /// </para>
    /// </remarks>
    private void TakeIssuedOffReadings(IReadOnlyList<AllocatedBatchLine> allocatedLines)
    {
        foreach (var line in allocatedLines)
        {
            var key = BuildStockKey(line.ItemCode, line.WarehouseCode);

            if (line.IsBatchManaged)
            {
                if (!_passBatchReads.TryGetValue(key, out var reading))
                {
                    continue;
                }

                foreach (var issued in line.Batches)
                {
                    var batch = reading.Batches.FirstOrDefault(candidate =>
                        string.Equals(candidate.BatchNumber, issued.BatchNumber, StringComparison.OrdinalIgnoreCase));

                    if (batch is not null)
                    {
                        batch.AvailableQuantity = Math.Max(0, batch.AvailableQuantity - issued.QuantityAllocated);
                    }
                }

                continue;
            }

            if (_passStockReads.TryGetValue(key, out var stock) && stock.Stock is { } quantities)
            {
                // Issuable is In Stock, so what a document takes comes straight off it.
                quantities.InStock -= line.TotalQuantityAllocated;
            }
        }
    }

    private sealed class SharedReadWindow(BatchInventoryValidationService owner) : IStockReadWindow
    {
        public void RecordIssued(IReadOnlyList<AllocatedBatchLine> allocatedLines) =>
            owner.TakeIssuedOffReadings(allocatedLines);

        public void Discard() => owner.DiscardStockReadings();

        public void Dispose()
        {
            if (!ReferenceEquals(owner._sharedWindow, this))
            {
                return;
            }

            owner._sharedWindow = null;

            // Nothing outlives the window. The service is scoped to one request and may well be
            // asked another question after the run finishes.
            owner.DiscardStockReadings();
        }
    }

    /// <summary>
    /// Reads one item's stock in one warehouse, at most once per pass. Rethrows the original
    /// failure, so every caller's own handling of an unreadable warehouse is unchanged.
    /// </summary>
    /// <summary>
    /// Fills the pass memo for every item on the document in one read per warehouse, so the per-line
    /// checks below are served from memory.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ReadWarehouseStockAsync"/> asks SAP for one item at a time, and the underlying query
    /// already returns a superset: it is scoped by warehouse and three-character item-code family, and
    /// codes outside the requested set are filtered off afterwards. A twenty-line basket therefore
    /// spent twenty round trips — each holding one of six process-wide slots — fetching largely the
    /// same rows. Asking for all twenty at once costs one round trip per code family, which is the
    /// same work SAP was already doing on the first line alone.
    /// </para>
    /// <para>
    /// This matters at the till, where the whole check runs inside
    /// <c>DailyStockSettings.CounterSapCheckSeconds</c> with a customer waiting. It is a warm-up and
    /// nothing else: a failure here is swallowed and nothing is memoised, so the per-line read runs
    /// exactly as it did before and raises its own error. Memoising a bulk failure would turn one
    /// unlucky read into a refusal for every line on the document.
    /// </para>
    /// </remarks>
    private async Task PrefetchWarehouseStockAsync(
        IReadOnlyList<CreateInvoiceLineRequest> lines,
        CancellationToken cancellationToken)
    {
        var byWarehouse = lines
            .Where(line => !string.IsNullOrWhiteSpace(line.ItemCode)
                        && !string.IsNullOrWhiteSpace(line.WarehouseCode))
            .GroupBy(line => line.WarehouseCode!, StringComparer.OrdinalIgnoreCase);

        foreach (var warehouse in byWarehouse)
        {
            var itemCodes = warehouse
                .Select(line => line.ItemCode!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(itemCode => !_passStockReads.ContainsKey(BuildStockKey(itemCode, warehouse.Key)))
                .ToList();

            // One item is what the per-line read would ask for anyway, so there is nothing to save.
            if (itemCodes.Count < 2)
            {
                continue;
            }

            try
            {
                var stocks = await _sapClient.GetStockQuantitiesForItemsInWarehouseAsync(
                    warehouse.Key, itemCodes, cancellationToken);

                var byItem = (stocks ?? [])
                    .Where(stock => !string.IsNullOrWhiteSpace(stock.ItemCode))
                    .ToDictionary(stock => stock.ItemCode!, stock => stock, StringComparer.OrdinalIgnoreCase);

                foreach (var itemCode in itemCodes)
                {
                    // A miss is memoised as a miss, which is what the per-line read's
                    // FirstOrDefault would have returned for an item the warehouse does not carry.
                    _passStockReads[BuildStockKey(itemCode, warehouse.Key)] =
                        (byItem.GetValueOrDefault(itemCode), null);
                }
            }
            catch (OperationCanceledException)
            {
                // The caller hung up, or the till's budget ran out. Either way the pass is over and
                // the per-line reads will see the same token.
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex,
                    "Could not pre-read stock for {Count} items in {Warehouse}; each line will read its own",
                    itemCodes.Count, warehouse.Key);
            }
        }
    }

    /// <summary>
    /// Fills the pass memo with the batches of every batch-managed item on the document, in one read
    /// per warehouse, so each line's batch read is served from memory.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The batch counterpart of <see cref="PrefetchWarehouseStockAsync"/>. Each batch line used to read
    /// SAP on its own, one after another. At the till that is a sale's customer waiting on every read,
    /// and while any one read can take about six seconds instead of tens of milliseconds, each extra read
    /// is another chance of that wait. See
    /// <see cref="ISAPServiceLayerClient.TryGetBatchNumbersForItemSetAsync"/> for the figures.
    /// </para>
    /// <para>
    /// The same rows, read live, so the memo holds what the per-item reads would have put there. An item
    /// with no stocked batches is memoised as an empty list, which is how the per-item read answers it.
    /// </para>
    /// <para>
    /// A warm-up and nothing else, like the stock pre-read. A document with fewer than two batch-managed
    /// items has nothing to save and reads as before. A failure, or a query SAP does not have yet, is
    /// passed over with nothing memoised, so each line reads its own and raises its own error. A
    /// cancellation is the caller hanging up, or the till's time running out, and ends the pass.
    /// </para>
    /// <para>
    /// The batch flags come from the same cached item reads the lines make next, so asking for them
    /// here costs SAP nothing extra.
    /// </para>
    /// </remarks>
    private async Task PrefetchWarehouseBatchesAsync(
        IReadOnlyList<CreateInvoiceLineRequest> lines,
        CancellationToken cancellationToken)
    {
        var byWarehouse = lines
            .Where(line => !string.IsNullOrWhiteSpace(line.ItemCode)
                        && !string.IsNullOrWhiteSpace(line.WarehouseCode))
            .GroupBy(line => line.WarehouseCode!, StringComparer.OrdinalIgnoreCase);

        foreach (var warehouse in byWarehouse)
        {
            var unread = warehouse
                .Select(line => line.ItemCode!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(itemCode => !_passBatchReads.ContainsKey(BuildStockKey(itemCode, warehouse.Key)))
                .ToList();

            if (unread.Count < 2)
            {
                continue;
            }

            try
            {
                var batchManaged = new List<string>();
                foreach (var itemCode in unread)
                {
                    if (await IsBatchManagedItemAsync(itemCode, cancellationToken))
                    {
                        batchManaged.Add(itemCode);
                    }
                }

                if (batchManaged.Count < 2)
                {
                    continue;
                }

                var read = await _sapClient.TryGetBatchNumbersForItemSetAsync(
                    batchManaged, warehouse.Key, cancellationToken);

                if (read is null)
                {
                    continue;
                }

                var byItem = read
                    .Where(batch => !string.IsNullOrWhiteSpace(batch.ItemCode))
                    .ToLookup(batch => batch.ItemCode!, StringComparer.OrdinalIgnoreCase);

                foreach (var itemCode in batchManaged)
                {
                    _passBatchReads[BuildStockKey(itemCode, warehouse.Key)] =
                        (ToAvailableBatches(byItem[itemCode]), null);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex,
                    "Could not pre-read batches for {Count} items in {Warehouse}; each line will read its own",
                    unread.Count, warehouse.Key);
            }
        }
    }

    private async Task<StockQuantityDto?> ReadWarehouseStockAsync(
        string itemCode,
        string warehouseCode,
        CancellationToken cancellationToken)
    {
        var key = BuildStockKey(itemCode, warehouseCode);
        if (_passStockReads.TryGetValue(key, out var memoised))
        {
            if (memoised.Failure is not null)
            {
                throw memoised.Failure;
            }

            return memoised.Stock;
        }

        try
        {
            var stockQuantities = await _sapClient.GetStockQuantitiesForItemsInWarehouseAsync(
                warehouseCode, [itemCode], cancellationToken);

            var stock = stockQuantities?.FirstOrDefault(candidate =>
                string.Equals(candidate.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase));

            _passStockReads[key] = (stock, null);
            return stock;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _passStockReads[key] = (null, ex);
            throw;
        }
    }

    private const string StockUnknownSuggestion =
        "Retry in a moment. If SAP stays unreachable, a manager can set SAP:StockGuardFailClosed "
        + "to false to invoice without a stock check — every document that goes through is logged.";

    /// <summary>
    /// Says the stock position is unknown, and says it in words that classify correctly downstream.
    /// </summary>
    /// <remarks>
    /// The wording is load-bearing in both directions, and both are pinned by tests.
    /// <c>SapFailureClassifier.IsPermanentStockRejection</c> matches on "insufficient", "not enough",
    /// "negative inventory" and "quantity falls", and a message hitting any of those would park an
    /// outage in front of a human as though the warehouse were empty. It must match
    /// <c>IsTransient</c> instead — a read that failed will succeed later — so the work goes back on
    /// the queue where it belongs.
    /// </remarks>
    private static string BuildStockUnknownMessage(string itemCode, string warehouseCode, Exception ex) =>
        $"Stock for item {itemCode} in warehouse {warehouseCode} could not be read from SAP, so this "
        + $"document cannot be checked against it. The reading is temporarily unavailable, not zero. "
        + $"({ex.GetType().Name}: {ex.Message})";

    private void LogInvoicingBlind(string itemCode, string warehouseCode, Exception ex) =>
        _logger.LogWarning(
            ex,
            "SAP:StockGuardFailClosed is off, so item {ItemCode} in warehouse {WarehouseCode} is being "
            + "invoiced without a stock check. If SAP is not blocking negative inventory this document "
            + "can take the warehouse below zero.",
            itemCode,
            warehouseCode);

    private List<AvailableBatchDto> ApplySortingStrategy(
        List<AvailableBatchDto> batches,
        BatchAllocationStrategy strategy)
    {
        return strategy switch
        {
            BatchAllocationStrategy.FEFO => batches
                .OrderBy(b => b.ExpiryDate ?? DateTime.MaxValue)
                .ThenBy(b => b.AdmissionDate ?? DateTime.MaxValue)
                .ToList(),

            BatchAllocationStrategy.FIFO => batches
                .OrderBy(b => b.AdmissionDate ?? DateTime.MaxValue)
                .ThenBy(b => b.ExpiryDate ?? DateTime.MaxValue)
                .ToList(),

            _ => batches
        };
    }

    private static List<string> CompareAllocations(
        List<AllocatedBatchLine> previous,
        List<AllocatedBatchLine> current)
    {
        var discrepancies = new List<string>();

        foreach (var prevLine in previous)
        {
            var currLine = current.FirstOrDefault(c =>
                c.LineNumber == prevLine.LineNumber &&
                c.ItemCode == prevLine.ItemCode);

            if (currLine == null)
            {
                discrepancies.Add($"Line {prevLine.LineNumber} ({prevLine.ItemCode}): No longer valid");
                continue;
            }

            foreach (var prevBatch in prevLine.Batches)
            {
                var currBatch = currLine.Batches.FirstOrDefault(b =>
                    b.BatchNumber == prevBatch.BatchNumber);

                if (currBatch == null)
                {
                    discrepancies.Add(
                        $"Line {prevLine.LineNumber}: Batch {prevBatch.BatchNumber} no longer available");
                }
                else if (currBatch.AvailableBeforeAllocation < prevBatch.AvailableBeforeAllocation)
                {
                    discrepancies.Add(
                        $"Line {prevLine.LineNumber}: Batch {prevBatch.BatchNumber} stock reduced from {prevBatch.AvailableBeforeAllocation:N2} to {currBatch.AvailableBeforeAllocation:N2}");
                }
            }
        }

        return discrepancies;
    }

    private static List<string> GenerateSuggestions(List<BatchValidationErrorDto> errors)
    {
        var suggestions = new HashSet<string>();

        foreach (var error in errors)
        {
            switch (error.ErrorCode)
            {
                case BatchValidationErrorCode.BatchAllocationRequired:
                    suggestions.Add("Enable auto-allocation or specify batch numbers for batch-managed items");
                    break;

                case BatchValidationErrorCode.InsufficientBatchQuantity:
                case BatchValidationErrorCode.InsufficientTotalStock:
                    suggestions.Add("Check stock levels using GET /api/Stock/{warehouseCode}");
                    suggestions.Add("Use GET /api/Product/{itemCode}/batches/{warehouseCode} to see available batches");
                    suggestions.Add("Consider requesting an inventory transfer to replenish stock");
                    break;

                case BatchValidationErrorCode.BatchNotFound:
                    suggestions.Add("Verify batch numbers are correct");
                    suggestions.Add("Check if batches are in the correct warehouse");
                    break;

                case BatchValidationErrorCode.WarehouseRequired:
                    suggestions.Add("Specify warehouse code for each invoice line");
                    break;

                case BatchValidationErrorCode.LockAcquisitionFailed:
                    suggestions.Add("Wait a moment and retry - another transaction may be in progress");
                    break;

                case BatchValidationErrorCode.BatchQuantityMismatch:
                    suggestions.Add("Ensure batch quantities sum to the line quantity (in inventory UoM)");
                    break;

                // Deliberately says nothing about counting stock or cutting the document. Nobody
                // knows yet whether there is a shortage, and sending someone to the warehouse over
                // an outage wastes their afternoon.
                case BatchValidationErrorCode.StockUnknown:
                    suggestions.Add("Retry in a moment - SAP could not answer the stock read");
                    suggestions.Add("Check SAP Service Layer health if this repeats");
                    break;
            }
        }

        return suggestions.ToList();
    }

    private static BatchValidationErrorDto CreateError(
        BatchValidationErrorCode errorCode,
        int lineNumber,
        string itemCode,
        string? itemName,
        string warehouseCode,
        decimal requestedQuantity,
        decimal availableQuantity,
        string message,
        string suggestedAction,
        List<AvailableBatchDto>? alternativeBatches = null)
    {
        return new BatchValidationErrorDto
        {
            ErrorCode = errorCode,
            LineNumber = lineNumber,
            ItemCode = itemCode,
            ItemName = itemName,
            WarehouseCode = warehouseCode,
            RequestedQuantity = requestedQuantity,
            AvailableQuantity = availableQuantity,
            Message = message,
            SuggestedAction = suggestedAction,
            AlternativeBatches = alternativeBatches?.Take(5).ToList()
        };
    }

    private static DateTime? ParseDate(string? dateString)
    {
        if (string.IsNullOrEmpty(dateString))
            return null;

        if (DateTime.TryParse(dateString, out var date))
            return date;

        return null;
    }

    #endregion
}
