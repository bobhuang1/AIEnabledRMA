using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Catalog;
using AIEnabledRma.Domain.Common;
using AIEnabledRma.Domain.Customers;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Domain.Rules;
using AIEnabledRma.Rag.Knowledge;

namespace AIEnabledRma.Tests;

/// <summary>Builders for the domain entities the tests need, kept in one place so each
/// test only states the field it actually cares about.</summary>
internal static class TestData
{
    public static Device Device(
        string serial = "SN-1",
        bool withWarranty = true,
        DateOnly? start = null,
        DateOnly? end = null,
        bool warrantyActive = true,
        string tier = "standard",
        DateTimeOffset? shipped = null,
        Guid? id = null)
    {
        var deviceId = id ?? Guid.NewGuid();

        return new Device
        {
            Id = deviceId,
            ProductId = Guid.NewGuid(),
            SerialNumber = serial,
            MacAddress = "A4C1F2E30001",
            Imei = "356938035643809",
            ShippedAtUtc = shipped,
            Warranties = withWarranty
                ?
                [
                    new Warranty
                    {
                        Id = Guid.NewGuid(),
                        DeviceId = deviceId,
                        PlanName = "Standard Coverage",
                        Tier = tier,
                        StartDate = start ?? new DateOnly(2024, 1, 1),
                        EndDate = end ?? new DateOnly(2027, 1, 1),
                        IsActive = warrantyActive,
                    },
                ]
                : [],
        };
    }

    public static Customer Customer(
        string first = "Ada",
        string last = "Lovelace",
        string email = "ada@example.com",
        Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        FirstName = first,
        LastName = last,
        Email = email,
        PhoneNumber = "+44 20 7946 0001",
        CreatedAtUtc = DateTimeOffset.UnixEpoch,
    };

    public static Address Address(
        string label = "HQ",
        string line1 = "1 Infinite Loop",
        string? line2 = null,
        string city = "Cupertino",
        string state = "CA",
        string postal = "95014",
        string country = "US",
        bool isDefault = true,
        Guid? customerId = null) => new()
    {
        Id = Guid.NewGuid(),
        CustomerId = customerId,
        Label = label,
        Line1 = line1,
        Line2 = line2,
        City = city,
        StateOrProvince = state,
        PostalCode = postal,
        CountryCode = country,
        IsDefault = isDefault,
    };

    /// <summary>A minimal article with sensible defaults, for index tests.</summary>
    public static KnowledgeArticle Article(
        string id,
        string? title = null,
        string body = "some body text about a fault",
        string category = "power",
        string[]? scope = null,
        string[]? related = null,
        string[]? keywords = null)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in (title + " " + body + " " + string.Join(" ", keywords ?? []))
                     .ToLowerInvariant()
                     .Split([' ', '\n', '\r', '\t', ',', '.', ';', ':', '!', '?'],
                         StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length > 2)
            {
                tokens.Add(token);
            }
        }

        return new KnowledgeArticle
        {
            Id = id,
            Title = title ?? $"Article {id}",
            Category = category,
            Body = body,
            SourcePath = $"knowledge-base/{id}.md",
            ProductScope = scope ?? ["*"],
            Keywords = keywords ?? [],
            Related = related ?? [],
            // Fixtures are not files, so they carry no hash; the loader is what fills this in
            // for real articles and the tests that care about it read it from there.
            ContentHash = string.Empty,
            Tokens = tokens,
        };
    }

    public static KnowledgeBaseLoadResult LoadResult(
        IReadOnlyList<KnowledgeArticle> articles,
        IReadOnlyList<string>? errors = null) => new()
    {
        Articles = articles,
        Errors = errors ?? [],
        LoadedAtUtc = DateTimeOffset.UnixEpoch,
        RootPath = "knowledge-base",
    };
}

/// <summary>
/// Hand-written repository fakes. Kept deliberately dumb: a fake that re-implements
/// production logic would make the tests agree with the code for the wrong reason.
/// </summary>
internal sealed class FakeDeviceRepository : IDeviceRepository
{
    public List<Device> Devices { get; } = [];

    /// <summary>Device ids whose unit already has a return in progress, as the real query means it.</summary>
    public Dictionary<Guid, bool> ReturnInProgressByDevice { get; } = [];

    public DeviceLookupResult? LookupResult { get; set; }

    /// <summary>How many times the tool asked for a lookup, so tests can prove it asked
    /// before asserting anything about the answer.</summary>
    public int LookupCallCount { get; private set; }

    /// <summary>
    /// The date each lookup was asked about. The fake ignores it, which is what makes it worth
    /// recording: warranty is the one answer here that depends on the day, so a tool that read the
    /// wall clock instead of the injected one would pass every other assertion and fail this one.
    /// </summary>
    public List<DateOnly> LookupDates { get; } = [];

    public Task<Device?> GetBySerialAsync(string serialNumber, CancellationToken cancellationToken = default) =>
        Task.FromResult(Devices.FirstOrDefault(d => d.SerialNumber == serialNumber));

    public Task<IReadOnlyList<Device>> FindByIdentifierAsync(
        string identifier, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Device>>(
            Devices.Where(d =>
                d.SerialNumber.Equals(identifier, StringComparison.OrdinalIgnoreCase)
                || (d.MacAddress?.Equals(identifier, StringComparison.OrdinalIgnoreCase) ?? false)
                || (d.Imei?.Equals(identifier, StringComparison.OrdinalIgnoreCase) ?? false)).ToList());

    public Task<IReadOnlyList<Device>> SearchAsync(
        DeviceSearchQuery query, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Device>>([.. Devices]);

    public Task<DeviceLookupResult> LookupAsync(
        string identifier, DateOnly today, CancellationToken cancellationToken = default)
    {
        LookupCallCount++;
        LookupDates.Add(today);
        return Task.FromResult(LookupResult ?? new DeviceLookupResult { MatchScore = 0d });
    }

    /// <summary>
    /// The fake returns whatever <see cref="LookupResult"/> it was given, because a fake that
    /// re-implemented exact-versus-fuzzy semantics would let the tests agree with the code for
    /// the wrong reason. Whether a partial serial actually resolves is asserted against
    /// PostgreSQL in <c>WebWizardTests</c>, which uses the real repository.
    /// </summary>
    public Task<DeviceLookupResult> LookupExactAsync(
        string identifier, DateOnly today, CancellationToken cancellationToken = default)
    {
        LookupCallCount++;
        LookupDates.Add(today);
        return Task.FromResult(LookupResult ?? new DeviceLookupResult { MatchScore = 0d });
    }

    public Task<bool> HasReturnInProgressAsync(
        Guid deviceId,
        Guid? excludingRequestId = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ReturnInProgressByDevice.TryGetValue(deviceId, out var inProgress) && inProgress);
}

internal sealed class RecordingCustomerNotifier : ICustomerNotifier
{
    public List<CustomerNotification> Sent { get; } = [];

    public int Calls { get; private set; }

    public Exception? Failure { get; set; }

    public Task NotifyAsync(CustomerNotification notification, CancellationToken cancellationToken)
    {
        Calls++;

        if (Failure is not null)
        {
            throw Failure;
        }

        Sent.Add(notification);
        return Task.CompletedTask;
    }
}

/// <summary>Records what the workflow and operator service stored in the outbox, keyed as the real one is.</summary>
internal sealed class RecordingNotificationOutbox : INotificationOutbox
{
    public List<(string Key, CustomerNotification Notification)> Enqueued { get; } = [];

    public Exception? Failure { get; set; }

    public Task<bool> EnqueueAsync(
        CustomerNotification notification,
        string dedupeKey,
        CancellationToken cancellationToken,
        Guid? customerId = null)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        if (Enqueued.Any(entry => entry.Key == dedupeKey))
        {
            return Task.FromResult(false);
        }

        Enqueued.Add((dedupeKey, notification));
        return Task.FromResult(true);
    }
}

internal sealed class FakeCustomerRepository : ICustomerRepository
{
    public List<Address> Addresses { get; } = [];

    public AddressResolution? Resolution { get; set; }

    public Customer? ById { get; set; }

    /// <summary>What <see cref="SearchAsync"/> returns, whatever was asked for.</summary>
    public List<Customer> SearchResults { get; } = [];

    public int SearchCalls { get; private set; }

    /// <summary>How many times a tool asked for the record itself, whatever the answer was.</summary>
    public int GetByIdCalls { get; private set; }

    public Task<Customer?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        GetByIdCalls++;
        return Task.FromResult(ById);
    }

    public Task<CustomerName?> GetNameAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(ById is null
            ? null
            : new CustomerName(ById.FirstName, ById.LastName));

    public Task<IReadOnlyList<Customer>> SearchAsync(
        CustomerSearchQuery query, CancellationToken cancellationToken = default)
    {
        SearchCalls++;
        return Task.FromResult<IReadOnlyList<Customer>>(SearchResults);
    }

    public Task<AddressResolution?> ResolveAddressAsync(
        Guid customerId, string? freeTextAddress, CancellationToken cancellationToken = default) =>
        Task.FromResult(Resolution);
}

/// <summary>Records what the tools handed to the audit sink, in order.</summary>
internal sealed class FakeToolAuditSink : IToolAuditSink
{
    public List<ToolCallRecord> Records { get; } = [];

    public Task RecordAsync(ToolCallRecord record, CancellationToken cancellationToken)
    {
        Records.Add(record);
        return Task.CompletedTask;
    }
}

internal sealed class FakeRmaRepository : IRmaRepository
{
    public List<RmaRequest> Requests { get; } = [];

    public Task AddAsync(RmaRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        return Task.CompletedTask;
    }

    public Task<RmaRequest?> GetByNumberAsync(
        string rmaNumber, CancellationToken cancellationToken = default) =>
        Task.FromResult(Requests.FirstOrDefault(r => r.RmaNumber == rmaNumber));

    public Task<RmaRequest?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Requests.FirstOrDefault(r => r.Id == id));

    public Task<IReadOnlyList<RmaRequest>> GetForCustomerAsync(
        Guid customerId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RmaRequest>>(
            Requests.Where(r => r.CustomerId == customerId).ToList());

    public Task<IReadOnlyList<RmaRequest>> GetOpenForDeviceAsync(
        Guid deviceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RmaRequest>>([]);

    public Task<string> NextRmaNumberAsync(DateOnly on, CancellationToken cancellationToken = default) =>
        Task.FromResult($"RMA-{on.Year}-99999");

    public Task<IReadOnlyList<RmaRequest>> StalePaymentAuthorisationsAsync(
        DateTimeOffset unchangedSince, int take, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RmaRequest>>(
            Requests
                .Where(r => r.PaymentTransactionId is not null && r.UpdatedAtUtc <= unchangedSince)
                .Take(take)
                .ToList());

    public Task<IReadOnlyList<RmaRequest>> PaymentTransactionsAsync(
        int? take, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RmaRequest>>(
            Requests
                .Where(r => r.PaymentTransactionId is not null)
                .OrderBy(r => r.UpdatedAtUtc)
                .ThenBy(r => r.Id)
                .Take(take ?? int.MaxValue)
                .ToList());

    /// <summary>
    /// Whether the guarded transition commits. Defaults to true: the in-memory repository hands out the
    /// only copy of each return, so there is no second writer for the guard to lose to. Set it false to
    /// be the second writer, which is the one branch of the money transitions a repository fake can
    /// reach and a live row race is otherwise needed to produce.
    /// </summary>
    public bool GuardedTransitionCommits { get; set; } = true;

    /// <summary>
    /// Runs the transition when <see cref="GuardedTransitionCommits"/> allows it, and reports the
    /// refusal without running it otherwise — the contract the service relies on to promise that no
    /// money moved.
    /// </summary>
    public async Task<bool> TryRunGuardedAsync(
        RmaRequest request, Func<Task> transition, CancellationToken cancellationToken = default)
    {
        if (!GuardedTransitionCommits)
        {
            return false;
        }

        await transition();
        return true;
    }
}

/// <summary>A recogniser that proposes canned names, for the model half of the name pass.</summary>
internal sealed class StubNameRecognizer(params string[] names) : INameRecognizer
{
    public List<IReadOnlyList<string>> Seen { get; } = [];

    public Exception? Throw { get; init; }

    public string ProviderName => "stub-name-pass";

    public Task<IReadOnlyList<string>> FindNamesAsync(
        IReadOnlyList<string> redactedTexts, CancellationToken cancellationToken = default)
    {
        Seen.Add(redactedTexts);

        return Throw is not null
            ? Task.FromException<IReadOnlyList<string>>(Throw)
            : Task.FromResult<IReadOnlyList<string>>(names);
    }
}

/// <summary>A stub model that returns a canned completion, for pipeline tests.</summary>
internal sealed class StubChatModel : IChatModel
{
    private readonly ChatCompletion? _result;
    private readonly Exception? _throw;

    public StubChatModel(ChatCompletion result) => _result = result;

    public StubChatModel(Exception toThrow) => _throw = toThrow;

    public List<ChatRequest> Requests { get; } = [];

    public string ProviderName => "stub";

    public Task<ChatCompletion> CompleteAsync(
        ChatRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);

        if (_throw is not null)
        {
            return Task.FromException<ChatCompletion>(_throw);
        }

        // The two constructors are alternatives. If neither branch applies the stub was wired
        // up wrongly, and failing loudly beats returning a fabricated completion.
        return _result is null
            ? Task.FromException<ChatCompletion>(
                new InvalidOperationException("StubChatModel has neither a result nor a throw."))
            : Task.FromResult(_result);
    }
}

/// <summary>A frozen clock, so date-sensitive policy decisions are reproducible.</summary>
internal sealed class FakeClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = now;

    public DateOnly Today => DateOnly.FromDateTime(UtcNow.UtcDateTime);
}

/// <summary>
/// The caller a stdio launch has: no request, no token, one named local agent. Used where a test
/// builds a component directly instead of going through the host that registers the real one.
/// </summary>
internal sealed class StdioCallerIdentity : AIEnabledRma.Mcp.ICallerIdentity
{
    public string Describe() => AIEnabledRma.Mcp.ToolCallGuard.CallerName;

    // stdio has no token, so it has no grant to unmask.
    public bool IsSupportCaller => false;
}

/// <summary>A caller holding the support grant, for the one tool that asks for it.</summary>
internal sealed class SupportCallerIdentity : AIEnabledRma.Mcp.ICallerIdentity
{
    public string Describe() => "support-agent:support-1";

    public bool IsSupportCaller => true;
}

internal sealed class FakePaymentGateway : IPaymentGateway
{
    public string ProviderName => "fake";

    public bool PaymentRequired { get; set; }

    public Result<PaymentReceipt> AuthorizeResult { get; set; }

    public List<PaymentAuthorizationRequest> Authorizations { get; } = [];

    public List<PaymentRequestContext> RequiredChecks { get; } = [];

    /// <summary>Every authorisation the service asked this provider to capture, in order.</summary>
    public List<string> Captures { get; } = [];

    /// <summary>Every authorisation the service asked this provider to release, in order.</summary>
    public List<string> Voids { get; } = [];

    /// <summary>
    /// What a capture answers, when the test needs the provider to refuse one. Left null the double
    /// accepts, which is what every other test expects of it.
    /// </summary>
    public Result<PaymentReceipt>? CaptureResult { get; set; }

    /// <summary>What a release answers, when the test needs the provider to refuse one.</summary>
    public Result? VoidResult { get; set; }

    public Task<bool> IsPaymentRequiredAsync(
        PaymentRequestContext context, CancellationToken cancellationToken = default)
    {
        RequiredChecks.Add(context);
        return Task.FromResult(PaymentRequired);
    }

    public Task<Result<PaymentReceipt>> AuthorizeAsync(
        PaymentAuthorizationRequest request, CancellationToken cancellationToken = default)
    {
        Authorizations.Add(request);
        return Task.FromResult(AuthorizeResult);
    }

    public Task<Result<PaymentReceipt>> CaptureAsync(
        string authorizationId, CancellationToken cancellationToken = default)
    {
        Captures.Add(authorizationId);

        if (CaptureResult is { } refused)
        {
            return Task.FromResult(refused);
        }

        return Task.FromResult<Result<PaymentReceipt>>(
            Result<PaymentReceipt>.Success(
                new PaymentReceipt
                {
                    TransactionId = "cap_" + authorizationId,
                    Purpose = PaymentPurpose.Deposit,
                    Amount = default,
                    Status = PaymentStatus.Captured,
                }));
    }

    public Task<Result> VoidAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        Voids.Add(authorizationId);

        return Task.FromResult(VoidResult ?? Result.Success());
    }

    /// <summary>What this double's provider would answer a reconciliation run with.</summary>
    public Dictionary<string, PaymentReceipt> ProviderState { get; } = new(StringComparer.Ordinal);

    public Task<Result<PaymentReceipt>> GetAsync(
        string transactionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(ProviderState.TryGetValue(transactionId, out var receipt)
            ? Result<PaymentReceipt>.Success(receipt)
            : Result<PaymentReceipt>.Failure("unknown_authorization", "That authorisation could not be found."));
}

/// <summary>Forces a specific decision, so workflow tests can exercise paths the real policy
/// would need contrived fixtures to reach.</summary>
internal sealed class StubEligibilityService(RmaEligibilityDecision decision) : IEligibilityService
{
    public RmaEligibilityDecision Decision { get; set; } = decision;

    public int CallCount { get; private set; }

    public RmaEligibilityDecision Evaluate(RmaPolicyRequest request)
    {
        CallCount++;
        return Decision;
    }
}
