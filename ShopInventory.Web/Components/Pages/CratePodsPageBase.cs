using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

/// <summary>
/// /crates/pods: the list of deliveries, the upload of one that is picked from it, and a batch of files that
/// say in their names which delivery they are for.
/// </summary>
public abstract class CratePodsPageBase : CrateTrackingPageBase
{
    protected const string Driver = "Driver";
    protected const string Merchandiser = "Merchandiser";
    protected const string AcceptedFiles = ".jpg,.jpeg,.png,.webp,.pdf";
    protected const int MaxBulkFiles = 100;

    protected override bool LoadsPods => false;
    protected override bool LoadsGrvs => false;

    // ── The list ────────────────────────────────────────────────────────────

    protected const string ToDo = "todo";
    protected const string Everything = "all";
    private const string DriverDue = "driver";
    private const string MerchDue = "merch";
    private const string Variance = "variance";
    private const string Done = "done";

    protected static readonly (string Key, string Label)[] TransactionFilters =
    [
        (ToDo, "To do"),
        (DriverDue, "Driver due"),
        (MerchDue, "Merch due"),
        (Variance, "Variance"),
        (Done, "Done"),
        (Everything, "All")
    ];

    private string transactionFilterSearch = string.Empty;
    private string transactionFilter = ToDo;
    private string transactionFilterSpan = PodDateSpan.Any;
    private DateTime? transactionFilterFromDate;
    private DateTime? transactionFilterToDate;

    protected int transactionPage = 1;
    protected bool filtersOpen;

    // Every filter goes back to page one, or a narrowed list could open past its end.
    protected string TransactionFilterSearch
    {
        get => transactionFilterSearch;
        set => SetTransactionFilter(ref transactionFilterSearch, value);
    }

    protected string TransactionFilter
    {
        get => transactionFilter;
        set => SetTransactionFilter(ref transactionFilter, value);
    }

    protected string TransactionFilterSpan
    {
        get => transactionFilterSpan;
        set => SetTransactionFilter(ref transactionFilterSpan, value);
    }

    protected DateTime? TransactionFilterFromDate
    {
        get => transactionFilterFromDate;
        set => SetTransactionFilter(ref transactionFilterFromDate, value);
    }

    protected DateTime? TransactionFilterToDate
    {
        get => transactionFilterToDate;
        set => SetTransactionFilter(ref transactionFilterToDate, value);
    }

    private void SetTransactionFilter<T>(ref T field, T value)
    {
        field = value;
        transactionPage = 1;
    }

    protected void ClearTransactionFilters()
    {
        transactionFilterSearch = string.Empty;
        transactionFilter = ToDo;
        ClearTransactionDates();
    }

    protected void ClearTransactionDates()
    {
        transactionFilterSpan = PodDateSpan.Any;
        transactionFilterFromDate = null;
        transactionFilterToDate = null;
        transactionPage = 1;
    }

    protected IEnumerable<CrateTransactionDto> FilteredPodTransactions => PodEligibleTransactions
        .Where(delivery => MatchesFilter(delivery)
            && PodDateSpan.Includes(transactionFilterSpan, transactionFilterFromDate, transactionFilterToDate, delivery.EffectiveDate)
            && MatchesSearch(delivery));

    protected int ToDoCount => PodEligibleTransactions.Count(IsToDo);

    /// <summary>What the search would find with nothing else narrowing the list: a delivery that is done is not in To do.</summary>
    protected int SearchMatchesInAll => string.IsNullOrWhiteSpace(transactionFilterSearch)
        ? 0
        : PodEligibleTransactions.Count(MatchesSearch);

    protected void SearchEverything()
    {
        transactionFilter = Everything;
        ClearTransactionDates();
    }

    private bool MatchesFilter(CrateTransactionDto delivery) => transactionFilter switch
    {
        Everything => true,
        ToDo => IsToDo(delivery),
        _ => StageOf(delivery) == transactionFilter
    };

    private bool MatchesSearch(CrateTransactionDto delivery)
    {
        var term = transactionFilterSearch.Trim();
        return term.Length == 0
            || (delivery.InvoiceDocNum?.ToString().Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
            || delivery.ShopCardCode.Contains(term, StringComparison.OrdinalIgnoreCase)
            || (delivery.ShopName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static string StageOf(CrateTransactionDto delivery) => delivery.Status switch
    {
        "PendingDriverPod" => DriverDue,
        "PendingMerchandiserPod" => MerchDue,
        "VariancePendingGrv" => Variance,
        _ => Done
    };

    /// <summary>
    /// A driver or a merchandiser uploads one side of a delivery, so to them it is done once that side is in,
    /// whatever the other still owes.
    /// </summary>
    protected bool IsToDo(CrateTransactionDto delivery) => canSubmitPods && !canChoosePodRole
        ? CountedBy(delivery, selectedPodRole) is null
        : StageOf(delivery) is DriverDue or MerchDue;

    protected static decimal? CountedBy(CrateTransactionDto delivery, string role) =>
        role == Merchandiser ? delivery.MerchandiserQuantity : delivery.DriverQuantity;

    protected static string ShopOf(CrateTransactionDto delivery) =>
        string.IsNullOrWhiteSpace(delivery.ShopName) ? delivery.ShopCardCode : delivery.ShopName;

    protected static string InvoiceOf(CrateTransactionDto delivery) =>
        delivery.InvoiceDocNum?.ToString() ?? $"TX {delivery.Id}";

    /// <summary>What one side of a delivery has done: a few words, a tone and a mark that says it without the colour.</summary>
    protected sealed record PodMark(string Text, string Tone, string Path);

    private const string Tick = "M3 8.5l3.3 3.3L13 5";
    private const string Ring = "M8 2.5a5.5 5.5 0 1 0 0 11a5.5 5.5 0 1 0 0-11";
    private const string Dash = "M4 8h8";
    private const string Alert = "M8 3.5v5.5M8 12v.2";

    protected static PodMark DriverMark(CrateTransactionDto delivery) => delivery.DriverQuantity is not { } counted
        ? new("Due", "is-warn", Ring)
        : delivery.HasDriverPodDocument
            ? new(PodRowText.Number(counted), "is-good", Tick)
            : new($"{PodRowText.Number(counted)}, no file", "is-warn", Alert);

    protected static PodMark MerchandiserMark(CrateTransactionDto delivery)
    {
        if (delivery.MerchandiserQuantity is not { } counted)
        {
            // Not late while the driver has yet to deliver.
            return delivery.DriverQuantity is null ? new("Not yet", "is-quiet", Dash) : new("Due", "is-warn", Ring);
        }

        var count = PodRowText.Number(counted);
        return delivery.HasGrv ? new($"{count}, GRV raised", "is-info", Tick)
            : counted != delivery.ExpectedQuantity ? new($"{count}, variance", "is-bad", Alert)
            : delivery.HasMerchandiserPodDocument ? new(count, "is-good", Tick)
            : new($"{count}, no file", "is-warn", Alert);
    }

    // ── One invoice ─────────────────────────────────────────────────────────

    protected enum CratePodUploadMode
    {
        Single,
        Bulk
    }

    protected CratePodUploadMode uploadMode = CratePodUploadMode.Single;

    /// <summary>On a phone the picked delivery is a screen of its own over the list; a desktop shows both at once.</summary>
    protected bool uploadOpen;

    protected decimal podQuantity;
    protected string? podNotes;
    protected IBrowserFile? podFile;
    protected int podFileKey;
    protected bool isSubmittingPod;

    /// <summary>Why the upload did not go, said beside the button that sends it.</summary>
    protected string? podProblem;

    /// <summary>The upload that has just gone, until another delivery is picked.</summary>
    protected SentPod? sentPod;

    protected sealed record SentPod(string Role, string Says, int? NextId, string? NextShop);

    private bool showPanel;

    /// <summary>The delivery to open on arrival, from the page of uploaded PODs.</summary>
    [SupplyParameterFromQuery(Name = "delivery")]
    public int? InitialDelivery { get; set; }

    /// <summary>Whose POD is to be uploaded for <see cref="InitialDelivery" />.</summary>
    [SupplyParameterFromQuery(Name = "from")]
    public string? InitialRole { get; set; }

    protected override async Task OnInitializedAsync()
    {
        await base.OnInitializedAsync();

        if (InitialDelivery is { } id && canSubmitPods && FindDelivery(id) is not null)
        {
            OpenUploadFor(id);
            ShowInList(id);
            if (canChoosePodRole && InitialRole is Driver or Merchandiser)
            {
                ChoosePodRole(InitialRole);
            }
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!showPanel)
        {
            return;
        }

        // On a window too narrow for two columns the panel is under the list, off the screen.
        showPanel = false;
        try
        {
            await JS.InvokeVoidAsync("shopInventory.scrollIntoViewIfAway", "crx-panel");
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException)
        {
            // The panel is open all the same.
        }
    }

    protected CrateTransactionDto? SelectedPodTransaction =>
        selectedPodTransactionId is { } id ? FindDelivery(id) : null;

    private CrateTransactionDto? FindDelivery(int id) => transactions.FirstOrDefault(delivery => delivery.Id == id);

    /// <summary>A file input holds what was chosen in it only while it is on the page, so nothing may move while a file is sent.</summary>
    protected bool IsUploading => isSubmittingPod || isBulkUploadingPods;

    protected void SwitchUploadMode(CratePodUploadMode mode)
    {
        if (!IsUploading)
        {
            uploadMode = mode;
        }
    }

    /// <summary>A row of the list: that delivery, ready for its document.</summary>
    protected void OpenUploadFor(int transactionId)
    {
        if (IsUploading || FindDelivery(transactionId) is not { } delivery)
        {
            return;
        }

        // Going back to the one that was open finds it as it was left. Another starts clean: a photo of one
        // shop's sheet must not go to the next.
        if (selectedPodTransactionId != transactionId)
        {
            ResetPodForm();
            selectedPodTransactionId = transactionId;
            if (canChoosePodRole)
            {
                selectedPodRole = delivery.DriverQuantity is null ? Driver : Merchandiser;
            }

            podQuantity = SuggestedQuantity(delivery);
        }

        ClearStatus();
        sentPod = null;
        uploadMode = CratePodUploadMode.Single;
        uploadOpen = true;
        showPanel = true;
    }

    protected void ClosePodPanel()
    {
        if (IsUploading)
        {
            return;
        }

        ResetPodForm();
        sentPod = null;
        uploadOpen = false;
    }

    protected void ChoosePodRole(string role)
    {
        selectedPodRole = role;
        if (SelectedPodTransaction is { } delivery)
        {
            podQuantity = SuggestedQuantity(delivery);
        }
    }

    private decimal SuggestedQuantity(CrateTransactionDto delivery) =>
        PodRowText.Plain(CountedBy(delivery, selectedPodRole) ?? delivery.ExpectedQuantity);

    protected void StepPodQuantity(int by) => podQuantity = Math.Max(0, podQuantity + by);

    protected static string DescribeDifference(decimal counted, decimal invoiced) => counted == invoiced
        ? "Same as the invoice"
        : $"{PodRowText.Number(Math.Abs(counted - invoiced))} {(counted < invoiced ? "fewer" : "more")} than the invoice";

    protected void OnPodFileSelected(InputFileChangeEventArgs e)
    {
        if (e.FileCount == 0)
        {
            return;
        }

        var file = e.GetMultipleFiles(e.FileCount)[0];
        podProblem = DescribeFileProblem(file) is { } problem ? $"{file.Name}: {problem}" : null;
        podFile = podProblem is null ? file : null;
    }

    protected void RemovePodFile()
    {
        podFile = null;
        podProblem = null;
        podFileKey++;
    }

    /// <summary>A file that is dropped has not been through the picker, which offers only the kinds that are taken.</summary>
    private static string? DescribeFileProblem(IBrowserFile file) =>
        !AcceptedFiles.Split(',').Contains(Path.GetExtension(file.Name), StringComparer.OrdinalIgnoreCase)
            ? "wrong file type"
            : file.Size > Services.CrateTrackingService.MaxUploadSize
                ? $"larger than {FormatFileSize(Services.CrateTrackingService.MaxUploadSize)}"
                : null;

    protected async Task SubmitPodAsync()
    {
        if (IsUploading || SelectedPodTransaction is not { } delivery || podFile is null)
        {
            return;
        }

        podProblem = null;
        if (podQuantity < 0)
        {
            podProblem = "The crates counted cannot be fewer than none.";
            return;
        }

        isSubmittingPod = true;
        try
        {
            var role = selectedPodRole;
            var next = NextToDo(delivery.Id);
            var (success, message, _) = await CrateTrackingService.UploadCratePodAsync(
                delivery.Id,
                podQuantity,
                podFile,
                canChoosePodRole ? role : null,
                podNotes);

            if (!success)
            {
                podProblem = message;
                return;
            }

            var other = role == Driver && delivery.MerchandiserQuantity is null ? " The merchandiser’s POD is still due."
                : role == Merchandiser && delivery.DriverQuantity is null ? " The driver’s POD is still due."
                : string.Empty;
            sentPod = new(
                role,
                $"{ShopOf(delivery)}, invoice {InvoiceOf(delivery)}, {PodRowText.Crates(podQuantity)}.{other}",
                next?.Id,
                next is null ? null : ShopOf(next));
            ResetPodForm();
        }
        finally
        {
            isSubmittingPod = false;
        }

        // It is in: the next one need not wait for the list to be read again.
        await InvokeAsync(StateHasChanged);
        await RefreshAllAsync();
    }

    private CrateTransactionDto? NextToDo(int afterId)
    {
        var list = FilteredPodTransactions.ToList();
        var at = list.FindIndex(delivery => delivery.Id == afterId);
        return list.Skip(at + 1).Concat(list.Take(at + 1))
            .FirstOrDefault(delivery => delivery.Id != afterId && IsToDo(delivery));
    }

    protected void OpenNext()
    {
        if (sentPod?.NextId is { } id && FindDelivery(id) is not null)
        {
            OpenUploadFor(id);
            ShowInList(id);
            return;
        }

        ClosePodPanel();
    }

    private void ShowInList(int id)
    {
        var at = FilteredPodTransactions.ToList().FindIndex(delivery => delivery.Id == id);
        if (at >= 0)
        {
            transactionPage = at / PodPager.PageSize + 1;
        }
    }

    private void ResetPodForm()
    {
        selectedPodTransactionId = null;
        podQuantity = 0;
        podNotes = null;
        RemovePodFile();
    }

    // ── Several invoices ────────────────────────────────────────────────────

    protected enum BulkCrateFileStatus
    {
        Checking,

        /// <summary>The file's name did not say which delivery it is for. The row asks.</summary>
        Asking,
        Ready,
        Uploading,
        Uploaded,

        /// <summary>It did not go, and may if it is tried again.</summary>
        Failed,

        /// <summary>It cannot go.</summary>
        Refused
    }

    protected sealed class BulkCrateFileMapping
    {
        public IBrowserFile File { get; init; } = default!;
        public string FileName { get; init; } = string.Empty;
        public long FileSize { get; init; }
        public int? InvoiceDocNum { get; set; }
        public string? SubmissionRole { get; set; }
        public int? CrateTransactionId { get; set; }
        public string? ShopName { get; set; }
        public decimal ExpectedQuantity { get; set; }
        public decimal Quantity { get; set; }

        /// <summary>The count was typed, so finding the delivery again does not put the invoice's back.</summary>
        public bool QuantityIsTyped { get; set; }
        public bool HasExistingSubmission { get; set; }
        public BulkCrateFileStatus Status { get; set; } = BulkCrateFileStatus.Checking;

        /// <summary>The invoice was not in the file's name or not found, so the row has a box for it.</summary>
        public bool AsksForInvoice { get; set; }

        /// <summary>What the row asks, or why the file did not go.</summary>
        public string? Problem { get; set; }

        /// <summary>Counts the checks, so that an answer to one that has been overtaken is not taken.</summary>
        public int Check { get; set; }
    }

    protected static readonly NocturneSelectOption<string>[] BulkRoleOptions =
        [new(Driver, "Driver", "info"), new(Merchandiser, "Merch", "accent")];

    protected int bulkPodFileKey;
    protected readonly List<BulkCrateFileMapping> crateBulkMappings = [];
    protected string? bulkPodNotes;
    protected bool isBulkUploadingPods;
    protected string? bulkUploadProgress;
    protected string? bulkMessage;

    protected int CountBulk(params BulkCrateFileStatus[] statuses) => crateBulkMappings.Count(file => statuses.Contains(file.Status));

    protected bool BulkIsFinished => crateBulkMappings.Count > 0 && crateBulkMappings.All(file => file.Status == BulkCrateFileStatus.Uploaded);

    protected string BulkHeading
    {
        get
        {
            var ready = CountBulk(BulkCrateFileStatus.Ready);
            var sent = CountBulk(BulkCrateFileStatus.Uploaded);
            var checking = CountBulk(BulkCrateFileStatus.Checking);
            return isBulkUploadingPods ? $"Uploading {bulkUploadProgress}"
                : ready > 0 ? $"{ready} {(ready == 1 ? "file" : "files")} ready"
                : checking > 0 ? $"Checking {checking} {(checking == 1 ? "file" : "files")}…"
                : sent > 0 ? $"{sent} {(sent == 1 ? "POD" : "PODs")} uploaded"
                : crateBulkMappings.Count > 0 ? "No files ready yet"
                : "Add the signed PODs";
        }
    }

    /// <summary>What is left to do in the list, and whether anything is.</summary>
    protected (string Text, bool IsWarning) BulkAttention
    {
        get
        {
            var asking = CountBulk(BulkCrateFileStatus.Asking);
            var stuck = CountBulk(BulkCrateFileStatus.Failed, BulkCrateFileStatus.Refused);
            var count = asking + stuck;
            return count > 0
                ? ($"{count} {(count == 1 ? "file needs" : "files need")} {(stuck == 0 ? "an answer" : "attention")} in the list", true)
                : (crateBulkMappings.Count > 0 ? "Nothing else to fix" : "Drop a whole batch at once", false);
        }
    }

    protected async Task OnBulkPodFilesSelected(InputFileChangeEventArgs e)
    {
        if (e.FileCount == 0 || isBulkUploadingPods)
        {
            return;
        }

        var room = MaxBulkFiles - crateBulkMappings.Count(file => file.Status != BulkCrateFileStatus.Uploaded);
        var chosen = e.GetMultipleFiles(e.FileCount);
        var added = chosen.Take(room).Select(file =>
        {
            var problem = DescribeFileProblem(file);
            return new BulkCrateFileMapping
            {
                File = file,
                FileName = file.Name,
                FileSize = file.Size,
                InvoiceDocNum = TryExtractInvoiceDocNum(file.Name),
                // Someone who uploads for one side only need not say which it is.
                SubmissionRole = TryInferSubmissionRole(file.Name) ?? (canChoosePodRole ? null : selectedPodRole),
                Status = problem is null ? BulkCrateFileStatus.Checking : BulkCrateFileStatus.Refused,
                Problem = problem is null ? null : char.ToUpperInvariant(problem[0]) + problem[1..]
            };
        }).ToList();

        bulkMessage = chosen.Count > added.Count
            ? $"{chosen.Count - added.Count} of the {chosen.Count} files were left out: {MaxBulkFiles} can go at once."
            : null;

        // The new ones on top, and of those the ones with something to answer, once that is known. Any that
        // was taken off the list in the meantime stays off it.
        crateBulkMappings.InsertRange(0, added);
        await CheckBulkFilesAsync(added);
        var kept = added.Where(crateBulkMappings.Remove).ToList();
        crateBulkMappings.InsertRange(0, kept.OrderBy(file => file.Status == BulkCrateFileStatus.Ready));
    }

    protected async Task SetBulkInvoiceAsync(BulkCrateFileMapping file, string? typed)
    {
        file.InvoiceDocNum = int.TryParse(typed?.Trim().TrimStart('#'), out var number) && number > 0 ? number : null;
        file.QuantityIsTyped = false;
        await CheckBulkFilesAsync([file]);
    }

    protected async Task SetBulkRoleAsync(BulkCrateFileMapping file, string? role)
    {
        file.SubmissionRole = role;
        await CheckBulkFilesAsync([file]);
    }

    protected void SetBulkQuantity(BulkCrateFileMapping file, ChangeEventArgs e)
    {
        if (decimal.TryParse(e.Value?.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var counted) && counted >= 0)
        {
            file.Quantity = counted;
            file.QuantityIsTyped = true;
        }
    }

    /// <summary>Finds each file's delivery, or what has to be asked before it can be found.</summary>
    protected async Task CheckBulkFilesAsync(IReadOnlyList<BulkCrateFileMapping> files)
    {
        var asked = new List<(BulkCrateFileMapping File, int Check)>();
        foreach (var file in files.Where(file => file.Status is not (BulkCrateFileStatus.Refused or BulkCrateFileStatus.Uploading or BulkCrateFileStatus.Uploaded)))
        {
            file.Check++;
            file.CrateTransactionId = null;
            file.HasExistingSubmission = false;
            file.Problem = null;

            if (file.InvoiceDocNum is not { } invoice)
            {
                Ask(file, "Which invoice?", asksForInvoice: true);
            }
            else if (file.SubmissionRole is null)
            {
                // The check is of an invoice and a role. Until there is one, the list says whose invoice this is.
                var delivery = PodEligibleTransactions.FirstOrDefault(delivery => delivery.InvoiceDocNum == invoice);
                file.ShopName = delivery is null ? null : ShopOf(delivery);
                Ask(file, "Driver or merch?", asksForInvoice: false);
            }
            else
            {
                file.Status = BulkCrateFileStatus.Checking;
                asked.Add((file, file.Check));
            }
        }

        foreach (var group in asked.GroupBy(entry => entry.File.SubmissionRole!))
        {
            var response = await CrateTrackingService.ValidateBulkCratePodsAsync(
                group.Select(entry => entry.File.InvoiceDocNum!.Value).Distinct().ToList(), group.Key);

            foreach (var (file, check) in group.Where(entry => entry.File.Check == entry.Check))
            {
                TakeAnswer(file, response, response?.Results.FirstOrDefault(result => result.InvoiceDocNum == file.InvoiceDocNum));
            }
        }

        static void Ask(BulkCrateFileMapping file, string question, bool asksForInvoice)
        {
            file.Status = BulkCrateFileStatus.Asking;
            file.Problem = question;
            file.AsksForInvoice = asksForInvoice;
        }

        static void TakeAnswer(BulkCrateFileMapping file, BulkCratePodValidationResponse? response, BulkCratePodValidationResult? found)
        {
            if (response is null)
            {
                file.Status = BulkCrateFileStatus.Failed;
                file.Problem = "Could not be checked";
            }
            else if (found is not { Found: true })
            {
                Ask(file, "Invoice not found", asksForInvoice: true);
                // Someone with no section to upload for is told so in the same place.
                if (found?.ErrorMessage is { } reason && !reason.StartsWith("Invoice #", StringComparison.Ordinal))
                {
                    file.Problem = reason;
                }
            }
            else
            {
                file.AsksForInvoice = false;
                file.ShopName = string.IsNullOrWhiteSpace(found.ShopName) ? found.ShopCardCode : found.ShopName;
                file.ExpectedQuantity = found.ExpectedQuantity;
                if (!file.QuantityIsTyped)
                {
                    file.Quantity = PodRowText.Plain(found.ExistingQuantity ?? found.ExpectedQuantity);
                }

                if (!found.CanUpload || found.CrateTransactionId is null)
                {
                    file.Status = BulkCrateFileStatus.Refused;
                    file.Problem = found.ErrorMessage ?? $"Cannot be uploaded as a {file.SubmissionRole!.ToLowerInvariant()} POD";
                    return;
                }

                file.CrateTransactionId = found.CrateTransactionId;
                file.HasExistingSubmission = found.HasExistingSubmission || found.ExistingAttachmentCount > 0;
                file.Status = BulkCrateFileStatus.Ready;
            }
        }
    }

    protected async Task ExecuteBulkPodUploadAsync()
    {
        var ready = crateBulkMappings.Where(file => file.Status == BulkCrateFileStatus.Ready).ToList();
        if (IsUploading || ready.Count == 0)
        {
            return;
        }

        isBulkUploadingPods = true;
        bulkMessage = null;
        try
        {
            for (var index = 0; index < ready.Count; index++)
            {
                var file = ready[index];
                bulkUploadProgress = $"{index + 1} of {ready.Count}";
                file.Status = BulkCrateFileStatus.Uploading;
                await InvokeAsync(StateHasChanged);

                var (success, message, _) = await CrateTrackingService.UploadCratePodAsync(
                    file.CrateTransactionId!.Value,
                    file.Quantity,
                    file.File,
                    file.SubmissionRole,
                    bulkPodNotes);

                file.Status = success ? BulkCrateFileStatus.Uploaded : BulkCrateFileStatus.Failed;
                file.Problem = success ? null : message;
            }
        }
        finally
        {
            isBulkUploadingPods = false;
            bulkUploadProgress = null;
        }

        await InvokeAsync(StateHasChanged);
        await RefreshAllAsync();
    }

    protected void ClearCrateBulkUpload()
    {
        crateBulkMappings.Clear();
        bulkPodNotes = null;
        bulkMessage = null;
        bulkPodFileKey++;
    }

    protected void RemoveCrateBulkMapping(BulkCrateFileMapping file) => crateBulkMappings.Remove(file);

    protected static int? TryExtractInvoiceDocNum(string? fileName)
    {
        var match = Regex.Match(fileName ?? string.Empty, @"^\s*(\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, out var invoiceDocNum) && invoiceDocNum > 0
            ? invoiceDocNum
            : null;
    }

    protected static string? TryInferSubmissionRole(string? fileName)
    {
        var name = fileName ?? string.Empty;
        var saysDriver = Regex.IsMatch(name, @"(?:^|[^a-z0-9])(driver|drv)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase);
        var saysMerchandiser = Regex.IsMatch(name, @"(?:^|[^a-z0-9])(merch|merchandiser)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase);

        return (saysDriver, saysMerchandiser) switch
        {
            (true, false) => Driver,
            (false, true) => Merchandiser,
            _ => null
        };
    }

    protected static string FormatFileSize(long sizeInBytes) => sizeInBytes switch
    {
        < 1024 => $"{sizeInBytes} B",
        < 1024 * 1024 => $"{sizeInBytes / 1024d:#,0.#} KB",
        _ => $"{sizeInBytes / (1024d * 1024d):#,0.#} MB"
    };
}
