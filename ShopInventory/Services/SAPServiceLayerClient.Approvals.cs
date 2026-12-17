using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.StaticFiles;
using ShopInventory.Common.Security;
using ShopInventory.Models;

namespace ShopInventory.Services;

/// <summary>
/// The SAP approval-procedure surface: the requests SAP's own approval procedure holds against A/R credit
/// memo drafts, the drafts themselves, their attachments, and the two writes — a decision and the add.
/// </summary>
/// <remarks>
/// A separate file rather than more of <c>SAPServiceLayerClient.cs</c> because nothing here shares a
/// code path with the document reads there: <c>Drafts</c> is a <c>Document</c>-shaped set, but the
/// approval entities are not, and the attachment stream is the client's only binary read. Every call
/// goes through one <see cref="SendSapRequestAsync"/>, which carries the session cookie, retries the
/// transient failures and re-authenticates once on a 401 — the same shape the older methods each spell
/// out by hand.
/// </remarks>
public partial class SAPServiceLayerClient
{
    // Drafts are Document rows, so this is CreditNoteSelect plus the three fields a held draft carries
    // that a posted credit note never needs. Kept separate from CreditNoteSelect on purpose: a field the
    // Drafts set rejects at runtime must not take the credit-note list down with it.
    private const string DraftSelect = "$select=DocEntry,DocNum,DocDate,DocDueDate,CreationDate,CardCode,CardName,NumAtCard,Comments,DocTotal,DocTotalFc,VatSum,DocCurrency,SalesPersonCode,DocumentStatus,Cancelled,AttachmentEntry,AuthorizationStatus,DocObjectCode";

    // What the already-credited check needs of a credit note: who it credits, by how much, against
    // what reference, when it was entered and by whom.
    private const string CreditNoteMatchSelect = "$select=DocEntry,DocNum,DocDate,CreationDate,UserSign,CardCode,NumAtCard,DocTotal,Cancelled,CancelStatus";

    /// <summary>The already-credited filter around its customer-and-total clauses: {0} is the day bound, {1} the clauses.</summary>
    private const string CreditNoteMatchFilterFrame = "CancelStatus eq 'csNo' and CreationDate ge '{0}' and ({1})";

    /// <summary>
    /// The longest already-credited filter sent, before percent-encoding. The Service Layer refuses a
    /// query string over 2,048 characters with error 207, "Query string exceeds the maximum length
    /// 2048", counted unencoded: measured on production on 2026-11-11, a page of 24 pairs (about 2,170
    /// characters) was refused and one of 22 (about 2,000) answered. The <c>$select</c>,
    /// <c>$orderby</c>, <c>$top</c> and <c>$skip</c> around the filter take under 200; the rest is margin.
    /// </summary>
    private const int CreditNoteMatchFilterBudget = 1700;
    private const string DraftDetailSelect = DraftSelect + ",DocumentLines";

    private const string ApprovalRequestSelect = "$select=Code,ApprovalTemplatesID,ObjectType,IsDraft,ObjectEntry,Status,Remarks,CurrentStage,OriginatorID,CreationDate,CreationTime,DraftEntry";
    private const string ApprovalRequestDetailSelect = ApprovalRequestSelect + ",ApprovalRequestLines";

    private const string ApprovalStageSelect = "$select=Code,Name,NoOfApproversRequired,ApprovalStageApprovers";
    private const string ApprovalTemplateSelect = "$select=Code,Name,IsActive";
    private const string SapUserSelect = "$select=InternalKey,UserCode,UserName";
    private const string AttachmentSelect = "$select=AbsoluteEntry,Attachments2_Lines";

    /// <summary>How many draft keys go into one <c>DocEntry eq … or …</c> filter.</summary>
    private const int DraftKeyChunkSize = 20;

    /// <summary>
    /// How many draft chunks are read at once. Well under <c>SAP:MaxConcurrentRequests</c> (6), which
    /// is the whole application's connection budget to the Service Layer, not this call's.
    /// </summary>
    private const int DraftChunkConcurrency = 3;

    private const int OriginatorGroupPageSize = 1000;

    private const string SaveDraftToDocumentOperation = "DraftsService_SaveDraftToDocument";

    /// <summary>
    /// What <c>ApprovalRequestDecision.Remarks</c> holds. Measured against KEFALOS_TEST_3 on
    /// 2026-09-02 — 200 is accepted and 201 is not, and SAP refuses the whole decision with
    /// <c>Value too long in property 'Remarks'</c> rather than truncating it.
    /// </summary>
    internal const int SapDecisionRemarksLength = 200;

    private static readonly FileExtensionContentTypeProvider AttachmentContentTypes = new();

    private static readonly HashSet<string> KnownApprovalRequestStatuses = new(StringComparer.Ordinal)
    {
        SapApprovalRequestStatuses.Pending,
        SapApprovalRequestStatuses.Approved,
        SapApprovalRequestStatuses.NotApproved,
        SapApprovalRequestStatuses.Generated,
        SapApprovalRequestStatuses.GeneratedByAuthorizer,
        SapApprovalRequestStatuses.Cancelled
    };

    private static readonly HashSet<string> KnownApprovalDecisions = new(StringComparer.Ordinal)
    {
        SapApprovalDecisions.Approved,
        SapApprovalDecisions.NotApproved
    };

    #region Reads

    /// <summary>One page of the credit memo approval requests SAP holds, newest first.</summary>
    /// <param name="sapStatuses">The SAP status literals to read; an unknown one is refused.</param>
    /// <param name="page">Which page, when reading by offset. Ignored when a cursor is given.</param>
    /// <param name="pageSize">How many rows the page holds.</param>
    /// <param name="beforeCode">
    /// The cursor: read the requests below this <c>Code</c>. Given, the page is keyed rather than
    /// offset — see the remarks. Null reads from the top, and <paramref name="page"/> then offsets.
    /// </param>
    /// <param name="stageCodes">
    /// Only the requests whose <c>CurrentStage</c> is one of these, in the rows and the count alike. Null
    /// reads every stage; an empty collection is refused before anything is sent.
    /// </param>
    /// <param name="filter">
    /// Raised dates and originator, in the rows and the count alike. Null or empty narrows nothing.
    /// </param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <remarks>
    /// The queue is ordered <c>Code desc</c> and it is live: a credit memo raised while somebody is
    /// paging gets the highest Code yet, lands at position 0, and pushes every row down one. Under
    /// <c>$skip</c> that means the next page re-shows a row they have already read, and one row
    /// falls through the gap unseen for each memo raised. Keying the page to the last Code of the
    /// previous one is stable against that: it names where to continue instead of counting from a
    /// top that has moved.
    /// </remarks>
    public async Task<(List<SAPApprovalRequest> Items, int TotalCount)> GetCreditNoteApprovalRequestsAsync(
        IReadOnlyCollection<string> sapStatuses,
        int page,
        int pageSize,
        int? beforeCode = null,
        IReadOnlyCollection<int>? stageCodes = null,
        CreditNoteApprovalRequestFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        var baseFilter = CreditNoteApprovalFilter(sapStatuses, stageCodes, filter);

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, DocumentListPageSize);
        var skip = (page - 1) * pageSize;

        // The count is of the whole queue, so it never carries the cursor — the page label says how
        // far through the queue this page is, not how much of it is below the cursor.
        var countUrl = $"ApprovalRequests/$count?$filter={Uri.EscapeDataString(baseFilter)}";

        // A cursor names where to continue, so there is nothing to skip past; without one the page
        // is still an offset, which is what a caller passing only `page` gets.
        var listFilter = beforeCode is int cursor
            ? $"{baseFilter} and Code lt {cursor}"
            : baseFilter;
        var pagingClause = beforeCode is null ? $"&$skip={skip}" : string.Empty;
        var listUrl =
            $"ApprovalRequests?$filter={Uri.EscapeDataString(listFilter)}&{ApprovalRequestSelect}"
            + $"&$orderby=Code desc&$top={pageSize}{pagingClause}";

        // The rows and the count are independent reads of the same filter, and each is a full SAP
        // round trip. Awaiting the count after the page doubled what the list costs for no reason —
        // counting 5,000-odd requests is not fast, and nothing in the page needs it first. The
        // session is established up front so the two do not both arrive at the login lock.
        await EnsureAuthenticatedAsync(cancellationToken);

        var pageTask = ReadSapJsonAsync<SAPResponse<SAPApprovalRequest>>(
            listUrl, $"list credit note approval requests (page {page})", cancellationToken, pageSize);
        var countTask = ReadSapCountAsync(countUrl, "count credit note approval requests", cancellationToken);

        // WhenAll first so a failure on either side is observed rather than left dangling.
        await Task.WhenAll(pageTask, countTask);

        return ((await pageTask)?.Value ?? [], await countTask);
    }

    /// <remarks>
    /// One <c>DraftEntry eq … or …</c> filter per batch, cut by length like the already-credited read:
    /// the Service Layer refuses a query string over 2,048 characters.
    /// </remarks>
    public async Task<List<SAPApprovalRequest>> GetCreditNoteApprovalRequestsForDraftsAsync(
        IReadOnlyCollection<string> sapStatuses,
        IReadOnlyCollection<int> draftEntries,
        IReadOnlyCollection<int>? stageCodes = null,
        CreditNoteApprovalRequestFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        var baseFilter = CreditNoteApprovalFilter(sapStatuses, stageCodes, filter);
        var clauses = draftEntries
            .Where(entry => entry > 0)
            .Distinct()
            .Order()
            .Select(entry => $"DraftEntry eq {entry}")
            .ToList();
        if (clauses.Count == 0)
        {
            return [];
        }

        await EnsureAuthenticatedAsync(cancellationToken);

        var found = new List<SAPApprovalRequest>();
        foreach (var batch in BatchByLength(clauses, clause => clause.Length, CreditNoteMatchFilterBudget - baseFilter.Length - 7))
        {
            found.AddRange(await ReadDocumentPagesAsync<SAPApprovalRequest>(
                "ApprovalRequests",
                $"{baseFilter} and ({string.Join(" or ", batch)})",
                ApprovalRequestSelect,
                $"read the approval requests of {batch.Count} credit note draft(s)",
                cancellationToken,
                NoDocumentListCeiling,
                orderByClause: "Code desc"));
        }

        return found;
    }

    public Task<List<SAPCreditNote>> GetOpenHeldCreditNoteDraftsAsync(CancellationToken cancellationToken = default) =>
        ReadDocumentPagesAsync<SAPCreditNote>(
            "Drafts",
            $"DocObjectCode eq '{SapDocObjectCodes.CreditNotes}' and DocumentStatus eq '{SapDocumentStatuses.Open}'"
            + $" and (AuthorizationStatus eq '{SapDocumentAuthorizationStatuses.Pending}'"
            + $" or AuthorizationStatus eq '{SapDocumentAuthorizationStatuses.Approved}')",
            DraftSelect,
            "read the credit note drafts SAP still holds for approval",
            cancellationToken,
            DocumentListMaxResults);

    public async Task<int> CountCreditNoteApprovalRequestsAsync(
        IReadOnlyCollection<string> sapStatuses,
        IReadOnlyCollection<int>? stageCodes = null,
        CreditNoteApprovalRequestFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        var odataFilter = CreditNoteApprovalFilter(sapStatuses, stageCodes, filter);
        await EnsureAuthenticatedAsync(cancellationToken);
        return await ReadSapCountAsync(
            $"ApprovalRequests/$count?$filter={Uri.EscapeDataString(odataFilter)}",
            "count credit note approval requests",
            cancellationToken);
    }

    /// <remarks>
    /// One grouped read rather than a walk of the rows: <c>$apply=groupby</c> is answered by SAP in a
    /// single round trip however many thousand requests the statuses cover (0.1–0.7s measured against
    /// KEFALOS_TEST_3 on 2026-11-09, for eleven originators over every status).
    /// </remarks>
    public async Task<List<int>> GetCreditNoteApprovalOriginatorIdsAsync(
        IReadOnlyCollection<string> sapStatuses,
        IReadOnlyCollection<int>? stageCodes = null,
        CancellationToken cancellationToken = default)
    {
        var odataFilter = CreditNoteApprovalFilter(sapStatuses, stageCodes, narrowing: null);
        var apply = $"filter({odataFilter})/groupby((OriginatorID))";
        var response = await ReadSapJsonAsync<SAPResponse<SAPApprovalRequest>>(
            $"ApprovalRequests?$apply={Uri.EscapeDataString(apply)}",
            "list the originators of credit note approval requests",
            cancellationToken,
            // A grouped answer is paged like any other, at 20 unless asked; one row per person, so a
            // thousand is every originator the company will ever have.
            pageSize: OriginatorGroupPageSize);

        return (response?.Value ?? [])
            .Select(row => row.OriginatorID)
            .OfType<int>()
            .Distinct()
            .Order()
            .ToList();
    }

    /// <summary>
    /// The OData filter for the credit memo approval requests in these statuses and stages — shared
    /// by the list and the count, so the two always describe the same queue.
    /// </summary>
    private static string CreditNoteApprovalFilter(
        IReadOnlyCollection<string> sapStatuses,
        IReadOnlyCollection<int>? stageCodes,
        CreditNoteApprovalRequestFilter? narrowing)
    {
        // The statuses go into the filter as literals, so they are whitelisted rather than escaped.
        var unknown = sapStatuses.Where(status => !KnownApprovalRequestStatuses.Contains(status)).ToList();
        if (unknown.Count > 0)
        {
            throw new ArgumentException(
                $"Unknown SAP approval request status(es): {string.Join(", ", unknown)}", nameof(sapStatuses));
        }

        var statuses = sapStatuses.Distinct(StringComparer.Ordinal).ToList();
        if (statuses.Count == 0)
        {
            throw new ArgumentException("At least one SAP approval request status is required.", nameof(sapStatuses));
        }

        var stages = stageCodes?.Distinct().Order().ToList();
        if (stages is { Count: 0 })
        {
            throw new ArgumentException("A stage filter must name at least one stage; pass null to read every stage.", nameof(stageCodes));
        }

        var statusFilter = string.Join(" or ", statuses.Select(status => $"Status eq '{status}'"));
        var filter = $"ObjectType eq '{SapObjectTypes.CreditNote}' and ({statusFilter})";

        // Part of the base filter, so the count is of the scoped queue too: a count of the whole queue
        // over a scoped page would promise pages that never come.
        if (stages is not null)
        {
            filter += $" and ({string.Join(" or ", stages.Select(code => $"CurrentStage eq {code}"))})";
        }

        // Dates go in as day literals, which SAP compares against CreationDate's midnight, so a
        // one-day range (from = to) is that day. The originator is an int, so nothing here is text
        // from the caller.
        if (narrowing?.RaisedFrom is DateTime raisedFrom)
        {
            filter += $" and CreationDate ge '{raisedFrom:yyyy-MM-dd}'";
        }

        if (narrowing?.RaisedTo is DateTime raisedTo)
        {
            filter += $" and CreationDate le '{raisedTo:yyyy-MM-dd}'";
        }

        if (narrowing?.OriginatorId is int originatorId)
        {
            filter += $" and OriginatorID eq {originatorId}";
        }

        return filter;
    }

    public Task<SAPApprovalRequest?> GetApprovalRequestAsync(int code, CancellationToken cancellationToken = default)
        => ReadSapJsonAsync<SAPApprovalRequest>(
            $"ApprovalRequests({code})?{ApprovalRequestDetailSelect}", $"read approval request {code}", cancellationToken);

    public async Task<List<SAPCreditNote>> GetCreditNoteDraftsAsync(
        IReadOnlyCollection<int> docEntries,
        CancellationToken cancellationToken = default)
    {
        var keys = docEntries.Where(key => key > 0).Distinct().OrderByDescending(key => key).ToList();
        if (keys.Count == 0)
        {
            return [];
        }

        await EnsureAuthenticatedAsync(cancellationToken);

        // One chunk per SAP round trip, and the chunks do not depend on one another: a 25-row page
        // is two reads, and waiting for the first before starting the second is latency the caller
        // pays twice over. Bounded because the client holds SAP:MaxConcurrentRequests connections
        // process-wide, and one list must not take every slot from the rest of the app.
        var chunks = keys.Chunk(DraftKeyChunkSize).ToList();
        var perChunk = new List<SAPCreditNote>[chunks.Count];

        await Parallel.ForEachAsync(
            Enumerable.Range(0, chunks.Count),
            new ParallelOptions { MaxDegreeOfParallelism = DraftChunkConcurrency, CancellationToken = cancellationToken },
            async (index, token) =>
            {
                var chunk = chunks[index];
                var keyFilter = string.Join(" or ", chunk.Select(key => $"DocEntry eq {key}"));
                perChunk[index] = await ReadDocumentPagesAsync<SAPCreditNote>(
                    "Drafts",
                    $"DocObjectCode eq '{SapDocObjectCodes.CreditNotes}' and ({keyFilter})",
                    DraftSelect,
                    $"read {chunk.Length} credit note draft(s)",
                    token,
                    NoDocumentListCeiling);
            });

        // Rebuilt in chunk order so the result does not depend on which read finished first.
        var drafts = new List<SAPCreditNote>(keys.Count);
        foreach (var chunk in perChunk)
        {
            drafts.AddRange(chunk);
        }

        return drafts;
    }

    public Task<SAPCreditNote?> GetCreditNoteDraftAsync(int docEntry, CancellationToken cancellationToken = default)
        => ReadSapJsonAsync<SAPCreditNote>($"Drafts({docEntry})?{DraftDetailSelect}", $"read draft {docEntry}", cancellationToken);

    public async Task<int?> GetNewestCreditNoteDocEntryAsync(CancellationToken cancellationToken = default)
    {
        var page = await ReadSapJsonAsync<SAPResponse<SAPCreditNote>>(
            "CreditNotes?$select=DocEntry&$orderby=DocEntry desc&$top=1",
            "read the newest credit note",
            cancellationToken,
            pageSize: 1);

        return page?.Value?.FirstOrDefault()?.DocEntry;
    }

    public async Task<SAPCreditNote?> GetNewestCreditNoteForCustomerAsync(
        string cardCode,
        int afterDocEntry,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(cardCode))
        {
            return null;
        }

        // The whole document, lines included, so the caller needs no second read to project, restock
        // and fiscalise the credit note it has just found.
        var filter = Uri.EscapeDataString(
            $"CardCode eq '{EscapeODataStringLiteral(cardCode.Trim())}' and DocEntry gt {Math.Max(afterDocEntry, 0)}");
        var page = await ReadSapJsonAsync<SAPResponse<SAPCreditNote>>(
            $"CreditNotes?$filter={filter}&{CreditNoteSelect}&$orderby=DocEntry desc&$top=1",
            $"read the newest credit note for {cardCode}",
            cancellationToken,
            pageSize: 1);

        return page?.Value?.FirstOrDefault();
    }

    /// <remarks>
    /// <para>
    /// One <c>… or …</c> filter per batch of customer-and-total pairs, a few batches at a time. A single
    /// draft — the detail, an approval, an add — is one batch; the index over every held draft is several.
    /// </para>
    /// <para>
    /// Batches are cut by length, not by count, because the Service Layer refuses a query string over
    /// 2,048 characters outright. The day bound is one per batch — the earliest any of its pairs asked
    /// for — rather than one per pair, which nearly halves each clause; a pair whose own day is later
    /// gets back a few older credit notes of the same customer and total, and the caller drops them.
    /// </para>
    /// </remarks>
    public async Task<List<SAPCreditNote>> GetCreditNotesByCustomerTotalsAsync(
        IReadOnlyCollection<SapCreditNoteTotalKey> keys,
        CancellationToken cancellationToken = default)
    {
        // One clause per customer and total, from the earliest day any draft asked for.
        var pairs = keys
            .Where(key => !string.IsNullOrWhiteSpace(key.CardCode) && key.DocTotal > 0)
            .GroupBy(key => (CardCode: key.CardCode.Trim(), key.DocTotal))
            .Select(group => (
                Clause: $"(CardCode eq '{EscapeODataStringLiteral(group.Key.CardCode)}'"
                        + $" and DocTotal eq {group.Key.DocTotal.ToString("0.############", CultureInfo.InvariantCulture)})",
                From: group.Min(key => key.EnteredOnOrAfter.Date)))
            .OrderBy(pair => pair.Clause, StringComparer.Ordinal)
            .ToList();
        if (pairs.Count == 0)
        {
            return [];
        }

        await EnsureAuthenticatedAsync(cancellationToken);

        var frameLength = string.Format(CultureInfo.InvariantCulture, CreditNoteMatchFilterFrame, "0000-00-00", string.Empty).Length;
        var batches = BatchByLength(pairs, pair => pair.Clause.Length, CreditNoteMatchFilterBudget - frameLength);
        var perBatch = new List<SAPCreditNote>[batches.Count];

        // A page is one batch; the index over every held draft is about eight, and read one after another
        // they were most of its five seconds. They do not depend on one another, so they run as the
        // draft chunks do: a few at a time, inside the application's connection budget.
        await Parallel.ForEachAsync(
            Enumerable.Range(0, batches.Count),
            new ParallelOptions { MaxDegreeOfParallelism = DraftChunkConcurrency, CancellationToken = cancellationToken },
            async (index, token) =>
            {
                var batch = batches[index];
                var from = batch.Min(pair => pair.From).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var clauses = string.Join(" or ", batch.Select(pair => pair.Clause));

                perBatch[index] = await ReadDocumentPagesAsync<SAPCreditNote>(
                    "CreditNotes",
                    string.Format(CultureInfo.InvariantCulture, CreditNoteMatchFilterFrame, from, clauses),
                    CreditNoteMatchSelect,
                    $"read credit notes matching {batch.Count} held draft(s)",
                    token,
                    NoDocumentListCeiling);
            });

        return perBatch.SelectMany(found => found).ToList();
    }

    /// <summary>
    /// Cuts <paramref name="items"/> into runs whose lengths, joined by <c>" or "</c>, stay within
    /// <paramref name="budget"/>. An item longer than the budget on its own still goes, alone.
    /// </summary>
    internal static List<List<T>> BatchByLength<T>(IEnumerable<T> items, Func<T, int> length, int budget)
    {
        const int separator = 4; // " or "
        var batches = new List<List<T>>();
        var current = new List<T>();
        var used = 0;

        foreach (var item in items)
        {
            var cost = length(item) + (current.Count == 0 ? 0 : separator);
            if (current.Count > 0 && used + cost > budget)
            {
                batches.Add(current);
                current = [];
                used = 0;
                cost = length(item);
            }

            current.Add(item);
            used += cost;
        }

        if (current.Count > 0)
        {
            batches.Add(current);
        }

        return batches;
    }

    public Task<SAPAttachment?> GetAttachmentAsync(int absoluteEntry, CancellationToken cancellationToken = default)
        => ReadSapJsonAsync<SAPAttachment>(
            $"Attachments2({absoluteEntry})?{AttachmentSelect}", $"read attachment {absoluteEntry}", cancellationToken);

    public Task<SAPUser?> GetSapUserAsync(int internalKey, CancellationToken cancellationToken = default)
        => ReadSapJsonAsync<SAPUser>($"Users({internalKey})?{SapUserSelect}", $"read SAP user {internalKey}", cancellationToken);

    public async Task<List<SAPUser>> GetSapUsersAsync(
        IEnumerable<int> internalKeys,
        CancellationToken cancellationToken = default)
    {
        var distinct = internalKeys.Distinct().ToList();
        if (distinct.Count == 0)
        {
            return [];
        }

        var filter = string.Join(" or ", distinct.Select(key => $"InternalKey eq {key}"));
        var page = await ReadSapJsonAsync<SAPResponse<SAPUser>>(
            $"Users?$filter={Uri.EscapeDataString(filter)}&{SapUserSelect}",
            $"read SAP users {string.Join(", ", distinct)}",
            cancellationToken,
            pageSize: distinct.Count);

        return page?.Value ?? [];
    }

    public async Task<SAPUser?> GetSapUserByCodeAsync(string userCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userCode))
        {
            return null;
        }

        var filter = Uri.EscapeDataString($"UserCode eq '{EscapeODataStringLiteral(userCode.Trim())}'");
        var page = await ReadSapJsonAsync<SAPResponse<SAPUser>>(
            $"Users?$filter={filter}&{SapUserSelect}&$top=1", $"look up SAP user '{userCode}'", cancellationToken, pageSize: 1);

        return page?.Value?.FirstOrDefault();
    }

    public Task<SAPApprovalTemplate?> GetApprovalTemplateAsync(int code, CancellationToken cancellationToken = default)
        => ReadSapJsonAsync<SAPApprovalTemplate>(
            $"ApprovalTemplates({code})?{ApprovalTemplateSelect}", $"read approval template {code}", cancellationToken);

    public Task<SAPApprovalStage?> GetApprovalStageAsync(int code, CancellationToken cancellationToken = default)
        => ReadSapJsonAsync<SAPApprovalStage>(
            $"ApprovalStages({code})?{ApprovalStageSelect}", $"read approval stage {code}", cancellationToken);

    public async Task<List<SAPApprovalStage>> GetApprovalStagesByNameAsync(
        IReadOnlyCollection<string> names,
        CancellationToken cancellationToken = default)
    {
        var distinct = names
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinct.Count == 0)
        {
            return [];
        }

        var filter = string.Join(" or ", distinct.Select(name => $"Name eq '{EscapeODataStringLiteral(name)}'"));
        var page = await ReadSapJsonAsync<SAPResponse<SAPApprovalStage>>(
            $"ApprovalStages?$filter={Uri.EscapeDataString(filter)}&{ApprovalStageSelect}",
            $"look up approval stages named {string.Join(", ", distinct)}",
            cancellationToken,
            pageSize: 20);

        return page?.Value ?? [];
    }

    #endregion

    #region Writes

    public async Task SubmitApprovalDecisionAsync(
        int code,
        string? approverUserName,
        string? approverPassword,
        string sapDecision,
        string? remarks,
        CancellationToken cancellationToken = default)
    {
        if (!KnownApprovalDecisions.Contains(sapDecision))
        {
            throw new ArgumentException($"'{sapDecision}' is not a SAP approval decision.", nameof(sapDecision));
        }

        if (remarks is { Length: > SapDecisionRemarksLength })
        {
            throw new ArgumentException(
                $"SAP holds at most {SapDecisionRemarksLength} characters of decision remarks; the caller must truncate.",
                nameof(remarks));
        }

        var decision = new JsonObject
        {
            ["Status"] = sapDecision
        };

        // Naming nobody records the decision as the session user, which is what the default
        // configuration wants and what keeps a password off the wire entirely.
        if (!string.IsNullOrWhiteSpace(approverUserName))
        {
            decision["ApproverUserName"] = approverUserName;

            if (approverPassword is not null)
            {
                decision["ApproverPassword"] = approverPassword;
            }
        }

        if (!string.IsNullOrWhiteSpace(remarks))
        {
            decision["Remarks"] = remarks;
        }

        var payload = new JsonObject
        {
            ["ApprovalRequestDecisions"] = new JsonArray(decision)
        };
        var json = payload.ToJsonString();

        // The payload is never logged: it may carry the approver's password.
        var approverLabel = string.IsNullOrWhiteSpace(approverUserName) ? _settings.Username : approverUserName;
        var operation = $"record {sapDecision} on approval request {code} as {approverLabel}";
        _logger.LogInformation("Recording {Decision} on SAP approval request {Code} as {Approver}", sapDecision, code, approverLabel);

        using var response = await SendSapRequestAsync(
            () => CreateSapJsonRequest(HttpMethod.Patch, $"ApprovalRequests({code})", json),
            HttpCompletionOption.ResponseContentRead,
            operation,
            cancellationToken);

        await EnsureSapSuccessAsync(response, operation, cancellationToken);
    }

    public async Task<int?> SaveDraftToDocumentAsync(int draftDocEntry, CancellationToken cancellationToken = default)
    {
        var json = new JsonObject
        {
            ["Document"] = new JsonObject { ["DocEntry"] = draftDocEntry }
        }.ToJsonString();

        var operation = $"save draft {draftDocEntry} to document";
        _logger.LogInformation("Saving SAP draft {DraftEntry} to its document", draftDocEntry);

        using var response = await SendSapRequestAsync(
            () => CreateSapJsonRequest(HttpMethod.Post, SaveDraftToDocumentOperation, json),
            HttpCompletionOption.ResponseContentRead,
            operation,
            cancellationToken);

        await EnsureSapSuccessAsync(response, operation, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return ReadDocEntry(body);
    }

    // No $select: only a by-key read without one returns the lines' BatchNumbers.
    public Task<SAPDraftAllocations?> GetDraftAllocationsAsync(int draftDocEntry, CancellationToken cancellationToken = default)
        => ReadSapJsonAsync<SAPDraftAllocations>($"Drafts({draftDocEntry})", $"read draft {draftDocEntry} allocations", cancellationToken);

    public async Task UpdateDraftLineQuantitiesAsync(
        int draftDocEntry,
        IReadOnlyList<SapDraftLineQuantityChange> changes,
        CancellationToken cancellationToken = default)
    {
        if (changes.Count == 0)
        {
            return;
        }

        var lines = new JsonArray();
        foreach (var change in changes)
        {
            var line = new JsonObject
            {
                ["LineNum"] = change.LineNum,
                ["Quantity"] = change.Quantity
            };

            if (change.BatchDeltas.Count > 0)
            {
                var batches = new JsonArray();
                foreach (var batch in change.BatchDeltas)
                {
                    batches.Add(new JsonObject
                    {
                        ["BatchNumber"] = batch.BatchNumber,
                        ["Quantity"] = batch.Delta
                    });
                }

                line["BatchNumbers"] = batches;
            }

            lines.Add(line);
        }

        var json = new JsonObject { ["DocumentLines"] = lines }.ToJsonString();
        var operation = $"change {changes.Count} line quantit{(changes.Count == 1 ? "y" : "ies")} on draft {draftDocEntry}";
        _logger.LogInformation("Changing {Count} line quantities on SAP draft {DraftEntry}", changes.Count, draftDocEntry);

        using var response = await SendSapRequestAsync(
            () => CreateSapJsonRequest(HttpMethod.Patch, $"Drafts({draftDocEntry})", json),
            HttpCompletionOption.ResponseContentRead,
            operation,
            cancellationToken,
            // One attempt: batch quantities are sent as differences, so a retry after a lost reply
            // would move them twice.
            maxAttempts: 1);

        await EnsureSapSuccessAsync(response, operation, cancellationToken);
    }

    /// <summary>The <c>DocEntry</c> of a document body, or null when the answer is not one.</summary>
    private static int? ReadDocEntry(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("DocEntry", out var docEntry)
                && docEntry.ValueKind == JsonValueKind.Number
                && docEntry.TryGetInt32(out var value)
                && value > 0)
            {
                return value;
            }
        }
        catch (JsonException)
        {
            // Not JSON; SAP said nothing about the document it made.
        }

        return null;
    }

    #endregion

    #region Attachment bytes

    public async Task<SapAttachmentDownload?> DownloadAttachmentAsync(
        int absoluteEntry,
        string fileNameWithExtension,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileNameWithExtension))
        {
            throw new ArgumentException("A file name is required.", nameof(fileNameWithExtension));
        }

        // The file name is an OData string literal inside the query: quotes doubled, then URL-encoded.
        var literal = Uri.EscapeDataString(EscapeODataStringLiteral(fileNameWithExtension));
        var url = $"Attachments2({absoluteEntry})/$value?filename='{literal}'";
        var operation = $"download attachment {absoluteEntry} '{fileNameWithExtension}'";

        var response = await SendSapRequestAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
                return request;
            },
            HttpCompletionOption.ResponseHeadersRead,
            operation,
            cancellationToken);

        // Deliberately no 404-to-null shortcut here, unlike the metadata reads. SAP answers the
        // stream with 404 and a real message when its own attachments folder is not mounted
        // ("Fail to get the LINUX mount point for AttachmentsFolderPath"), and reporting that as
        // "there is no such file" sends somebody hunting for a document that exists. The caller
        // has already established that the line is there; whatever SAP says now is the reason.
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                await EnsureSapSuccessAsync(response, operation, cancellationToken);
            }
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (string.IsNullOrWhiteSpace(contentType)
            || string.Equals(contentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            contentType = ResolveAttachmentContentType(fileNameWithExtension);
        }

        return new SapAttachmentDownload(new ResponseOwningStream(stream, response), contentType, fileNameWithExtension);
    }

    public async Task<SapAttachmentDownload?> ReadAttachmentFromShareAsync(
        SAPAttachmentLine line,
        CancellationToken cancellationToken = default)
    {
        var attachmentsPath = _settings.AttachmentsPath?.Trim();
        if (string.IsNullOrWhiteSpace(attachmentsPath))
        {
            throw new InvalidOperationException("SAP:AttachmentsPath is not configured, so attachments cannot be read from the share.");
        }

        var fileName = line.FullFileName;
        if (!IsPlainFileName(fileName))
        {
            throw new ArgumentException($"'{fileName}' is not a plain file name.", nameof(line));
        }

        // SAP copies every attached file into the attachments folder; SourcePath is where the person
        // picked it from, which may be their own desktop, so the folder is always the configured one.
        var fullPath = Path.Combine(attachmentsPath, fileName);

        // Read the whole file while the share connection is held: a temporary connection may not
        // outlive its using block, and a half-read stream across a dropped mapping is worse than a
        // few megabytes in memory.
        using var share = ConnectToSapShareIfNeeded(attachmentsPath);

        // An unreachable share and an absent file both answer false from File.Exists, and the two
        // are acted on by different people: one is a server or credentials problem, the other means
        // SAP has a line for a file its own folder no longer holds. Name the folder first.
        if (!Directory.Exists(attachmentsPath))
        {
            throw new IOException(
                $"The SAP attachments folder '{attachmentsPath}' could not be reached from this server.");
        }

        if (!File.Exists(fullPath))
        {
            return null;
        }

        var buffer = new MemoryStream();
        await using (var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
        {
            await file.CopyToAsync(buffer, cancellationToken);
        }

        buffer.Position = 0;
        return new SapAttachmentDownload(buffer, ResolveAttachmentContentType(fileName), fileName);
    }

    /// <summary>
    /// Whether a name SAP handed back is a bare file name, safe to combine with the attachments folder.
    /// </summary>
    /// <remarks>
    /// Both separators are rejected on every platform rather than deferring to
    /// <see cref="Path.GetFileName(string)"/> alone, which only understands the separators of the
    /// platform it is running on: on Linux a backslash is an ordinary character, so
    /// <c>..\..\secrets.txt</c> came back unchanged and passed a guard that catches it on Windows.
    /// A value that reaches here comes from SAP, so it is not this application's to trust either way.
    /// </remarks>
    private static bool IsPlainFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        if (fileName.Contains('/', StringComparison.Ordinal)
            || fileName.Contains('\\', StringComparison.Ordinal)
            || fileName.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        if (fileName is "." or ".." || Path.IsPathRooted(fileName))
        {
            return false;
        }

        // The platform's own opinion, as a backstop for anything the checks above do not name.
        return fileName == Path.GetFileName(fileName);
    }

    private static string ResolveAttachmentContentType(string fileName)
        => AttachmentContentTypes.TryGetContentType(fileName, out var contentType)
            ? contentType
            : "application/octet-stream";

    /// <summary>
    /// A read-only stream that disposes the SAP response it came from, so a controller's
    /// <c>File(stream, …)</c> — which disposes only the stream — releases the connection too.
    /// </summary>
    private sealed class ResponseOwningStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
            => inner.CopyToAsync(destination, bufferSize, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            response.Dispose();
            await base.DisposeAsync();
        }
    }

    #endregion

    #region Request plumbing

    /// <summary>
    /// Sends one request with the session cookie, retrying transient failures and re-authenticating
    /// once on a 401. <paramref name="requestFactory"/> is invoked per attempt, so it must read
    /// <c>_sessionId</c> when called rather than capture it.
    /// </summary>
    private async Task<HttpResponseMessage> SendSapRequestAsync(
        Func<HttpRequestMessage> requestFactory,
        HttpCompletionOption completionOption,
        string operation,
        CancellationToken cancellationToken,
        int maxAttempts = 3)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient, requestFactory, completionOption, operation, cancellationToken, maxAttempts);

        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        // A 401 was refused before SAP did anything, so sending again is safe even for a write that is not.
        response.Dispose();
        await HandleAuthFailureAsync(currentSession, cancellationToken);

        return await SendSapRequestWithTransientRetryAsync(
            _httpClient, requestFactory, completionOption, $"{operation} after SAP re-authentication", cancellationToken, maxAttempts);
    }

    /// <summary>A JSON GET; null on a 404, a <see cref="SapRequestRejectedException"/> on any other failure.</summary>
    private async Task<T?> ReadSapJsonAsync<T>(
        string url,
        string operation,
        CancellationToken cancellationToken,
        int? pageSize = null)
    {
        using var response = await SendSapRequestAsync(
            () =>
            {
                var request = CreateSapJsonRequest(HttpMethod.Get, url);
                if (pageSize is not null)
                {
                    request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                }

                return request;
            },
            HttpCompletionOption.ResponseContentRead,
            operation,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        await EnsureSapSuccessAsync(response, operation, cancellationToken);

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<T>(content);
    }

    private async Task<int> ReadSapCountAsync(string url, string operation, CancellationToken cancellationToken)
    {
        using var response = await SendSapRequestAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return request;
            },
            HttpCompletionOption.ResponseContentRead,
            operation,
            cancellationToken);

        await EnsureSapSuccessAsync(response, operation, cancellationToken);

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return int.TryParse(content.Trim(), out var count) ? count : 0;
    }

    /// <summary>
    /// Turns a non-success answer into <see cref="SapRequestRejectedException"/> carrying SAP's own
    /// message, or <see cref="SapBackendUnreachableException"/> when that message is SAP saying it
    /// could not reach its database. The body is logged sanitised; it never contains a password,
    /// but it does contain whatever SAP chose to echo.
    /// </summary>
    private async Task EnsureSapSuccessAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var sapError = ExtractSAPErrorMessage(body);
        ThrowIfSapBackendUnreachable(operation, response.StatusCode, sapError);

        var message = sapError ?? (string.IsNullOrWhiteSpace(body) ? response.StatusCode.ToString() : body);

        _logger.LogError(
            "Failed to {Operation}: {StatusCode} - {Error}",
            operation,
            response.StatusCode,
            SensitiveDataSanitizer.SanitizeForLog(message));

        throw new SapRequestRejectedException(operation, response.StatusCode, message);
    }

    #endregion
}
