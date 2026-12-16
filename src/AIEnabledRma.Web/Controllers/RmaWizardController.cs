using System.Text.Json;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Customers;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Domain.Rules;
using AIEnabledRma.Domain.Triage;
using AIEnabledRma.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace AIEnabledRma.Web.Controllers;

/// <summary>
/// The customer-facing return wizard.
///
/// Each step is one POST that calls exactly one <see cref="IRmaWorkflow"/> method. The workflow
/// owns every state transition and the AI owns none of them, so this controller never writes
/// status directly and never decides eligibility. It resolves identifiers, shapes form posts,
/// and renders what the workflow returned.
///
/// Route-id steps (<c>/RmaWizard/Triage/{id}</c> and later) are deliberately not guarded by a
/// session or a customer ownership check. The product decision is that the GUID is the
/// capability: an unguessable 122-bit token plays the role the session would otherwise play, so
/// a bookmarked step continues to work across browsers and sessions, and a shareable link is
/// precisely what lets a second device finish a return. The trade-off, that anyone holding a
/// request URL can drive that return, is accepted for <c>AwaitingShipment</c> and earlier
/// steps (the request is not yet a commitment until confirmed) and must be revisited if the
/// wizard grows authenticated pages, an operator portal, or a second user on one return.
/// </summary>
public sealed class RmaWizardController(
    IRmaWorkflow workflow,
    ITriageService triage,
    IDeviceRepository devices,
    ICustomerRepository customers,
    IRmaRepository requests,
    IConfiguration configuration,
    TimeProvider timeProvider,
    Microsoft.Extensions.Options.IOptions<WizardOptions> wizardOptions,
    Microsoft.Extensions.Caching.Memory.IMemoryCache chooserOffers) : Controller
{
    /// <summary>Where the answer the assistant gave travels to the details step.</summary>
    private const string TriageAnswerKey = "rma-triage-answer";

    /// <summary>
    /// The assistant's answer, carried from the problem step to the details step.
    /// </summary>
    /// <remarks>
    /// A fault that is not resolved by troubleshooting continues the wizard, and that continuation
    /// used to drop the answer: the customer read "try these" nowhere and was asked for bench notes
    /// instead. It travels in <c>TempData</c> because it belongs to one return, not to a session, and
    /// the redirect that follows is the only hop it has to survive.
    /// </remarks>
    public sealed record WizardAnswer(string Summary, IReadOnlyList<WizardAnswerStep> Steps);

    /// <summary>One step of the assistant's answer, with the article it came from.</summary>
    public sealed record WizardAnswerStep(string Instruction, string? ArticleId);

    [HttpGet]
    public IActionResult Start() => View(new StartReturnForm());

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.WizardWrites)]
    public async Task<IActionResult> Start(StartReturnForm form, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            return View(form);
        }

        var identifiers = form.IdentifierLines();
        if (identifiers.Count == 0)
        {
            ModelState.AddModelError(
                nameof(form.Identifiers),
                "Enter at least one serial number or other identifier.");

            return View(form);
        }

        // The customer is resolved but not trusted: a fuzzy hit is shown to the customer for
        // confirmation on the triage page rather than assumed.
        var customerMatches = await customers.SearchAsync(
            new CustomerSearchQuery
            {
                Email = LooksLikeEmail(form.Customer) ? form.Customer : null,
                PhoneNumber = LooksLikePhone(form.Customer) ? form.Customer : null,
                Name = LooksLikeEmail(form.Customer) || LooksLikePhone(form.Customer) ? null : form.Customer,
            },
            cancellationToken);

        // The wizard is anonymous, so a fuzzy hit must not reveal anything about the
        // matched customers. An exact email or phone match (the visitor already knows the
        // contact detail on file) attaches directly; anything weaker is shown only as masked
        // candidates, and the pick is checked against that server-issued list.
        var exact = customerMatches.Where(c => CustomerProjection.IsExactContactMatch(form.Customer, c)).ToList();
        var contactLookup = LooksLikeEmail(form.Customer) || LooksLikePhone(form.Customer);

        // An email or phone lookup goes through the chooser whether it matched exactly one
        // account, several, or none. Attaching on an exact hit and showing a chooser on a near
        // hit made the response itself the answer to "is this address on file?", which is an
        // enumeration oracle over the customer table. The exact match is offered first, so the
        // visitor who typed their own address picks it in one click.
        customerMatches = exact.Concat(customerMatches.Except(exact)).ToList();

        if (contactLookup || customerMatches.Count > 0)
        {
            var offers = customerMatches
                .Select(c => new CustomerMatchView(
                    c.Id,
                    CustomerProjection.MaskName(c.FirstName, c.LastName),
                    CustomerProjection.MaskEmail(c.Email),
                    CustomerProjection.MaskPhone(c.PhoneNumber)))
                .ToList();

            // The POST has to know which accounts were offered so a rewritten id is refused.
            // The list is held server-side under an opaque key: it is not customer data worth
            // a cookie round trip, and a client that drops or rewrites the key gets the start
            // page rather than an account it was never offered.
            var offer = Guid.NewGuid().ToString("N");
            // The identifiers travel with the offer, so the chooser acts on the units this visitor
            // typed (at most 50) rather than on whatever a rewritten form posts back (plan S6).
            // Size 1 per entry against the cache's SizeLimit bounds the memory a flood of starts
            // can take (plan S7).
            chooserOffers.Set(
                OfferKey(offer),
                new ChooserOffer(offers, identifiers),
                new Microsoft.Extensions.Caching.Memory.MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15),
                    Size = 1,
                });

            return RedirectToAction(nameof(ChooseCustomer), new
            {
                identifiers = string.Join('|', identifiers),
                offer,
                region = NullIfBlank(form.RegionCode),
            });
        }

        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

        // Exact only: see LookupExactAsync. Fuzzy matching here let an anonymous visitor walk
        // the catalog a prefix at a time, and each hit opened a return against a unit the visitor
        // did not have. One query for all the serials rather than one per line (plan E3).
        var lookups = await devices.LookupExactManyAsync(identifiers, today, cancellationToken);

        var result = await workflow.StartAsync(
            new StartRmaCommand
            {
                Devices = lookups,
                Today = today,
                CustomerId = customerMatches.Count == 1 ? customerMatches[0].Id : null,
                RegionCode = NullIfBlank(form.RegionCode),
            },
            cancellationToken);

        if (result.RmaId is null)
        {
            // Nothing was created. Show the policy's reasons rather than a bare error.
            return View("Outcome", ToViewModel(result));
        }

        TempData["CustomerName"] = customerMatches.Count == 1
            ? $"{customerMatches[0].FullName}"
            : null;

        return RedirectToAction(nameof(Triage), new { id = result.RmaId });
    }

    /// <summary>
    /// Disambiguates an ambiguous customer match. Deliberately shows the candidates instead of
    /// guessing: attaching a return to the wrong customer exposes their address and their
    /// returns history.
    /// </summary>
    [HttpGet]
    public IActionResult ChooseCustomer(string? identifiers, string? offer, string? region)
    {
        var matches = OfferedAccounts(offer) ?? [];

        return View(new ChooseCustomerViewModel(matches, identifiers, offer ?? string.Empty, region));
    }

    private static string OfferKey(string offer) => $"rma-chooser:{offer}";

    /// <summary>What a visitor was shown on the chooser: the accounts and the units they typed.</summary>
    private sealed record ChooserOffer(IReadOnlyList<CustomerMatchView> Accounts, IReadOnlyList<string> Identifiers);

    private IReadOnlyList<string>? OfferedIdentifiers(string? offer) =>
        !string.IsNullOrWhiteSpace(offer)
        && chooserOffers.TryGetValue(OfferKey(offer), out var cached)
        && cached is ChooserOffer chosen
            ? chosen.Identifiers
            : null;

    private IReadOnlyList<CustomerMatchView>? OfferedAccounts(string? offer)
    {
        if (string.IsNullOrWhiteSpace(offer)
            || !chooserOffers.TryGetValue(OfferKey(offer), out var cached)
            || cached is not ChooserOffer { Accounts: var matches })
        {
            // An expired, unknown or tampered key is treated as "you were not offered
            // anything", which is the start page rather than an error.
            return null;
        }

        return matches;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    // Same bucket as Start and Triage: see RateLimitPolicies.WizardWrites. This step looks up
    // identifiers and can create the request, so a separate allowance would just double the
    // writes one caller can make.
    [EnableRateLimiting(RateLimitPolicies.WizardWrites)]
    public async Task<IActionResult> ChooseCustomer(
        string? customerId,
        string identifiers,
        string? offer,
        string? region,
        CancellationToken cancellationToken)
    {
        // An empty id is the "no account is mine" choice, and it is only available to a visitor
        // who was shown the chooser. Without that, an unknown email would be a different
        // response from a known one.
        var offered = OfferedAccounts(offer);
        if (offered is null)
        {
            return RedirectToAction(nameof(Start));
        }

        Guid? id = Guid.TryParse(customerId, out var parsed) ? parsed : null;

        // Only an account from the list this visitor was shown may be attached; a GUID typed
        // into the form must not attach (and later display) an arbitrary customer.
        if (id is not null && !offered.Any(m => m.Id == id.Value))
        {
            return RedirectToAction(nameof(Start));
        }

        // The units come from the offer, not from the form: the hidden field is for display, and
        // a rewritten one must not widen the lookup or swap the devices after the visitor was
        // shown accounts (plan S6).
        var identifierList = OfferedIdentifiers(offer) ?? [];

        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var lookups = await devices.LookupExactManyAsync(identifierList, today, cancellationToken);

        var result = await workflow.StartAsync(
            new StartRmaCommand
            {
                Devices = lookups,
                Today = today,
                CustomerId = id,
                RegionCode = NullIfBlank(region),
            },
            cancellationToken);

        return result.RmaId is null
            ? View("Outcome", ToViewModel(result))
            : RedirectToAction(nameof(Triage), new { id = result.RmaId });
    }

    [HttpGet]
    public async Task<IActionResult> Triage(Guid id, CancellationToken cancellationToken)
    {
        var request = await requests.GetByIdAsync(id, cancellationToken);
        if (request is null)
        {
            return NotFound();
        }

        if (RefuseIfExpired(request) is { } expiredTriage)
        {
            return expiredTriage;
        }

        ViewBag.RmaNumber = request.RmaNumber;
        ViewBag.Lines = LinesOf(request);
        ViewBag.Excluded = ReadExclusions(request);
        ViewBag.PartialMessage = PartialMessageOf(request);

        return View(new TriageForm());
    }

    /// <summary>
    /// The exclusions persisted with the request, flattened for the page. Exclusions were
    /// carried in the session until they were moved into <c>rma_exclusions</c>; a refresh can
    /// now rebuild this page from the database alone, and a new session cannot lose the notice.
    /// </summary>
    private static IReadOnlyList<ExcludedItemView> ReadExclusions(RmaRequest request) =>
        request.Exclusions
            .Select(e => new ExcludedItemView
            {
                SerialNumber = e.SerialNumber ?? e.MatchedOn,
                Eligibility = e.Eligibility,
                Reason = e.Reason,
                Explanation = e.Explanation,
            })
            .ToList();

    /// <summary>
    /// The partial-create warning, rebuilt from the persisted exclusions so it survives a
    /// refresh and a new session. Counts and reasons come straight from what was stored at the
    /// start step, not from a copy kept anywhere else.
    /// </summary>
    private static string? PartialMessageOf(RmaRequest request)
    {
        if (request.Exclusions.Count == 0)
        {
            return null;
        }

        return $"{request.Exclusions.Count} item(s) could not be included in this return "
            + $"and need to be looked at: "
            + string.Join(
                " ",
                request.Exclusions.Select(e =>
                    $"{e.SerialNumber ?? e.MatchedOn ?? "One item"} ({e.Reason}): {e.Explanation}"));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.WizardWrites)]
    public async Task<IActionResult> Triage(Guid id, TriageForm form, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            ViewBag.RmaNumber = id.ToString();
            return View(form);
        }

        var request = await requests.GetByIdAsync(id, cancellationToken);
        if (request is null)
        {
            return NotFound();
        }

        if (RefuseIfExpired(request) is { } expiredTriagePost)
        {
            return expiredTriagePost;
        }

        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

        // The customer's name is the one identifier the redactor cannot recognise from a pattern,
        // so it is looked up and handed over with the statement. Projected rather than loaded:
        // a tracked entity here would collide with the one the workflow attaches later.
        var customerName = request.CustomerId is Guid customerId
            ? await customers.GetNameAsync(customerId, cancellationToken)
            : null;

        // Retrieval and the model call happen inside the pipeline, which enforces the scope
        // guard, the closed schema, and citation verification. The controller cannot skip those
        // because it has no path to IChatModel.
        var triageResult = await triage.TriageAsync(
            new TriageRequest
            {
                Devices = TriageContext.Build(request, today),
                Conversation =
                [
                    new TriageTurn
                    {
                        Role = TriageRole.Customer,
                        Content = form.Statement,
                        AtUtc = timeProvider.GetUtcNow(),
                    },
                ],
                CustomerStatement = form.Statement,
                CustomerNames = customerName is null
                    ? []
                    : new[] { customerName.FirstName, customerName.LastName },
                CorrelationId = $"rma:{request.RmaNumber}",
            },
            cancellationToken);

        // The statement is passed on so the workflow can re-run the excluded-cause rules now
        // that a fault description exists. It is the customer's own words, never the model's
        // output: the AI may not influence eligibility in either direction.
        var applied = await workflow.ApplyTriageAsync(
            id,
            triageResult,
            form.Statement,
            cancellationToken);

        // A resolved verdict, a policy refusal, a request that needs a person, and an
        // out-of-order step all end the wizard here rather than continuing to the problems
        // step, which would collect details for a return that will not happen.
        if (applied.Outcome is StepOutcome.ResolvedByTroubleshooting
            or StepOutcome.InvalidTransition
            or StepOutcome.NotEligible
            or StepOutcome.RequiresHumanReview)
        {
            return View("Outcome", ToViewModel(applied, triageResult));
        }

        // The return continues, so the answer has to travel with it. Without this the details step
        // was a page of questions and the assistant's work was invisible.
        TempData[TriageAnswerKey] = JsonSerializer.Serialize(new WizardAnswer(
            triageResult.Verdict.Summary,
            triageResult.Verdict.Steps
                .Select(step => new WizardAnswerStep(step.Instruction, step.ArticleId))
                .ToList()));

        return RedirectToAction(nameof(Problems), new { id });
    }

    [HttpGet]
    public async Task<IActionResult> Problems(Guid id, CancellationToken cancellationToken)
    {
        var request = await requests.GetByIdAsync(id, cancellationToken);
        if (request is null)
        {
            return NotFound();
        }

        if (RefuseIfExpired(request) is { } expiredProblems)
        {
            return expiredProblems;
        }

        // Peek rather than read: a refresh of this step keeps the answer, and a return with no triage
        // behind it simply has none to show.
        if (TempData.Peek(TriageAnswerKey) is string json
            && JsonSerializer.Deserialize<WizardAnswer>(json) is { } answer)
        {
            ViewBag.Answer = answer;
        }

        return View(new ProblemsForm
        {
            RmaId = request.Id,
            RmaNumber = request.RmaNumber,
            Lines = request.Lines
                .Select(l => new ProblemLineForm
                {
                    DeviceId = l.DeviceId,
                    SerialNumber = l.Device?.SerialNumber ?? "unknown",
                    ProductName = l.Device?.Product?.Name ?? "unknown",
                    Description = l.ProblemDescription,
                    WhatCustomerTried = l.WhatCustomerTried,
                    CategoryCode = l.ProblemCategoryCode,
                })
                .ToList(),
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.WizardWrites)]
    public async Task<IActionResult> Problems(ProblemsForm form, CancellationToken cancellationToken)
    {
        // Only lines belonging to this return may be written. Without this check the posted
        // form could annotate an arbitrary device on any request.
        var request = await requests.GetByIdAsync(form.RmaId, cancellationToken);
        if (request is null)
        {
            return NotFound();
        }

        if (RefuseIfExpired(request) is { } expiredProblemsPost)
        {
            return expiredProblemsPost;
        }

        var owned = request.Lines.Select(l => l.DeviceId).ToHashSet();
        var problems = form.Lines
            .Where(l => owned.Contains(l.DeviceId))
            .Select(l => new ProblemEntry
            {
                DeviceId = l.DeviceId,
                Description = l.Description,
                WhatCustomerTried = l.WhatCustomerTried,
                CategoryCode = l.CategoryCode,
            })
            .ToList();

        if (problems.Count != owned.Count)
        {
            ModelState.AddModelError(
                string.Empty,
                "Some items in this form are not part of this return. Reload the page.");

            return View(form);
        }

        if (!ModelState.IsValid)
        {
            return View(form);
        }

        var result = await workflow.RecordProblemsAsync(form.RmaId, problems, cancellationToken);

        // Same as triage: the described fault can make the policy refuse the return, or hand it
        // to a person, and either ends the wizard here instead of collecting shipping details
        // for a return that will not happen. A return that has moved on is refused in place
        // rather than redirected to the next page, which would only refuse it there.
        if (result.Outcome is StepOutcome.NotEligible
            or StepOutcome.RequiresHumanReview
            or StepOutcome.InvalidTransition)
        {
            return View("Outcome", ToViewModel(result));
        }

        return RedirectToAction(nameof(Shipping), new { id = form.RmaId });
    }

    [HttpGet]
    public async Task<IActionResult> Shipping(Guid id, CancellationToken cancellationToken)
    {
        var request = await requests.GetByIdAsync(id, cancellationToken);
        if (request is null)
        {
            return NotFound();
        }

        ViewBag.RmaNumber = request.RmaNumber;

        if (RefuseIfExpired(request) is { } expiredShipping)
        {
            return expiredShipping;
        }

        if (request.CustomerId is { } customerId)
        {
            var customer = await customers.GetByIdAsync(customerId, cancellationToken);
            // Anyone holding the request link can open this page, so stored addresses are
            // shown masked: enough for the owner to recognise, not enough to learn them.
            ViewBag.CustomerName = customer is null
                ? null
                : CustomerProjection.MaskName(customer.FirstName, customer.LastName);
            ViewBag.Addresses = (customer?.Addresses ?? [])
                .Select(a => new MaskedAddressView(a.Id, a.Label, CustomerProjection.MaskAddress(a), a.IsDefault))
                .ToList();
        }

        return View(new ShippingForm { RmaId = request.Id, RmaNumber = request.RmaNumber });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.WizardWrites)]
    public async Task<IActionResult> Shipping(ShippingForm form, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            ViewBag.RmaNumber = form.RmaNumber;
            return View(form);
        }

        var request = await requests.GetByIdAsync(form.RmaId, cancellationToken);
        if (request is null)
        {
            return NotFound();
        }

        if (RefuseIfExpired(request) is { } expiredShippingPost)
        {
            return expiredShippingPost;
        }

        // Two ways to choose an address: pick a stored one, or type a free-text address that
        // gets fuzzy-matched. ResolveAddressAsync reports IsFallback when the typed address did
        // not match confidently and the default was substituted instead, and that case is shown
        // to the customer for confirmation rather than silently shipped to.
        var chosen = form.AddressId;
        var fallback = false;

        if (chosen is null && !string.IsNullOrWhiteSpace(form.FreeTextAddress))
        {
            if (request.CustomerId is { } customerId)
            {
                var resolution = await customers.ResolveAddressAsync(
                    customerId,
                    form.FreeTextAddress,
                    cancellationToken);

                chosen = resolution?.Address.Id;
                fallback = resolution?.IsFallback ?? false;
            }
        }
        else if (chosen is not null && request.CustomerId is { } customerId)
        {
            // Confirm the posted address really belongs to this customer.
            var customer = await customers.GetByIdAsync(customerId, cancellationToken);
            if (customer is null || customer.Addresses.All(a => a.Id != chosen))
            {
                ModelState.AddModelError(string.Empty, "That address is not on your account.");
                return View(form);
            }
        }

        var result = await workflow.SetShippingAsync(form.RmaId, chosen, cancellationToken);

        if (result.Outcome == StepOutcome.InvalidTransition)
        {
            return View("Outcome", ToViewModel(result));
        }

        if (result.Outcome == StepOutcome.AwaitingPayment)
        {
            return RedirectToAction(nameof(Payment), new { id = form.RmaId });
        }

        return RedirectToAction(nameof(Confirm), new { id = form.RmaId, fallback });
    }

    [HttpGet]
    public async Task<IActionResult> Payment(Guid id, CancellationToken cancellationToken)
    {
        var request = await requests.GetByIdAsync(id, cancellationToken);
        if (request is null)
        {
            return NotFound();
        }

        if (RefuseIfExpired(request) is { } expiredPayment)
        {
            return expiredPayment;
        }

        // The card form is Stripe Elements only when the gateway is Stripe and a publishable key is
        // configured; the fake gateway and a keyless deployment keep the token field.
        var publishableKey = configuration["Payments:Stripe:PublishableKey"];
        ViewData["StripePublishableKey"] =
            string.Equals(configuration["Payments:Provider"], "stripe", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(publishableKey)
                ? publishableKey
                : null;

        return View(new PaymentForm { RmaId = request.Id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.WizardWrites)]
    public async Task<IActionResult> Payment(PaymentForm form, CancellationToken cancellationToken)
    {
        var result = await workflow.AuthorizePaymentAsync(
            form.RmaId,
            NullIfBlank(form.PaymentMethodToken),
            cancellationToken);

        if (result.Outcome is StepOutcome.RequiresHumanReview or StepOutcome.InvalidTransition)
        {
            return View("Outcome", ToViewModel(result));
        }

        return RedirectToAction(nameof(Confirm), new { id = form.RmaId });
    }

    [HttpGet]
    public async Task<IActionResult> Confirm(Guid id, bool fallback = false, CancellationToken cancellationToken = default)
    {
        var request = await requests.GetByIdAsync(id, cancellationToken);
        if (request is null)
        {
            return NotFound();
        }

        if (RefuseIfExpired(request) is { } expiredConfirm)
        {
            return expiredConfirm;
        }

        ViewBag.FallbackAddress = fallback;
        ViewBag.Address = request.ShipToAddress;

        return View(new WizardViewModel
        {
            RmaId = request.Id,
            RmaNumber = request.RmaNumber,
            Status = request.Status,
            Message = "Please check the details below, then confirm.",
            Lines = LinesOf(request),
            Kind = request.Kind,
            ShippingCharge = request.ShippingCharge,
            DepositAmount = request.DepositAmount,
            CurrencyCode = request.CurrencyCode,
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.WizardWrites)]
    public async Task<IActionResult> Confirm(ConfirmForm form, CancellationToken cancellationToken)
    {
        var request = await requests.GetByIdAsync(form.RmaId, cancellationToken);
        if (request is null)
        {
            return NotFound();
        }

        if (RefuseIfExpired(request) is { } expiredConfirmPost)
        {
            return expiredConfirmPost;
        }

        var result = await workflow.ConfirmAsync(form.RmaId, cancellationToken);

        return View("Outcome", ToViewModel(result));
    }

    private static WizardViewModel ToViewModel(StepResult result, TriageResult? triage = null) => new()
    {
        RmaId = result.RmaId ?? Guid.Empty,
        RmaNumber = result.RmaNumber,
        Status = result.Status,
        Outcome = result.Outcome,
        Message = result.Message,
        ExcludedItems = result.ExcludedItems,
        Triage = triage,
    };

    private static IReadOnlyList<WizardLineViewModel> LinesOf(RmaRequest request) =>
        request.Lines
            .Select(l => new WizardLineViewModel
            {
                DeviceId = l.DeviceId,
                SerialNumber = l.Device?.SerialNumber ?? "unknown",
                ProductName = l.Device?.Product?.Name ?? "unknown",
                ProblemDescription = l.ProblemDescription,
            })
            .ToList();

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool LooksLikeEmail(string value) => value.Contains('@', StringComparison.Ordinal);

    private static bool LooksLikePhone(string value) =>
        value.Where(char.IsDigit).Count() >= 7 && !value.Contains('@', StringComparison.Ordinal);

    /// <summary>
    /// A concrete type instead of an anonymous one. The match list is stashed in TempData,
    /// which is serialized into a cookie on the way out and back, and anonymous types are not
    /// a safe shape to push through that round trip in every TempDataProvider.
    /// </summary>
    public sealed record CustomerMatchView(Guid Id, string Name, string? Email, string? PhoneNumber);

    /// <summary>
    /// What the ambiguity page renders. A model rather than ViewBag: a ViewBag value arrives at
    /// the view as <c>object</c>, so recovering it needed a cast naming the exact runtime type,
    /// and any mismatch failed silently by rendering an empty list.
    /// </summary>
    public sealed record ChooseCustomerViewModel(
        IReadOnlyList<CustomerMatchView> Matches,
        string? Identifiers,
        string Offer,
        string? Region);

    public sealed record MaskedAddressView(Guid Id, string? Label, string Masked, bool IsDefault);

    /// <summary>
    /// Refuses a step on an unconfirmed request that has outlived the capability window.
    /// </summary>
    /// <remarks>
    /// The step guards already refuse a request in the wrong status, so an abandoned draft is
    /// only ever as dangerous as the link that reaches it. Expiry is what bounds that link:
    /// without it, a URL left in a shared inbox keeps working indefinitely. 410 rather than 404
    /// because the request really was here; the customer needs to know to start again, not to
    /// suspect a typo.
    /// </remarks>
    private IActionResult? RefuseIfExpired(RmaRequest request)
    {
        if (request.Status != RmaRequestStatus.Draft)
        {
            return null;
        }

        var expiry = TimeSpan.FromDays(Math.Max(1, wizardOptions.Value.CapabilityExpiryDays));
        if (timeProvider.GetUtcNow() - request.CreatedAtUtc <= expiry)
        {
            return null;
        }

        Response.StatusCode = StatusCodes.Status410Gone;
        ViewBag.RmaNumber = request.RmaNumber;
        ViewBag.ExpiryDays = (int)expiry.TotalDays;

        return View("Expired");
    }

}
