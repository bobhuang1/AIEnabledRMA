using System.Security.Claims;
using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Knowledge;
using AIEnabledRma.Rag.Store;
using AIEnabledRma.Web.Operator;
using AIEnabledRma.Web.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Web.Controllers;

/// <summary>
/// The back office (P10): the human-review queue, receive / inspect / capture or void for returns,
/// the knowledge-base review queue and the quarantined CRM cases. Operators only; every action is
/// written to <c>operator_actions</c> by <see cref="OperatorService"/>.
/// </summary>
[Authorize(Policy = OperatorAuthOptions.Policy)]
public sealed class OperatorController(
    OperatorService operatorService,
    IOperationsRepository operations,
    IRmaRepository requests,
    ICustomerRepository customers,
    KnowledgeIndexHolder knowledge,
    IOptions<KnowledgeBaseOptions> knowledgeOptions,
    IOptions<OperatorAuthOptions> authOptions,
    IClock clock,
    IServiceProvider services) : Controller
{
    /// <summary>How many review items one bulk resolve may act on; the queue itself is bounded at a hundred.</summary>
    private const int MaxBulkResolve = 100;

    private static readonly RmaRequestStatus[] Waiting =
    [
        RmaRequestStatus.AwaitingShipment,
        RmaRequestStatus.Received,
        RmaRequestStatus.InRepair,
    ];

    [HttpGet]
    public async Task<IActionResult> Index(
        CancellationToken cancellationToken,
        string? q = null,
        string? owner = null,
        string? review = null)
    {
        var now = clock.UtcNow;

        var caseReport = services.GetService<PgVectorKnowledgeStore>() is { } store
            ? await TryReadCaseReportAsync(store, cancellationToken)
            : null;

        var reviewItems = await operations.OpenReviewItemsAsync(100, cancellationToken);

        // The payment facts a mismatch is judged on, read from the return the item points at rather
        // than copied onto the item: a copy can drift from the return it describes, and the queue is
        // bounded at a hundred, so the lookups are too.
        var returns = new Dictionary<Guid, RmaRequest>();

        foreach (var id in reviewItems
                     .Where(item => item.RmaRequestId is not null)
                     .Select(item => item.RmaRequestId!.Value)
                     .Distinct())
        {
            if (await requests.GetByIdAsync(id, cancellationToken) is { } named)
            {
                returns[id] = named;
            }
        }

        // Customer emails are loaded only when a search needs them: an unsearched dashboard has no
        // reason to read a customer row for every item in the queue.
        var searchQuery = OperatorQueueSearch.Normalise(q);
        var customerEmails = new Dictionary<Guid, string>();

        if (searchQuery is not null)
        {
            foreach (var customerId in returns.Values
                         .Where(request => request.CustomerId is not null)
                         .Select(request => request.CustomerId!.Value)
                         .Distinct())
            {
                if (await customers.GetByIdAsync(customerId, cancellationToken) is { } customer)
                {
                    customerEmails[customerId] = customer.Email;
                }
            }
        }

        var lastSweep = await operations.LastSweepAsync(SweepSources.PaymentReconciliation, cancellationToken);
        var paymentDifferences = reviewItems
            .Where(item => item.Source == ReviewSources.PaymentMismatch)
            .Select(item =>
            {
                var named = item.RmaRequestId is { } id ? returns.GetValueOrDefault(id) : null;
                var age = PaymentDifferenceAge.Age(item.CreatedAtUtc, now);

                return new PaymentDifferenceRow(item, named?.RmaNumber, age);
            })
            .OrderByDescending(row => row.Age)
            .ThenBy(row => row.Item.Id)
            .ToList();

        var queueRows = reviewItems
            .Select(item =>
            {
                var named = item.RmaRequestId is { } id ? returns.GetValueOrDefault(id) : null;
                var email = named?.CustomerId is { } customerId
                    ? customerEmails.GetValueOrDefault(customerId)
                    : null;

                return new OperatorReviewRow(item, named?.RmaNumber, named?.PaymentTransactionId, email);
            })
            .ToList();

        var hiddenBySearch = 0;

        if (searchQuery is not null)
        {
            var before = queueRows.Count;
            queueRows = queueRows
                .Where(row => OperatorQueueSearch.Matches(row.RmaNumber, row.CustomerEmail, searchQuery))
                .ToList();
            hiddenBySearch = before - queueRows.Count;
        }

        var reviewIntervalDays = knowledgeOptions.Value.ReviewIntervalDays;
        var articles = knowledge.Current.Articles;
        var selectedOwner = KnowledgeReviewFilter.NormaliseOwner(owner);
        var selectedReview = KnowledgeReviewFilter.NormaliseReview(review);
        var ownerCounts = KnowledgeReviewFilter.OwnerCounts(articles, now, reviewIntervalDays);
        var matchingArticles = KnowledgeReviewFilter.Apply(articles, selectedOwner, selectedReview, now, reviewIntervalDays);
        var reviewArticles = matchingArticles
            .Select(article => new ReviewArticleRow(
                article.Id,
                article.Title,
                article.Owner,
                KnowledgeReview.NextReviewOn(article, reviewIntervalDays),
                article.ReviewedAt,
                KnowledgeReview.IsDue(article, now, reviewIntervalDays)))
            .ToList();

        var evalDirectory = services.GetService<IConfiguration>()?["Operator:EvalDirectory"]
            ?? OperatorEvaluationReport.DefaultDirectory;

        return View(new OperatorDashboard
        {
            // Read on every view and printed above the queue: a clean queue is what a healthy
            // sweep and a stopped timer both leave behind, and this is the row that tells them apart.
            Reconciliation = SweepStatus.For(
                SweepSources.PaymentReconciliation, lastSweep, now, SweepStatus.NightlyStaleAfter),
            PaymentDifferences = paymentDifferences,
            SearchQuery = searchQuery,
            ReviewItems = queueRows,
            QueueHiddenBySearch = hiddenBySearch,
            Requests = await operations.RequestsInStatusAsync(Waiting, 100, cancellationToken),
            UnreviewedArticles = articles
                .Where(a => a.Owner is null || a.ReviewedBy is null || a.ReviewedAt is null || a.NextReviewAt is null)
                .Select(a => (a.Id, a.Title, a.ContentHash))
                .ToList(),
            ReviewArticles = reviewArticles,
            ReviewFilter = new OperatorReviewFilter(
                selectedOwner,
                selectedReview,
                ownerCounts,
                articles.Count,
                reviewArticles.Count),
            ReviewIntervalDays = reviewIntervalDays,
            KnowledgeLoadErrors = knowledge.Current.LoadErrors,
            KnowledgeGaps = await TryReadKnowledgeGapsAsync(cancellationToken),
            CaseReportJson = caseReport,
            Evaluation = OperatorEvaluationReport.Read(evalDirectory),
            RecentActions = await operations.RecentActionsAsync(25, cancellationToken),
            FailedNotifications = await operations.FailedNotificationsAsync(100, cancellationToken),
            Message = TempData["OperatorMessage"] as string,
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Receive(Guid id, CancellationToken cancellationToken) =>
        Done(await operatorService.MarkReceivedAsync(id, Me, cancellationToken));

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Capture(Guid id, string? inspectionNote, string? approver, CancellationToken cancellationToken) =>
        Done(await operatorService.CaptureAsync(id, Me, inspectionNote ?? string.Empty, approver, cancellationToken));

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Void(Guid id, string? reason, CancellationToken cancellationToken) =>
        Done(await operatorService.VoidAsync(id, Me, reason ?? string.Empty, cancellationToken));

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Resolve(Guid id, string? resolution, CancellationToken cancellationToken) =>
        Done(await operatorService.ResolveReviewItemAsync(id, Me, resolution ?? string.Empty, cancellationToken));

    /// <summary>
    /// Resolves every selected review item with one resolution. Each item goes through the same
    /// single-item service call as the row form, so each action writes its own audit record and a
    /// concurrency conflict on one item does not hide the outcome of the others.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ResolveSelected(
        Guid[]? selectedItemIds,
        string? resolution,
        CancellationToken cancellationToken)
    {
        var ids = selectedItemIds?.Where(id => id != Guid.Empty).Distinct().Take(MaxBulkResolve + 1).ToList() ?? [];

        if (ids.Count == 0)
        {
            return Done(new OperatorResult(false, "Select at least one review item."));
        }

        if (ids.Count > MaxBulkResolve)
        {
            return Done(new OperatorResult(false, $"Select at most {MaxBulkResolve} review items at a time."));
        }

        if (string.IsNullOrWhiteSpace(resolution))
        {
            return Done(new OperatorResult(false, "Record how the selected items were resolved."));
        }

        var outcomes = new List<OperatorResult>();

        foreach (var id in ids)
        {
            outcomes.Add(await operatorService.ResolveReviewItemAsync(id, Me, resolution, cancellationToken));
        }

        var succeeded = outcomes.Count(outcome => outcome.Succeeded);
        var failed = outcomes.Count - succeeded;
        var message = failed == 0
            ? $"Resolved {succeeded} review item(s)."
            : $"{succeeded} resolved, {failed} refused: {outcomes.First(outcome => !outcome.Succeeded).Message}";

        return Done(new OperatorResult(failed == 0, message));
    }

    [AllowAnonymous]
    [HttpGet]
    public IActionResult SignIn(string? returnUrl)
    {
        var options = authOptions.Value;
        var target = Url.IsLocalUrl(returnUrl) ? returnUrl : Url.Action(nameof(Index));

        if (options.OidcConfigured)
        {
            return Challenge(new AuthenticationProperties { RedirectUri = target }, OperatorAuthOptions.OidcScheme);
        }

        ViewBag.DevSignIn = options.DevSignIn;
        ViewBag.ReturnUrl = target;
        return View();
    }

    /// <summary>Development only (enforced at startup and here).</summary>
    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DevSignIn(string? returnUrl)
    {
        if (!authOptions.Value.DevSignIn)
        {
            return NotFound();
        }

        var identity = new ClaimsIdentity(
            [
                new Claim("sub", "dev-operator"),
                new Claim("preferred_username", "dev-operator"),
                new Claim("roles", authOptions.Value.RequiredRole),
            ],
            OperatorAuthOptions.CookieScheme,
            "preferred_username",
            "roles");

        await HttpContext.SignInAsync(OperatorAuthOptions.CookieScheme, new ClaimsPrincipal(identity));
        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl! : Url.Action(nameof(Index))!);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public new async Task<IActionResult> SignOut()
    {
        await HttpContext.SignOutAsync(OperatorAuthOptions.CookieScheme);
        return RedirectToAction(nameof(SignIn));
    }

    [AllowAnonymous]
    [HttpGet]
    public IActionResult Denied() => View();

    private string Me => OperatorAuthSetup.OperatorName(User);

    private RedirectToActionResult Done(OperatorResult result)
    {
        TempData["OperatorMessage"] = (result.Succeeded ? "Done: " : "Not done: ") + result.Message;
        return RedirectToAction(nameof(Index));
    }

    private static async Task<string?> TryReadCaseReportAsync(PgVectorKnowledgeStore store, CancellationToken cancellationToken)
    {
        try
        {
            return await store.GetMetaAsync(Rag.Cases.CaseIngestionPipeline.LastReportKey, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The top gap words from refused triage statements, through the same ranking as
    /// <c>DbAdmin gaps</c>. A database that cannot answer returns null so the rest of the dashboard
    /// still renders.
    /// </summary>
    private async Task<TriageGapDigest?> TryReadKnowledgeGapsAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<RmaDbContext>() is not { } db)
        {
            return null;
        }

        try
        {
            var since = clock.UtcNow.AddDays(-TriageGapIndex.DefaultDays);
            var rows = await db.TriageRefusals
                .AsNoTracking()
                .Where(refusal => refusal.AtUtc >= since)
                .GroupBy(refusal => refusal.Statement)
                .Select(group => new { Statement = group.Key, Count = group.Count() })
                .OrderByDescending(row => row.Count)
                .ThenBy(row => row.Statement)
                .Take(TriageGapIndex.StatementCap)
                .ToListAsync(cancellationToken);

            var topics = TriageGapIndex.Index(
                rows.Select(row => (row.Statement, row.Count)).ToList(),
                TriageGapIndex.DefaultTake);

            return new TriageGapDigest(topics, rows.Count, since);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            return null;
        }
    }
}

/// <summary>
/// One row of the review queue: the item, plus the payment facts read from the return it names and,
/// during a search, the customer's email.
/// </summary>
/// <remarks>
/// A mismatch item is judged on three things an operator used to have to get from the database: which
/// return it is, what the provider says the transaction is, and which transaction. The provider state
/// comes from the item itself (<see cref="ReviewItem.ProviderStatus"/>); the other two belong to the
/// return, so they are read from it here instead of being duplicated onto the queue row.
/// </remarks>
public sealed record OperatorReviewRow(
    ReviewItem Item,
    string? RmaNumber,
    string? TransactionId,
    string? CustomerEmail = null);

/// <summary>One open payment difference with how long it has waited since it was filed.</summary>
public sealed record PaymentDifferenceRow(ReviewItem Item, string? RmaNumber, TimeSpan Age);

/// <summary>One knowledge article shown under the owner and review-state filter.</summary>
public sealed record ReviewArticleRow(
    string Id,
    string Title,
    string? Owner,
    DateTimeOffset? NextReviewAt,
    DateTimeOffset? ReviewedAt,
    bool IsOverdue);

/// <summary>The active knowledge-review filter, its owner counts and how many articles match.</summary>
public sealed record OperatorReviewFilter(
    string Owner,
    string Review,
    IReadOnlyList<OwnerReviewCount> Owners,
    int TotalArticles,
    int MatchingArticles);

public sealed record OperatorDashboard
{
    /// <summary>The nightly reconciliation's last run, so an empty queue has a date beside it.</summary>
    public required SweepStatus Reconciliation { get; init; }

    /// <summary>Open payment-mismatch items with their age, read-only: resolving stays the queue's act.</summary>
    public required IReadOnlyList<PaymentDifferenceRow> PaymentDifferences { get; init; }

    /// <summary>The active RMA/email search, or null when the queue is unfiltered.</summary>
    public string? SearchQuery { get; init; }

    /// <summary>How many queue rows the search hid.</summary>
    public required int QueueHiddenBySearch { get; init; }

    public required IReadOnlyList<OperatorReviewRow> ReviewItems { get; init; }

    public required IReadOnlyList<RmaRequest> Requests { get; init; }

    public required IReadOnlyList<(string Id, string Title, string ContentHash)> UnreviewedArticles { get; init; }

    public required IReadOnlyList<ReviewArticleRow> ReviewArticles { get; init; }

    public required OperatorReviewFilter ReviewFilter { get; init; }

    public required int ReviewIntervalDays { get; init; }

    public required IReadOnlyList<string> KnowledgeLoadErrors { get; init; }

    /// <summary>Top corpus-gap words from recent triage refusals; null when the database could not be read.</summary>
    public TriageGapDigest? KnowledgeGaps { get; init; }

    public string? CaseReportJson { get; init; }

    /// <summary>The latest golden-set measurements for retrieval and triage quality.</summary>
    public required OperatorEvaluationReport Evaluation { get; init; }

    public required IReadOnlyList<OperatorAction> RecentActions { get; init; }

    public required IReadOnlyList<NotificationOutboxMessage> FailedNotifications { get; init; }

    public string? Message { get; init; }
}
