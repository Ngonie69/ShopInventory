using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

/// <summary>/crates/pods/history: the crate PODs that are in, and the one that is open beside them.</summary>
public abstract class CratePodHistoryPageBase : CrateTrackingPageBase, IAsyncDisposable
{
    protected const string Driver = "Driver";
    protected const string Merchandiser = "Merchandiser";
    private const string Everyone = "all";

    protected override bool LoadsGrvs => false;

    // ── The list ────────────────────────────────────────────────────────────

    protected static readonly (string Key, string Label)[] PodHistoryRoles =
        [(Everyone, "All"), (Driver, "Driver"), (Merchandiser, "Merch")];

    private string podHistorySearch = string.Empty;
    private string podHistoryRole = Everyone;
    private string podHistorySpan = PodDateSpan.Any;
    private DateTime? podHistoryFromDate;
    private DateTime? podHistoryToDate;

    protected int podHistoryPage = 1;
    protected bool filtersOpen;

    // Every filter goes back to page one, or a narrowed list could open past its end.
    protected string PodHistorySearch
    {
        get => podHistorySearch;
        set => SetPodHistoryFilter(ref podHistorySearch, value);
    }

    protected string PodHistoryRole
    {
        get => podHistoryRole;
        set => SetPodHistoryFilter(ref podHistoryRole, value);
    }

    protected string PodHistorySpan
    {
        get => podHistorySpan;
        set => SetPodHistoryFilter(ref podHistorySpan, value);
    }

    protected DateTime? PodHistoryFromDate
    {
        get => podHistoryFromDate;
        set => SetPodHistoryFilter(ref podHistoryFromDate, value);
    }

    protected DateTime? PodHistoryToDate
    {
        get => podHistoryToDate;
        set => SetPodHistoryFilter(ref podHistoryToDate, value);
    }

    private void SetPodHistoryFilter<T>(ref T field, T value)
    {
        field = value;
        podHistoryPage = 1;
    }

    protected void ClearPodHistoryFilters()
    {
        podHistorySearch = string.Empty;
        podHistoryRole = Everyone;
        ClearPodHistoryDates();
    }

    protected void ClearPodHistoryDates()
    {
        podHistorySpan = PodDateSpan.Any;
        podHistoryFromDate = null;
        podHistoryToDate = null;
        podHistoryPage = 1;
    }

    protected IEnumerable<CratePodSubmissionDto> FilteredPodHistory => pods
        .Where(MatchesPodHistoryFilters)
        .OrderByDescending(pod => pod.SubmittedAt)
        .ThenByDescending(pod => pod.InvoiceDocNum);

    private bool MatchesPodHistoryFilters(CratePodSubmissionDto pod)
    {
        // The day the row shows, which is Harare's and not the UTC one it is stored in.
        if ((podHistoryRole != Everyone && !IsFrom(pod, podHistoryRole))
            || !PodDateSpan.Includes(podHistorySpan, podHistoryFromDate, podHistoryToDate, IAuditService.ToCAT(pod.SubmittedAt)))
        {
            return false;
        }

        var term = podHistorySearch.Trim();
        return term.Length == 0
            || Has(pod.InvoiceDocNum?.ToString())
            || Has(pod.ShopCardCode)
            || Has(pod.ShopName)
            || Has(pod.SubmittedByUserName)
            || Has(pod.Notes)
            || pod.Attachments.Any(attachment => Has(attachment.FileName));

        bool Has(string? value) => value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
    }

    private static bool IsFrom(CratePodSubmissionDto pod, string role) =>
        string.Equals(pod.SubmissionRole, role, StringComparison.OrdinalIgnoreCase);

    protected static string RoleOf(CratePodSubmissionDto pod) => IsFrom(pod, Merchandiser) ? Merchandiser : Driver;

    protected static string ShopOf(CratePodSubmissionDto pod) =>
        string.IsNullOrWhiteSpace(pod.ShopName) ? pod.ShopCardCode : pod.ShopName;

    protected static string InvoiceOf(CratePodSubmissionDto pod) =>
        pod.InvoiceDocNum?.ToString() ?? $"TX {pod.CrateTransactionId}";

    protected static string DescribeCount(CratePodSubmissionDto pod) => pod.Quantity == pod.ExpectedQuantity
        ? PodRowText.Crates(pod.Quantity)
        : $"{PodRowText.Number(pod.Quantity)} of {PodRowText.Crates(pod.ExpectedQuantity)}";

    // ── The open POD ────────────────────────────────────────────────────────

    private int? viewedDeliveryId;
    private int viewedFile;
    private int previewRequest;
    private bool showPanel;

    protected string viewedRole = Driver;

    /// <summary>On a phone the open POD is a screen of its own over the list; a desktop shows both at once.</summary>
    protected bool viewerOpen;
    protected bool isZoomed;
    protected bool isLoadingPreview;
    protected string? previewUrl;
    protected string? previewProblem;
    protected bool isAskingToDelete;
    protected bool isDeleting;

    /// <summary>What has just been deleted, until another POD is opened.</summary>
    protected string? deletedSays;

    /// <summary>The delivery whose PODs to open on arrival, from the page that uploads them.</summary>
    [SupplyParameterFromQuery(Name = "delivery")]
    public int? InitialDelivery { get; set; }

    [SupplyParameterFromQuery(Name = "from")]
    public string? InitialRole { get; set; }

    protected override async Task OnInitializedAsync()
    {
        await base.OnInitializedAsync();

        if (InitialDelivery is { } id && pods.Where(pod => pod.CrateTransactionId == id).ToList() is { Count: > 0 } sides)
        {
            podHistorySearch = InvoiceOf(sides[0]);
            await ShowAsync(id, sides.Any(pod => RoleOf(pod) == InitialRole) ? InitialRole! : RoleOf(sides[0]));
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
            await JS.InvokeVoidAsync("shopInventory.scrollIntoViewIfAway", "crh-panel");
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException)
        {
            // The POD is open all the same.
        }
    }

    /// <summary>Either side of the open delivery, for what the two have in common.</summary>
    protected CratePodSubmissionDto? AnyViewedPod => ViewedPod ?? PodFrom(Driver) ?? PodFrom(Merchandiser);

    protected CratePodSubmissionDto? ViewedPod => PodFrom(viewedRole);

    protected DocumentAttachmentDto? ViewedAttachment => ViewedPod is { Attachments.Count: > 0 } pod
        ? pod.Attachments.OrderByDescending(attachment => attachment.UploadedAt).ElementAt(viewedFile % pod.Attachments.Count)
        : null;

    protected int ViewedFileNumber => ViewedPod is { Attachments.Count: > 0 } pod ? viewedFile % pod.Attachments.Count + 1 : 0;

    protected bool IsViewed(CratePodSubmissionDto pod) => pod.CrateTransactionId == viewedDeliveryId && IsFrom(pod, viewedRole);

    private CratePodSubmissionDto? PodFrom(string role) => viewedDeliveryId is { } id
        ? pods.FirstOrDefault(pod => pod.CrateTransactionId == id && IsFrom(pod, role))
        : null;

    /// <summary>
    /// What a side counted when its POD is not among those this account is shown. A driver is shown only their
    /// own, and must not be told that nobody has uploaded the other.
    /// </summary>
    protected decimal? CountOutOfReach(string role)
    {
        if (PodFrom(role) is not null || transactions.FirstOrDefault(delivery => delivery.Id == viewedDeliveryId) is not { } delivery)
        {
            return null;
        }

        return role == Merchandiser ? delivery.MerchandiserQuantity : delivery.DriverQuantity;
    }

    protected string DescribeSide(string role) => PodFrom(role) is { } pod
        ? DescribeCount(pod)
        : CountOutOfReach(role) is { } counted ? PodRowText.Crates(counted) : "Not uploaded";

    protected bool CanUploadFrom(string role) => canChoosePodRole || (canSubmitPods && selectedPodRole == role);

    protected Task OpenPodAsync(CratePodSubmissionDto pod) => ShowAsync(pod.CrateTransactionId, RoleOf(pod));

    protected Task ShowSideAsync(string role) => viewedDeliveryId is { } id ? ShowAsync(id, role) : Task.CompletedTask;

    protected Task ShowNextFileAsync() => ShowAsync(viewedDeliveryId!.Value, viewedRole, viewedFile + 1);

    private async Task ShowAsync(int deliveryId, string role, int file = 0)
    {
        if (isDeleting)
        {
            return;
        }

        showPanel = viewedDeliveryId != deliveryId;
        viewedDeliveryId = deliveryId;
        viewedRole = role;
        viewedFile = file;
        viewerOpen = true;
        isZoomed = false;
        isAskingToDelete = false;
        deletedSays = null;
        ClearStatus();
        await LoadPreviewAsync();
    }

    protected Task CloseViewerAsync()
    {
        viewedDeliveryId = null;
        viewerOpen = false;
        deletedSays = null;
        return LoadPreviewAsync();
    }

    private async Task LoadPreviewAsync()
    {
        // Another POD may be opened while this one's document is on its way. The last one asked for is shown.
        var request = ++previewRequest;
        var shown = previewUrl;
        previewUrl = null;
        previewProblem = null;
        isLoadingPreview = false;
        await ReleaseAsync(shown);

        if (ViewedAttachment is not { } attachment || !CanPreview(attachment.MimeType) || request != previewRequest)
        {
            return;
        }

        isLoadingPreview = true;
        await InvokeAsync(StateHasChanged);

        string? url = null;
        string? problem = null;
        try
        {
            url = await JS.InvokeAsync<string>("createAuthenticatedObjectUrl", AttachmentAddress(attachment));
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to preview crate attachment {AttachmentId}", attachment.Id);
            problem = JsInteropErrors.DescribeOrDefault(ex, "The document could not be opened here. Download it to see it.");
        }

        if (request != previewRequest)
        {
            await ReleaseAsync(url);
            return;
        }

        previewUrl = url;
        previewProblem = problem;
        isLoadingPreview = false;
    }

    private async Task ReleaseAsync(string? url)
    {
        if (url is null)
        {
            return;
        }

        try
        {
            await JS.InvokeVoidAsync("revokeObjectUrl", url);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException)
        {
            // The browser has gone, and the document with it.
        }
    }

    protected static bool CanPreview(string? mimeType) => IsImage(mimeType) || IsPdf(mimeType);

    protected static bool IsImage(string? mimeType) => mimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;

    protected static bool IsPdf(string? mimeType) => string.Equals(mimeType, "application/pdf", StringComparison.OrdinalIgnoreCase);

    protected string DeleteQuestion => ViewedPod is { } pod
        ? $"Delete the {viewedRole.ToLowerInvariant()} POD{pod.Attachments.Count switch { 0 => "", 1 => " and its document", var files => $" and its {files} documents" }} for good?"
        : string.Empty;

    protected async Task DeleteViewedPodAsync()
    {
        if (!canDeleteCratePods || isDeleting || ViewedPod is not { } pod)
        {
            return;
        }

        isDeleting = true;
        ClearStatus();
        try
        {
            var (success, message) = await CrateTrackingService.DeletePodAsync(pod.Id);
            if (!success)
            {
                SetStatus(false, message);
                return;
            }

            await CloseViewerAsync();
            deletedSays = $"{RoleOf(pod)} POD deleted";
            await RefreshAllAsync();
        }
        finally
        {
            isDeleting = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        previewRequest++;
        await ReleaseAsync(previewUrl);
        GC.SuppressFinalize(this);
    }
}
