using System.Globalization;
using System.Text.RegularExpressions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using ShopInventory.Web.Features.RepBudgets;

namespace ShopInventory.Web.Components.Pages;

public partial class RepBudgets
{
    private const string ReportTab = "report";
    private const string BudgetsTab = "budgets";
    private const string EmailsTab = "emails";
    private const string NewChainKey = "new";

    /// <summary>The largest workbook the API reads, less a little for base64.</summary>
    private const long MaximumWorkbookBytes = 5 * 1024 * 1024;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ILogger<RepBudgets> Logger { get; set; } = default!;

    [CascadingParameter] private Task<AuthenticationState>? AuthTask { get; set; }

    private bool IsAdmin;
    private bool CanSet;
    private bool SeesAll;
    private string tab = ReportTab;

    private static DateTime TodayCat => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, CatZone).Date;
    private static DateTime Yesterday => TodayCat.AddDays(-1);

    private static readonly TimeZoneInfo CatZone = FindCat();

    protected override async Task OnInitializedAsync()
    {
        if (AuthTask is not null)
        {
            var user = (await AuthTask).User;
            IsAdmin = user.IsInRole("Admin");
            CanSet = IsAdmin;
            SeesAll = IsAdmin || user.IsInRole("Manager");
        }

        day = Yesterday;
        budgetMonth = new DateTime(TodayCat.Year, TodayCat.Month, 1);
        await LoadReportAsync();
    }

    private async Task OpenAsync(string next)
    {
        tab = next;
        if (next == BudgetsTab && setup is null)
        {
            // The chains are ours and come at once; SAP's customer list can take minutes. So the list loads on
            // its own and names the stores' pickers when it comes, and the tab never waits for it.
            _ = LoadCustomersInBackgroundAsync();
            await LoadSetupAsync();
        }
        else if (next == EmailsTab && schedule is null)
        {
            await Task.WhenAll(LoadScheduleAsync(), setup is null ? LoadSetupAsync() : Task.CompletedTask);
        }
    }

    // ── Report ─────────────────────────────────────────────────────────────────────────────

    private DateTime? day;
    private RepBudgetReport? report;
    private bool reportLoading;
    private string? reportError;
    private bool downloading;
    private bool emailOpen;
    private string? previewHtml;
    private string repFilter = string.Empty;
    private int reportVersion;

    private async Task LoadReportAsync()
    {
        var version = ++reportVersion;
        reportLoading = true;
        reportError = null;
        previewHtml = null;
        try
        {
            var asOf = day ?? Yesterday;
            var result = await Mediator.Send(new GetRepBudgetReportQuery(asOf));
            if (version != reportVersion)
            {
                return;
            }

            if (result.IsError)
            {
                reportError = result.FirstError.Description;
                report = null;
                return;
            }

            report = result.Value;
            if (report.Reps.All(rep => rep.Name != repFilter))
            {
                repFilter = string.Empty;
            }

            if (emailOpen)
            {
                await LoadPreviewAsync();
            }
        }
        finally
        {
            if (version == reportVersion)
            {
                reportLoading = false;
            }
        }
    }

    private async Task OnDayChangedAsync(DateTime? chosen)
    {
        if (chosen is not { } picked)
        {
            return;
        }

        day = picked.Date > TodayCat ? TodayCat : picked.Date;
        await LoadReportAsync();
    }

    private async Task StepAsync(int days)
    {
        var next = (day ?? Yesterday).AddDays(days);
        day = next > TodayCat ? TodayCat : next;
        await LoadReportAsync();
    }

    private async Task ShowYesterdayAsync()
    {
        day = Yesterday;
        await LoadReportAsync();
    }

    private async Task ToggleEmailAsync()
    {
        emailOpen = !emailOpen;
        if (emailOpen && previewHtml is null)
        {
            await LoadPreviewAsync();
        }
    }

    private async Task LoadPreviewAsync()
    {
        var result = await Mediator.Send(new GetRepBudgetEmailPreviewQuery(day ?? Yesterday));
        if (result.IsError)
        {
            reportError = result.FirstError.Description;
            emailOpen = false;
            return;
        }

        previewHtml = result.Value;
    }

    private string PreviewDocument =>
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>body{margin:0;padding:24px 16px;background:#ffffff;}</style></head><body>"
        + previewHtml
        + "</body></html>";

    private async Task DownloadAsync()
    {
        downloading = true;
        try
        {
            var asOf = day ?? Yesterday;
            var result = await Mediator.Send(new GetRepBudgetWorkbookQuery(asOf));
            if (result.IsError)
            {
                reportError = result.FirstError.Description;
                return;
            }

            await JS.InvokeVoidAsync("downloadFile", $"rep-budgets-{asOf.ToString("yyyy-MM-dd", Invariant)}.xlsx", Convert.ToBase64String(result.Value));
        }
        finally
        {
            downloading = false;
        }
    }

    private List<RepBudgetRepRow> ShownReps =>
        report is null ? [] : repFilter.Length == 0 ? report.Reps : report.Reps.Where(rep => rep.Name == repFilter).ToList();

    private RepBudgetFigures ShownTotal =>
        repFilter.Length == 0 || ShownReps.Count == 0 ? report!.Total : ShownReps[0].Total;

    private IEnumerable<INocturneSelectOption<string>> RepFilterOptions =>
        new[] { new NocturneSelectOption<string>(string.Empty, "All reps") { RuleAfter = true, IsUnset = true } }
            .Concat((report?.Reps ?? []).Select(rep => new NocturneSelectOption<string>(rep.Name, rep.Name)));

    private static int UnmatchedStores(List<RepBudgetRepRow> reps) =>
        reps.SelectMany(rep => rep.Chains).SelectMany(chain => chain.Stores).Count(store => store.CardCode is null);

    // ── Budgets ────────────────────────────────────────────────────────────────────────────

    private DateTime budgetMonth;
    private RepBudgetSetup? setup;
    private bool setupLoading;
    private string? budgetError;
    private string? budgetStatus;
    private string? importSummary;
    private bool saving;
    private bool importing;
    private int fileKey;
    private string? selectedChainKey;
    private ChainEdit? editing;

    private List<NocturnePickerOption> CustomerOptions = [];
    private bool customersLoading;
    private string? customersError;

    private bool Busy => saving || importing || setupLoading;

    private sealed class ChainEdit
    {
        public int? Id { get; init; }
        public string Name { get; set; } = string.Empty;
        public Guid? RepUserId { get; set; }
        public bool IsActive { get; set; } = true;
        public List<StoreEdit> Stores { get; set; } = [];
        public bool Changed { get; set; }
        public string? UpdatedByName { get; init; }
        public DateTime? UpdatedAtUtc { get; init; }
    }

    private sealed class StoreEdit
    {
        public int? Id { get; set; }
        public string Label { get; set; } = string.Empty;
        public string? CardCode { get; set; }
        public decimal? Budget { get; set; }
        public decimal? PreviousBudget { get; set; }
        public bool Changed { get; set; }
        public string? Note { get; set; }
        public string NoteTone { get; set; } = "warn";
    }

    private async Task LoadSetupAsync()
    {
        setupLoading = true;
        budgetError = null;
        try
        {
            var result = await Mediator.Send(new GetRepBudgetSetupQuery(budgetMonth));
            if (result.IsError)
            {
                budgetError = result.FirstError.Description;
                return;
            }

            Show(result.Value, selectedChainKey);
        }
        finally
        {
            setupLoading = false;
        }
    }

    /// <summary>Reads SAP's customer list off the tab's own path, and redraws the tab when it lands.</summary>
    private async Task LoadCustomersInBackgroundAsync()
    {
        try
        {
            await LoadCustomersAsync();
        }
        catch (OperationCanceledException)
        {
            // The page was left, or the circuit closed, while SAP was still reading.
            customersLoading = false;
            return;
        }
        catch (Exception ex)
        {
            customersLoading = false;
            customersError = "Could not read SAP's customers.";
            Logger.LogError(ex, "Rep budgets could not read SAP's customer list");
        }

        try
        {
            await InvokeAsync(StateHasChanged);
        }
        catch (ObjectDisposedException)
        {
            // The circuit closed while SAP was still reading.
        }
    }

    private async Task RetryCustomersAsync()
    {
        customersError = null;
        await LoadCustomersInBackgroundAsync();
    }

    private async Task LoadCustomersAsync()
    {
        if (CustomerOptions.Count > 0 || customersLoading)
        {
            return;
        }

        customersLoading = true;
        customersError = null;
        try
        {
            var result = await Mediator.Send(new GetRepBudgetCustomersQuery());
            if (result.IsError)
            {
                customersError = result.FirstError.Description;
                return;
            }

            CustomerOptions = result.Value
                .OrderBy(customer => customer.CardName, StringComparer.OrdinalIgnoreCase)
                .Select(customer => new NocturnePickerOption(customer.CardCode, customer.CardName.Length > 0 ? customer.CardName : customer.CardCode, customer.CardCode))
                .ToList();
        }
        finally
        {
            customersLoading = false;
        }
    }

    /// <summary>Shows a freshly read setup, on the chain asked for, else the first.</summary>
    private void Show(RepBudgetSetup fresh, string? key)
    {
        setup = fresh;
        var wanted = key == NewChainKey ? null : fresh.Chains.FirstOrDefault(chain => chain.Id.ToString(Invariant) == key) ?? fresh.Chains.FirstOrDefault();
        if (key == NewChainKey || wanted is null)
        {
            selectedChainKey = NewChainKey;
            editing = new ChainEdit();
            return;
        }

        selectedChainKey = wanted.Id.ToString(Invariant);
        editing = Edit(wanted);
    }

    private static ChainEdit Edit(RepBudgetSetupChain chain) => new()
    {
        Id = chain.Id,
        Name = chain.Name,
        RepUserId = chain.RepUserId,
        IsActive = chain.IsActive,
        UpdatedByName = chain.UpdatedByName,
        UpdatedAtUtc = chain.UpdatedAtUtc,
        Stores = chain.Stores.Select(store => new StoreEdit
        {
            Id = store.Id,
            Label = store.Label,
            CardCode = store.CardCode,
            Budget = store.Budget,
            PreviousBudget = store.PreviousBudget,
            Note = store.IsActive ? null : "Dropped from the list, with a budget this month"
        }).ToList()
    };

    private IEnumerable<INocturneSelectOption<string>> ChainOptions =>
        (setup?.Chains ?? [])
            .Select(chain => (INocturneSelectOption<string>)new NocturneSelectOption<string>(
                chain.Id.ToString(Invariant),
                chain.IsActive ? $"{chain.Name}{(chain.RepName is null ? " · unassigned" : $" · {chain.RepName}")}" : $"{chain.Name} · retired",
                chain.IsActive ? null : "neutral"))
            .Append(new NocturneSelectOption<string>(NewChainKey, "New chain…", "accent"));

    private IEnumerable<INocturneSelectOption<string>> RepOptions =>
        new[] { new NocturneSelectOption<string>(string.Empty, "Unassigned") { RuleAfter = true, IsUnset = true } }
            .Concat((setup?.Reps ?? []).Select(rep => new NocturneSelectOption<string>(rep.UserId.ToString(), $"{rep.Name} · {rep.Role}")));

    private void SelectChain(string? key)
    {
        if (setup is null || key is null)
        {
            return;
        }

        budgetStatus = null;
        budgetError = null;
        importSummary = null;
        Show(setup, key);
    }

    private void SetRep(string? value)
    {
        if (editing is null)
        {
            return;
        }

        editing.RepUserId = Guid.TryParse(value, out var id) ? id : null;
        editing.Changed = true;
    }

    private async Task OnBudgetMonthChangedAsync(DateTime? chosen)
    {
        if (chosen is not { } picked)
        {
            return;
        }

        budgetMonth = new DateTime(picked.Year, picked.Month, 1);
        importSummary = null;
        budgetStatus = null;
        await LoadSetupAsync();
    }

    private void Change(StoreEdit store, Action change)
    {
        change();
        store.Changed = true;
        if (editing is not null)
        {
            editing.Changed = true;
        }
    }

    private void AddStore()
    {
        editing?.Stores.Add(new StoreEdit { Changed = true });
        if (editing is not null)
        {
            editing.Changed = true;
        }
    }

    private void RemoveStore(StoreEdit store)
    {
        if (editing is null)
        {
            return;
        }

        editing.Stores.Remove(store);
        editing.Changed = true;
    }

    private void CopyPreviousBudgets()
    {
        if (editing is null)
        {
            return;
        }

        foreach (var store in editing.Stores.Where(store => store.PreviousBudget is not null && store.Budget is null))
        {
            Change(store, () => store.Budget = store.PreviousBudget);
        }
    }

    private async Task OnWorkbookChosenAsync(InputFileChangeEventArgs e)
    {
        if (editing is null)
        {
            return;
        }

        importing = true;
        budgetError = null;
        budgetStatus = null;
        importSummary = null;
        try
        {
            var file = e.File;
            if (file.Size > MaximumWorkbookBytes)
            {
                budgetError = "A budget workbook must be under 5 MB.";
                return;
            }

            using var stream = new MemoryStream();
            await using (var upload = file.OpenReadStream(MaximumWorkbookBytes))
            {
                await upload.CopyToAsync(stream);
            }

            var result = await Mediator.Send(new ReadRepBudgetWorkbookCommand(file.Name, stream.ToArray(), budgetMonth, editing.Id));
            if (result.IsError)
            {
                budgetError = result.FirstError.Description;
                return;
            }

            var read = result.Value;

            // A new chain whose workbook names one already set up fills that chain instead.
            if (editing.Id is null && read.ChainId is { } existing && setup?.Chains.FirstOrDefault(chain => chain.Id == existing) is { } match)
            {
                selectedChainKey = match.Id.ToString(Invariant);
                editing = Edit(match);
            }

            if (editing.Name.Trim().Length == 0)
            {
                editing.Name = read.ChainName;
            }

            Merge(editing, read);
        }
        finally
        {
            importing = false;
            fileKey++;
        }
    }

    /// <summary>
    /// The workbook's stores, in its order, over the grid: a store already listed gets the workbook's budget and,
    /// if it has none, the suggested customer; a new one is added. A listed store the workbook lacks stays, marked.
    /// </summary>
    private void Merge(ChainEdit chain, RepBudgetWorkbookImport read)
    {
        var before = chain.Stores.ToList();
        var merged = new List<StoreEdit>();
        foreach (var row in read.Rows)
        {
            var store = before.FirstOrDefault(candidate => row.StoreId is { } id && candidate.Id == id)
                ?? before.FirstOrDefault(candidate => Normalise(candidate.Label) == Normalise(row.Label))
                ?? new StoreEdit { Label = row.Label };
            before.Remove(store);

            store.Budget = row.Budget;
            store.Changed = true;
            store.Note = null;
            if (store.CardCode is null && row.CardCode is not null)
            {
                store.CardCode = row.CardCode;
                if (row.Match == "suggested")
                {
                    store.Note = $"Matched to {row.CardName} by name: check it.";
                    store.NoteTone = "warn";
                }
            }
            else if (store.CardCode is null)
            {
                store.Note = row.Candidates.Count > 0
                    ? $"No clear SAP customer. Closest: {string.Join("; ", row.Candidates.Select(candidate => $"{candidate.CardName} ({candidate.CardCode})"))}"
                    : "No SAP customer found by that name.";
                store.NoteTone = "bad";
            }

            if (row.Budget is null)
            {
                store.Note = (store.Note is null ? string.Empty : store.Note + " ") + $"No {read.BudgetHeading} in the workbook.";
            }

            merged.Add(store);
        }

        foreach (var left in before)
        {
            left.Note = "Not in the workbook: remove it, or keep it and its budget.";
            left.NoteTone = "warn";
            merged.Add(left);
        }

        chain.Stores = merged;
        chain.Changed = true;

        var suggested = read.Rows.Count(row => row.Match == "suggested");
        var none = read.Rows.Count(row => row.Match == "none");
        importSummary = $"Read {read.Rows.Count} stores from the sheet “{read.SheetName}”, column “{read.BudgetHeading}”, "
            + $"totalling {Money(read.Rows.Sum(row => row.Budget ?? 0m))}. "
            + $"{read.Rows.Count - suggested - none} already had their customer, {suggested} matched by name (check them), {none} need one chosen. "
            + (read.Rows.Any(row => row.SheetActual is not null) ? $"The workbook's {read.ActualHeading} totals {Money(read.Rows.Sum(row => row.SheetActual ?? 0m))}, a check against the report. " : string.Empty)
            + "Nothing is saved until you Save.";
    }

    private async Task SaveChainAsync()
    {
        if (editing is null)
        {
            return;
        }

        saving = true;
        budgetError = null;
        budgetStatus = null;
        try
        {
            var stores = editing.Stores
                .Where(store => store.Label.Trim().Length > 0 || store.CardCode is not null || store.Budget is not null)
                .Select(store => new RepBudgetStoreInput(store.Id, store.Label, store.CardCode, store.Budget))
                .ToList();
            var result = await Mediator.Send(new SaveRepBudgetChainCommand(editing.Id, editing.Name, editing.RepUserId, editing.IsActive, budgetMonth, stores));
            if (result.IsError)
            {
                budgetError = result.FirstError.Description;
                return;
            }

            var name = editing.Name.Trim();
            var saved = result.Value.Chains.FirstOrDefault(chain => editing.Id is { } id ? chain.Id == id : string.Equals(chain.Name, name, StringComparison.OrdinalIgnoreCase));
            Show(result.Value, saved?.Id.ToString(Invariant));
            importSummary = null;
            budgetStatus = $"{name}'s stores and {budgetMonth.ToString("MMMM yyyy", Invariant)} budgets are saved.";
            report = null;
            await LoadReportAsync();
        }
        finally
        {
            saving = false;
        }
    }

    private static decimal? ReadMoney(string? text) =>
        decimal.TryParse(text?.Replace(",", string.Empty), NumberStyles.Number, Invariant, out var amount) && amount >= 0 ? Math.Round(amount, 2) : null;

    private static string Normalise(string? text) => Regex.Replace((text ?? string.Empty).ToLowerInvariant(), "[^a-z0-9]", string.Empty);

    // ── Emails ─────────────────────────────────────────────────────────────────────────────

    private RepBudgetEmailSchedule? schedule;
    private bool emailOn;
    private bool emailReps;
    private string recipientsText = string.Empty;
    private bool scheduleSaving;
    private bool sending;
    private string sendTo = string.Empty;
    private string? emailError;
    private string? emailStatus;

    private async Task LoadScheduleAsync()
    {
        var result = await Mediator.Send(new GetRepBudgetEmailScheduleQuery());
        if (result.IsError)
        {
            emailError = result.FirstError.Description;
            return;
        }

        Use(result.Value);
    }

    private void Use(RepBudgetEmailSchedule fresh)
    {
        schedule = fresh;
        emailOn = fresh.Enabled;
        emailReps = fresh.SendToReps;
        recipientsText = string.Join(Environment.NewLine, fresh.Recipients);
    }

    private List<string> Recipients =>
        recipientsText.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private bool ScheduleDirty =>
        schedule is not null
        && (emailOn != schedule.Enabled || emailReps != schedule.SendToReps || !Recipients.SequenceEqual(schedule.Recipients, StringComparer.OrdinalIgnoreCase));

    /// <summary>Each chain owner and the address their copy would go to.</summary>
    private List<(string Name, string? Email)> RepAddresses =>
        (setup?.Chains ?? [])
            .Where(chain => chain.IsActive && chain.RepUserId is not null)
            .Select(chain => chain.RepUserId!.Value)
            .Distinct()
            .Select(id => setup!.Reps.FirstOrDefault(rep => rep.UserId == id))
            .OfType<RepBudgetRepOption>()
            .Select(rep => (rep.Name, string.IsNullOrWhiteSpace(rep.Email) ? null : rep.Email))
            .ToList();

    private async Task SaveScheduleAsync()
    {
        scheduleSaving = true;
        emailError = null;
        emailStatus = null;
        try
        {
            var result = await Mediator.Send(new UpdateRepBudgetEmailScheduleCommand(emailOn, emailReps, Recipients));
            if (result.IsError)
            {
                emailError = result.FirstError.Description;
                return;
            }

            Use(result.Value);
            emailStatus = "The email settings are saved.";
        }
        finally
        {
            scheduleSaving = false;
        }
    }

    private async Task SendNowAsync()
    {
        sending = true;
        emailError = null;
        emailStatus = null;
        try
        {
            var only = sendTo.Trim();
            var result = await Mediator.Send(new SendRepBudgetEmailCommand(Yesterday, only.Length > 0 ? [only] : null));
            if (result.IsError)
            {
                emailError = result.FirstError.Description;
                return;
            }

            emailStatus = $"Sent to {string.Join(", ", result.Value.Sent)}"
                + (result.Value.Failed.Count > 0 ? $"; not delivered to {string.Join(", ", result.Value.Failed)}." : ".");
        }
        finally
        {
            sending = false;
        }
    }

    // ── Formatting ─────────────────────────────────────────────────────────────────────────

    private static string Money(decimal value) => "$" + value.ToString("N2", Invariant);

    private static string Signed(decimal value) => (value < 0 ? "−$" : "+$") + Math.Abs(value).ToString("N2", Invariant);

    private static string Pct(decimal? value) => value is { } percent ? percent.ToString("0.0", Invariant) + "%" : "—";

    private static string Stamp(DateTime? utc) =>
        utc is { } at ? $"on {TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(at, DateTimeKind.Utc), CatZone).ToString("d MMM yyyy, HH:mm", Invariant)}" : string.Empty;

    private static TimeZoneInfo FindCat()
    {
        foreach (var id in new[] { "Africa/Harare", "South Africa Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone("CAT", TimeSpan.FromHours(2), "CAT", "CAT");
    }
}
