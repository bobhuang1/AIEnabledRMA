using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Configuration;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Mcp.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace AIEnabledRma.Mcp;

/// <summary>
/// Everything the tools need, registered once for both transports. The transport itself is the only
/// thing the two hosts decide differently, so a tool cannot end up covered on one and not the other.
/// </summary>
public static class McpServices
{
    /// <remarks>
    /// The Production configuration rule runs here, at registration, and takes the environment as a
    /// parameter for the same reason the tools are registered here: the stdio entry point and the HTTP
    /// host each build their own Program, and a check added to one of them is a check the other does
    /// not have. A host left on a development database password refuses to be constructed at all,
    /// rather than starting and failing at its first query.
    /// </remarks>
    /// <param name="http">
    /// The HTTP transport's options when there is one. Its support scope is the grant the unmask
    /// tool checks; stdio passes nothing, and nobody on stdio may unmask.
    /// </param>
    public static IServiceCollection AddRmaMcpServices(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        McpHttpOptions? http = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        // The callers know the environment before the services exist, so the refusal happens while
        // the host is being composed and cannot be skipped by a transport that forgets to start a
        // hosted service.
        if (environment.IsProduction())
        {
            // No model-provider check: the tool server's tools evaluate stored data and policy and
            // never call a chat model, so it has no Ai section to configure.
            ProductionConfiguration.EnsureSafe(configuration, checkAiProvider: false);
        }

        // Keyed audit fingerprints (plan S4). Resolved now so Production without a key refuses to
        // start while the host is being composed, on both transports.
        services.AddSingleton(AuditArgumentHasher.FromConfiguration(
            configuration[AuditArgumentHasher.ConfigurationKey],
            environment));

        services.AddRmaDbContext(configuration);
        services.AddRmaData(configuration);

        // Every tool call is audited and counted against the caller's per-minute budget at one
        // choke point (the tools/call filter), so a tool added later is covered without being
        // wrapped. The customer tools additionally cap customer lookups per caller per day.
        services.AddSingleton(TimeProvider.System);

        // Warranty is a question about a date, and the wizard answers it from IClock. The tools read
        // the same seam rather than the wall clock, so the demo's fixed date and a test's clock move
        // both hosts together instead of leaving them a day apart on the same unit.
        services.AddSingleton<IClock, SystemClock>();
        services.AddOptions<McpBudgetOptions>()
            .Bind(configuration.GetSection(McpBudgetOptions.SectionName));

        // The counter is in PostgreSQL, not in this process: two replicas of the HTTP transport
        // would otherwise each hand out the full allowance, and the limit would multiply by the
        // replica count while every replica looked compliant. Both transports use the same meter,
        // so stdio and HTTP cannot disagree about what a caller has spent.
        services.AddSingleton<ICallMeter, PostgresCallMeter>();
        services.AddSingleton<CallBudget>();
        services.AddScoped<IToolAuditSink, EfToolAuditSink>();
        services.AddToolCallGuard(http?.SupportScope);

        // Registered explicitly as well as through WithToolsFromAssembly: these classes take scoped
        // dependencies (the DbContext through their repositories), so how the SDK activates them is
        // not something to leave to a convention.
        services.AddScoped<DeviceLookupTools>();
        services.AddScoped<CustomerLookupTools>();
        services.AddScoped<PolicyTools>();

        return services;
    }
}
