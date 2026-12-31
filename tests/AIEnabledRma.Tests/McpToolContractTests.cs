using System.Text.Json;
using System.Threading.Channels;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Catalog;
using AIEnabledRma.Domain.Customers;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Domain.Rules;
using AIEnabledRma.Mcp;
using AIEnabledRma.Mcp.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AIEnabledRma.Tests;

/// <summary>
/// The MCP tools are a published contract: an agent chooses a tool by its name, reads its
/// description, and fills the arguments its input schema declares. This pins that contract through
/// the real server pipeline, so a renamed tool, a dropped argument, a changed type or a missing
/// refusal is caught here rather than by the agent that could no longer call it.
/// </summary>
public sealed class McpToolContractTests
{
    private static readonly DateOnly Today = new(2026, 9, 29);

    private sealed record ToolContract(
        string Name,
        string Title,
        string DescriptionFragment,
        string[] Required,
        Dictionary<string, string> Properties);

    private static readonly ToolContract[] Contracts =
    [
        new(
            "find_customer",
            "Find a masked customer by name, or by exact email or phone",
            "Every field in the response is masked",
            [],
            new() { ["name"] = "null|string", ["email"] = "null|string", ["phoneNumber"] = "null|string", ["take"] = "integer" }),
        new(
            "reveal_customer_contact",
            "Reveal a customer's full contact record (authenticated support role only)",
            "Refused unless the caller's token carries the support scope",
            ["customerId"],
            new() { ["customerId"] = "string", ["reason"] = "null|string" }),
        new(
            "get_customer_addresses",
            "List a customer's masked addresses",
            "Each address is masked to its label, a partial postcode and the country",
            ["customerId"],
            new() { ["customerId"] = "string" }),
        new(
            "get_customer_returns",
            "List a customer's returns",
            "Contains no contact details",
            ["customerId"],
            new() { ["customerId"] = "string", ["take"] = "integer" }),
        new(
            "resolve_shipping_address",
            "Resolve a typed address against saved addresses",
            "Returns the best match with its actual match score",
            ["customerId", "freeTextAddress"],
            new() { ["customerId"] = "string", ["freeTextAddress"] = "string", ["minimumScore"] = "number" }),
        new(
            "find_device",
            "Find a device by any identifier",
            "Returns the unit together with the warranty that governs it today",
            ["identifier"],
            new() { ["identifier"] = "string", ["includeUnitsWithOpenReturns"] = "boolean" }),
        new(
            "search_devices",
            "Search devices by product",
            "Narrow results are returned best-first",
            [],
            new() { ["productName"] = "null|string", ["model"] = "null|string", ["sku"] = "null|string", ["take"] = "integer" }),
        new(
            "get_open_returns_for_device",
            "Get open returns for a device",
            "List the in-progress returns for a device",
            ["deviceId"],
            new() { ["deviceId"] = "string" }),
        new(
            "check_warranty_coverage",
            "Check warranty coverage for a device",
            "This is an evaluation, not an approval",
            ["identifier", "today"],
            new()
            {
                ["identifier"] = "string",
                ["today"] = "string",
                ["problemDescription"] = "null|string",
                ["regionCode"] = "null|string",
                ["proofOfPurchaseOnFile"] = "boolean|null",
                ["hasOpenReturn"] = "boolean|null",
            }),
        new(
            "get_fee_quote",
            "Quote the repair price for a device",
            "The quote is informational; no charge is made by calling it",
            ["identifier", "today"],
            new() { ["identifier"] = "string", ["today"] = "string" }),
    ];

    private sealed class LoopbackTransport(Channel<JsonRpcMessage> inbox) : ITransport, IAsyncDisposable
    {
        public LoopbackTransport Peer { get; set; } = null!;

        public string SessionId => "loopback";

        public ChannelReader<JsonRpcMessage> MessageReader => inbox.Reader;

        public ValueTask DisposeAsync()
        {
            inbox.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken) =>
            await Peer.WriteAsync(message, cancellationToken);

        public Task WriteAsync(JsonRpcMessage message, CancellationToken cancellationToken) =>
            inbox.Writer.WriteAsync(message, cancellationToken).AsTask();
    }

    private sealed class LoopbackClientTransport(ITransport transport) : IClientTransport
    {
        public string Name => "loopback";

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken) =>
            Task.FromResult(transport);
    }

    private sealed record Harness(
        McpClient Client,
        FakeToolAuditSink Audit,
        FakeDeviceRepository Devices,
        FakeCustomerRepository Customers,
        FakeRmaRepository Rmas);

    private static RmaPolicyOptions DefaultPolicy() => new()
    {
        GracePeriodDays = 30,
        DefaultRepairFee = 99m,
        RepairPrices =
        [
            new ProductRepairPrice { Sku = "AX-200", RepairFee = 149m },
        ],
        Tiers =
        [
            new WarrantyTierPolicy { Name = "standard", IsCovered = true, TurnaroundBusinessDays = 10 },
            new WarrantyTierPolicy { Name = "no-service", IsCovered = false, TurnaroundBusinessDays = 21 },
        ],
    };

    /// <summary>
    /// Every tool registered by the server, reached through the real MCP request pipeline
    /// (including the guard filter) over in-memory channels, with no process or network.
    /// </summary>
    private static async Task<Harness> StartAsync(ICallerIdentity? caller = null)
    {
        var audit = new FakeToolAuditSink();
        var devices = new FakeDeviceRepository();
        var customers = new FakeCustomerRepository();
        var rmas = new FakeRmaRepository();
        var identity = caller ?? new StdioCallerIdentity();
        var policy = DefaultPolicy();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new McpBudgetOptions()));
        services.AddSingleton<ICallMeter>(new InMemoryCallMeter());
        services.AddSingleton<CallBudget>();
        services.AddScoped<IToolAuditSink>(_ => audit);
        services.AddSingleton<IDeviceRepository>(devices);
        services.AddSingleton<ICustomerRepository>(customers);
        services.AddSingleton<IRmaRepository>(rmas);
        services.AddSingleton<IEligibilityService>(new RmaPolicyEvaluator(Options.Create(policy)));
        services.AddSingleton(Options.Create(policy));
        services.AddSingleton<IClock>(new FakeClock(new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero)));
        services.AddScoped<DeviceLookupTools>();
        services.AddScoped<CustomerLookupTools>();
        services.AddScoped<PolicyTools>();

        services.AddMcpServer()
            .WithTools<DeviceLookupTools>()
            .WithTools<CustomerLookupTools>()
            .WithTools<PolicyTools>();
        services.AddToolCallGuard();
        // Registered after the guard: the guard's default identity reads the HTTP request, and
        // this harness has no request. The test caller is the one the tools must see.
        services.AddSingleton(identity);

        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;

        var toServer = Channel.CreateUnbounded<JsonRpcMessage>();
        var toClient = Channel.CreateUnbounded<JsonRpcMessage>();
        var serverSide = new LoopbackTransport(toServer);
        var clientSide = new LoopbackTransport(toClient);
        serverSide.Peer = clientSide;
        clientSide.Peer = serverSide;

        var server = McpServer.Create(serverSide, options, NullLoggerFactory.Instance, provider);
        _ = server.RunAsync(TestContext.Current.CancellationToken);

        var client = await McpClient.CreateAsync(
            new LoopbackClientTransport(clientSide),
            loggerFactory: NullLoggerFactory.Instance,
            cancellationToken: TestContext.Current.CancellationToken);

        return new Harness(client, audit, devices, customers, rmas);
    }

    private static async Task<McpClientTool> ToolAsync(McpClient client, string name) =>
        (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken))
        .Single(t => t.Name == name);

    private static async Task<CallToolResult> CallAsync(McpClientTool tool, Dictionary<string, object?> arguments) =>
        await tool.CallAsync(
            arguments,
            progress: null,
            options: null,
            cancellationToken: TestContext.Current.CancellationToken);

    private static JsonElement Json(CallToolResult result)
    {
        Assert.NotEqual(true, result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string ErrorText(CallToolResult result)
    {
        Assert.True(result.IsError);
        return Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
    }

    private static string SchemaType(JsonElement property)
    {
        if (property.TryGetProperty("type", out var type))
        {
            return type.ValueKind switch
            {
                JsonValueKind.String => type.GetString()!,
                JsonValueKind.Array => string.Join("|", type.EnumerateArray().Select(e => e.GetString()).Order()),
                _ => type.GetRawText(),
            };
        }

        return property.GetRawText();
    }

    private static string[] RequiredOf(JsonElement schema) =>
        schema.TryGetProperty("required", out var required)
            ? required.EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal).ToArray()
            : [];

    /// <summary>
    /// The tool list is the contract a model reads before it calls anything: every tool has one
    /// unique name, a title, a description, and a closed input schema with the arguments and types
    /// its method takes. A tool added without updating this table fails here on purpose.
    /// </summary>
    [Fact]
    public async Task Every_tool_exposes_the_name_title_description_and_input_schema_of_the_contract()
    {
        var harness = await StartAsync();
        var listed = await harness.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var byName = listed.ToDictionary(tool => tool.Name, StringComparer.Ordinal);

        Assert.Equal(Contracts.Length, listed.Count);
        Assert.Equal(
            Contracts.Select(c => c.Name).Order(StringComparer.Ordinal),
            byName.Keys.Order(StringComparer.Ordinal));

        foreach (var contract in Contracts)
        {
            var tool = byName[contract.Name];
            var protocol = tool.ProtocolTool;

            Assert.Equal(contract.Title, protocol.Title);
            Assert.False(string.IsNullOrWhiteSpace(protocol.Description));
            Assert.Contains(contract.DescriptionFragment, protocol.Description, StringComparison.Ordinal);
            Assert.True(
                protocol.InputSchema.ValueKind == JsonValueKind.Object,
                $"{contract.Name} has no object input schema.");
            Assert.Equal("object", SchemaType(protocol.InputSchema));

            var properties = protocol.InputSchema.GetProperty("properties");
            Assert.Equal(
                contract.Properties.Keys.Order(StringComparer.Ordinal),
                properties.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            Assert.DoesNotContain("cancellationToken", properties.EnumerateObject().Select(p => p.Name));

            foreach (var (name, expectedType) in contract.Properties)
            {
                Assert.Equal(
                    expectedType,
                    SchemaType(properties.GetProperty(name)));
            }

            Assert.Equal(
                contract.Required.Order(StringComparer.Ordinal).ToArray(),
                RequiredOf(protocol.InputSchema));
        }
    }

    /// <summary>
    /// A missing required argument is refused by the protocol layer before the tool body runs:
    /// the caller gets an error result, the tool does not query, and the guard still records the
    /// refusal in the audit trail.
    /// </summary>
    [Fact]
    public async Task A_missing_required_argument_is_refused_before_the_tool_runs_and_is_audited()
    {
        var harness = await StartAsync();
        var reveal = await ToolAsync(harness.Client, "reveal_customer_contact");
        var coverage = await ToolAsync(harness.Client, "check_warranty_coverage");

        var missingCustomerId = await CallAsync(reveal, new Dictionary<string, object?>
        {
            ["reason"] = "customer called to correct their phone number",
        });
        var missingToday = await CallAsync(coverage, new Dictionary<string, object?>
        {
            ["identifier"] = "AX-1001",
        });

        Assert.False(string.IsNullOrWhiteSpace(ErrorText(missingCustomerId)));
        Assert.False(string.IsNullOrWhiteSpace(ErrorText(missingToday)));
        Assert.Equal(0, harness.Customers.GetByIdCalls);
        Assert.Equal(0, harness.Devices.LookupCallCount);

        Assert.Equal(2, harness.Audit.Records.Count);
        Assert.All(harness.Audit.Records, row => Assert.True(row.Refused));
        Assert.Equal(
            ["reveal_customer_contact", "check_warranty_coverage"],
            harness.Audit.Records.Select(row => row.Tool));
    }

    [Fact]
    public async Task A_malformed_date_is_returned_as_a_validation_error_and_no_lookup_runs()
    {
        var harness = await StartAsync();
        var tool = await ToolAsync(harness.Client, "check_warranty_coverage");

        var result = await CallAsync(tool, new Dictionary<string, object?>
        {
            ["identifier"] = "AX-1001",
            ["today"] = "not-a-date",
        });

        var body = Json(result);
        Assert.False(body.GetProperty("valid").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("validationError").GetString()));
        Assert.False(body.GetProperty("allowsRmaCreation").GetBoolean());
        Assert.Equal(0, harness.Devices.LookupCallCount);
    }

    [Fact]
    public async Task Find_customer_returns_the_masked_search_shape_and_refuses_an_unfiltered_search()
    {
        var harness = await StartAsync();
        var customer = TestData.Customer(first: "Josephine", last: "Smith", email: "josephine.smith@example.com");
        harness.Customers.SearchResults.Add(customer);
        var tool = await ToolAsync(harness.Client, "find_customer");

        var found = Json(await CallAsync(tool, new Dictionary<string, object?>
        {
            ["name"] = "josephine",
        }));

        Assert.Equal(1, found.GetProperty("matchCount").GetInt32());
        Assert.False(found.GetProperty("requiresConfirmation").GetBoolean());
        var match = Assert.Single(found.GetProperty("customers").EnumerateArray());
        Assert.Equal("Josephine S.", match.GetProperty("maskedName").GetString());
        Assert.DoesNotContain("josephine.smith@example.com", found.GetRawText(), StringComparison.OrdinalIgnoreCase);

        // No filter is a refusal carried in the result shape, not an error and not an empty match
        // that reads like "this customer does not exist".
        var unfiltered = Json(await CallAsync(tool, new Dictionary<string, object?>()));
        Assert.Equal(0, unfiltered.GetProperty("matchCount").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(unfiltered.GetProperty("refusalReason").GetString()));
        Assert.Empty(unfiltered.GetProperty("customers").EnumerateArray());
    }

    [Fact]
    public async Task Reveal_customer_contact_refuses_without_the_support_grant_and_returns_the_record_shape_with_it()
    {
        var harness = await StartAsync();
        var customer = TestData.Customer(first: "Josephine", last: "Smith", email: "josephine.smith@example.com");
        customer.Addresses.Add(TestData.Address(customerId: customer.Id));
        harness.Customers.ById = customer;
        var tool = await ToolAsync(harness.Client, "reveal_customer_contact");

        var refused = Json(await CallAsync(tool, new Dictionary<string, object?>
        {
            ["customerId"] = customer.Id.ToString(),
            ["reason"] = "customer called to correct their phone number",
        }));

        Assert.Equal(customer.Id, refused.GetProperty("customerId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(refused.GetProperty("refusalReason").GetString()));
        Assert.Empty(refused.GetProperty("addresses").EnumerateArray());
        Assert.Equal(0, harness.Customers.GetByIdCalls);

        var supportHarness = await StartAsync(new SupportCallerIdentity());
        supportHarness.Customers.ById = customer;
        var supportTool = await ToolAsync(supportHarness.Client, "reveal_customer_contact");

        var revealed = Json(await CallAsync(supportTool, new Dictionary<string, object?>
        {
            ["customerId"] = customer.Id.ToString(),
            ["reason"] = "customer called to correct their phone number",
        }));

        Assert.Equal("Josephine Smith", revealed.GetProperty("fullName").GetString());
        Assert.Equal("josephine.smith@example.com", revealed.GetProperty("email").GetString());
        Assert.Single(revealed.GetProperty("addresses").EnumerateArray());
    }

    [Fact]
    public async Task Customer_address_returns_and_shipping_resolution_expose_their_contract_shapes()
    {
        var harness = await StartAsync();
        var customer = TestData.Customer(first: "Josephine", last: "Smith");
        customer.Addresses.Add(TestData.Address(label: "Home", customerId: customer.Id));
        harness.Customers.ById = customer;
        harness.Customers.Resolution = new AddressResolution
        {
            Address = customer.Addresses.First(),
            Score = 0.83,
        };

        var addresses = Json(await CallAsync(
            await ToolAsync(harness.Client, "get_customer_addresses"),
            new Dictionary<string, object?> { ["customerId"] = customer.Id.ToString() }));
        Assert.Equal(customer.Id, addresses.GetProperty("customerId").GetGuid());
        Assert.Equal(1, addresses.GetProperty("count").GetInt32());
        var masked = Assert.Single(addresses.GetProperty("addresses").EnumerateArray());
        Assert.Equal("Home", masked.GetProperty("label").GetString());
        Assert.StartsWith("•••", masked.GetProperty("masked").GetString());

        var returns = Json(await CallAsync(
            await ToolAsync(harness.Client, "get_customer_returns"),
            new Dictionary<string, object?> { ["customerId"] = customer.Id.ToString() }));
        Assert.Equal(customer.Id, returns.GetProperty("customerId").GetGuid());
        Assert.Equal(0, returns.GetProperty("count").GetInt32());
        Assert.Equal(0, returns.GetProperty("totalCount").GetInt32());
        Assert.Empty(returns.GetProperty("returns").EnumerateArray());

        var resolved = Json(await CallAsync(
            await ToolAsync(harness.Client, "resolve_shipping_address"),
            new Dictionary<string, object?>
            {
                ["customerId"] = customer.Id.ToString(),
                ["freeTextAddress"] = "1 Infinite Loop",
            }));
        Assert.True(resolved.GetProperty("resolved").GetBoolean());
        Assert.Equal(0.83, resolved.GetProperty("matchScore").GetDouble(), 3);
        Assert.False(resolved.GetProperty("isFallback").GetBoolean());
        Assert.StartsWith("•••", resolved.GetProperty("address").GetProperty("masked").GetString());

        // A blank typed address is a refused call, not a resolution against the default.
        var blank = await CallAsync(
            await ToolAsync(harness.Client, "resolve_shipping_address"),
            new Dictionary<string, object?>
            {
                ["customerId"] = customer.Id.ToString(),
                ["freeTextAddress"] = "   ",
            });
        Assert.False(string.IsNullOrWhiteSpace(ErrorText(blank)));
    }

    [Fact]
    public async Task Device_tools_return_their_contract_shapes_and_refuse_a_blank_identifier()
    {
        var harness = await StartAsync();
        var device = TestData.Device(serial: "AX-1001", end: Today.AddMonths(3));
        device.Product = new Product { Id = Guid.NewGuid(), Sku = "AX-200", Name = "AX-200 Terminal" };
        harness.Devices.Devices.Add(device);
        harness.Devices.LookupResult = new DeviceLookupResult
        {
            Device = device,
            GoverningWarranty = device.Warranties.First(),
            IsInWarranty = true,
            MatchedOn = "serial",
            MatchScore = 1d,
        };

        var found = Json(await CallAsync(
            await ToolAsync(harness.Client, "find_device"),
            new Dictionary<string, object?> { ["identifier"] = "AX-1001" }));
        Assert.True(found.GetProperty("found").GetBoolean());
        Assert.False(found.GetProperty("suppressed").GetBoolean());
        Assert.Equal("AX-1001", found.GetProperty("device").GetProperty("serialNumber").GetString());
        Assert.Equal("standard", found.GetProperty("warranty").GetProperty("tier").GetString());
        Assert.True(found.GetProperty("isInWarranty").GetBoolean());

        var search = Json(await CallAsync(
            await ToolAsync(harness.Client, "search_devices"),
            new Dictionary<string, object?> { ["productName"] = "terminal" }));
        Assert.Equal(1, search.GetProperty("matchCount").GetInt32());
        Assert.Single(search.GetProperty("devices").EnumerateArray());

        var openReturns = Json(await CallAsync(
            await ToolAsync(harness.Client, "get_open_returns_for_device"),
            new Dictionary<string, object?> { ["deviceId"] = device.Id.ToString() }));
        Assert.Equal(device.Id, openReturns.GetProperty("deviceId").GetGuid());
        Assert.Equal(0, openReturns.GetProperty("count").GetInt32());
        Assert.Empty(openReturns.GetProperty("returns").EnumerateArray());

        var blank = await CallAsync(
            await ToolAsync(harness.Client, "find_device"),
            new Dictionary<string, object?> { ["identifier"] = "   " });
        Assert.False(string.IsNullOrWhiteSpace(ErrorText(blank)));
    }

    [Fact]
    public async Task Policy_tools_return_their_contract_shapes_and_quote_the_configured_price()
    {
        var harness = await StartAsync();
        var device = TestData.Device(serial: "AX-1001", end: Today.AddMonths(3));
        device.Product = new Product { Id = Guid.NewGuid(), Sku = "AX-200", Name = "AX-200 Terminal" };
        harness.Devices.Devices.Add(device);
        harness.Devices.LookupResult = new DeviceLookupResult
        {
            Device = device,
            GoverningWarranty = device.Warranties.First(),
            IsInWarranty = true,
        };

        var coverage = Json(await CallAsync(
            await ToolAsync(harness.Client, "check_warranty_coverage"),
            new Dictionary<string, object?>
            {
                ["identifier"] = "AX-1001",
                ["today"] = "2026-09-29",
            }));
        Assert.True(coverage.GetProperty("valid").GetBoolean());
        Assert.True(coverage.GetProperty("identified").GetBoolean());
        Assert.Equal(device.Id, coverage.GetProperty("deviceId").GetGuid());
        Assert.Equal("AX-1001", coverage.GetProperty("serialNumber").GetString());
        Assert.True(coverage.GetProperty("allowsRmaCreation").GetBoolean());
        Assert.True(coverage.TryGetProperty("matchedRuleIds", out _));
        Assert.False(string.IsNullOrWhiteSpace(coverage.GetProperty("note").GetString()));

        var quote = Json(await CallAsync(
            await ToolAsync(harness.Client, "get_fee_quote"),
            new Dictionary<string, object?>
            {
                ["identifier"] = "AX-1001",
                ["today"] = "2026-09-29",
            }));
        Assert.True(quote.GetProperty("valid").GetBoolean());
        Assert.Equal("AX-200", quote.GetProperty("productSku").GetString());
        Assert.True(quote.GetProperty("planIsCovered").GetBoolean());
        Assert.Equal(149m, quote.GetProperty("repairFee").GetDecimal());
        Assert.Equal(0m, quote.GetProperty("depositAmount").GetDecimal());
        Assert.Equal("USD", quote.GetProperty("currencyCode").GetString());

        harness.Devices.LookupResult = null;
        var unknown = Json(await CallAsync(
            await ToolAsync(harness.Client, "get_fee_quote"),
            new Dictionary<string, object?>
            {
                ["identifier"] = "NO-SUCH-SERIAL",
                ["today"] = "2026-09-29",
            }));
        Assert.False(unknown.GetProperty("valid").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(unknown.GetProperty("validationError").GetString()));
    }
}
