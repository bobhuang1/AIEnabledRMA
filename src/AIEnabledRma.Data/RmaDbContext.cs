using System.Text.Json;
using AIEnabledRma.Domain.Catalog;
using AIEnabledRma.Domain.Customers;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Domain.Triage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AIEnabledRma.Data;

public sealed class RmaDbContext(DbContextOptions<RmaDbContext> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();

    public DbSet<Device> Devices => Set<Device>();

    public DbSet<DeviceAlternateIdentifier> DeviceAlternateIdentifiers => Set<DeviceAlternateIdentifier>();

    public DbSet<Warranty> Warranties => Set<Warranty>();

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<Address> Addresses => Set<Address>();

    public DbSet<RmaRequest> RmaRequests => Set<RmaRequest>();

    public DbSet<RmaLine> RmaLines => Set<RmaLine>();

    public DbSet<RmaExclusion> RmaExclusions => Set<RmaExclusion>();

    public DbSet<McpToolCall> McpToolCalls => Set<McpToolCall>();

    public DbSet<McpCallStamp> McpCallStamps => Set<McpCallStamp>();

    public DbSet<ReviewItem> ReviewItems => Set<ReviewItem>();

    public DbSet<OperatorAction> OperatorActions => Set<OperatorAction>();

    public DbSet<ProcessedWebhookEvent> WebhookEvents => Set<ProcessedWebhookEvent>();

    public DbSet<SweepRun> SweepRuns => Set<SweepRun>();

    public DbSet<TriageRefusal> TriageRefusals => Set<TriageRefusal>();

    public DbSet<WizardOffer> WizardOffers => Set<WizardOffer>();

    public DbSet<RateLimitWindow> RateLimitWindows => Set<RateLimitWindow>();

    public DbSet<NotificationOutboxMessage> NotificationOutbox => Set<NotificationOutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // snake_case naming is applied by UseSnakeCaseNamingConvention() on the options
        // builder (see RmaDbContextFactory and AddRmaDbContext), because it is a
        // DbContextOptionsBuilder extension rather than a ModelBuilder one. Both call sites
        // must set it, or the model and the hand-written trigram SQL in the migration will
        // disagree about column names.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(RmaDbContext).Assembly);
    }
}

public sealed class ProductConfiguration : IEntityTypeConfiguration<Product>
{
    public void Configure(EntityTypeBuilder<Product> builder)
    {
        builder.ToTable("products");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Sku).HasMaxLength(64).IsRequired();
        builder.Property(p => p.Name).HasMaxLength(256).IsRequired();
        builder.Property(p => p.Description).HasMaxLength(2000);
        builder.Property(p => p.Category).HasMaxLength(64);
        builder.Property(p => p.Model).HasMaxLength(64);

        // NOTE: the case-insensitive unique indexes (ux_products_sku_lower and
        // ux_devices_serial_upper) are created as raw SQL in the InitialSchema migration.
        // EF Core cannot translate lower()/upper() inside an index expression at design
        // time, so modelling them here is not possible. These plain indexes back the
        // case-sensitive equality path; the raw-SQL functional indexes enforce the real
        // constraint and are the ones the repositories actually query.
        builder.HasIndex(p => p.Sku).IsUnique().HasDatabaseName("ux_products_sku");

        builder.HasMany(p => p.Devices).WithOne(d => d.Product).HasForeignKey(d => d.ProductId);
    }
}

public sealed class DeviceConfiguration : IEntityTypeConfiguration<Device>
{
    public void Configure(EntityTypeBuilder<Device> builder)
    {
        builder.ToTable("devices");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.SerialNumber).HasMaxLength(64).IsRequired();
        builder.Property(d => d.MacAddress).HasMaxLength(32);
        builder.Property(d => d.Imei).HasMaxLength(32);
        builder.Property(d => d.HardwareRevision).HasMaxLength(32);
        builder.Property(d => d.FirmwareVersion).HasMaxLength(32);
        builder.Property(d => d.ReplacementForSerialNumber).HasMaxLength(64);

        // See the note on ProductConfiguration: the case-insensitive unique index for serial
        // numbers is raw SQL in the migration. This one is the case-sensitive path.
        builder.HasIndex(d => d.SerialNumber).IsUnique().HasDatabaseName("ux_devices_serial");

        builder.HasMany(d => d.AlternateIdentifiers)
            .WithOne(a => a.Device)
            .HasForeignKey(a => a.DeviceId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(d => d.Warranties)
            .WithOne(w => w.Device)
            .HasForeignKey(w => w.DeviceId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class DeviceAlternateIdentifierConfiguration
    : IEntityTypeConfiguration<DeviceAlternateIdentifier>
{
    public void Configure(EntityTypeBuilder<DeviceAlternateIdentifier> builder)
    {
        builder.ToTable("device_alternate_identifiers");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Identifier).HasMaxLength(128).IsRequired();
        builder.Property(a => a.Kind).HasConversion<int>();
        builder.HasIndex(a => a.Identifier).HasDatabaseName("ix_device_alt_identifier");
    }
}

public sealed class WarrantyConfiguration : IEntityTypeConfiguration<Warranty>
{
    public void Configure(EntityTypeBuilder<Warranty> builder)
    {
        builder.ToTable("warranties");
        builder.HasKey(w => w.Id);
        builder.Property(w => w.PlanName).HasMaxLength(128).IsRequired();
        builder.Property(w => w.Tier).HasMaxLength(64).IsRequired();
        builder.Property(w => w.StartDate).HasColumnType("date");
        builder.Property(w => w.EndDate).HasColumnType("date");
        builder.HasIndex(w => new { w.DeviceId, w.EndDate }).HasDatabaseName("ix_warranty_device_end");
    }
}

public sealed class CustomerConfiguration : IEntityTypeConfiguration<Customer>
{
    public void Configure(EntityTypeBuilder<Customer> builder)
    {
        builder.ToTable("customers");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.ExternalCustomerId).HasMaxLength(64);
        builder.Property(c => c.FirstName).HasMaxLength(128).IsRequired();
        builder.Property(c => c.MiddleName).HasMaxLength(128);
        builder.Property(c => c.LastName).HasMaxLength(128).IsRequired();
        builder.Property(c => c.CompanyName).HasMaxLength(256);
        builder.Property(c => c.Email).HasMaxLength(320).IsRequired();
        builder.Property(c => c.SecondaryEmail).HasMaxLength(320);
        builder.Property(c => c.PhoneNumber).HasMaxLength(64).IsRequired();
        builder.Property(c => c.PreferredLanguage).HasMaxLength(16);
        builder.Property(c => c.TaxId).HasMaxLength(64);

        builder.Ignore(c => c.FullName);

        builder.HasIndex(c => c.Email).HasDatabaseName("ix_customers_email");
        builder.HasIndex(c => c.ExternalCustomerId).HasDatabaseName("ix_customers_external_id");

        builder.HasMany(c => c.Addresses)
            .WithOne(a => a.Customer)
            .HasForeignKey(a => a.CustomerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class AddressConfiguration : IEntityTypeConfiguration<Address>
{
    public void Configure(EntityTypeBuilder<Address> builder)
    {
        builder.ToTable("addresses");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Label).HasMaxLength(64);
        builder.Property(a => a.Line1).HasMaxLength(256).IsRequired();
        builder.Property(a => a.Line2).HasMaxLength(256);
        builder.Property(a => a.Line3).HasMaxLength(256);
        builder.Property(a => a.City).HasMaxLength(128).IsRequired();
        builder.Property(a => a.StateOrProvince).HasMaxLength(128);
        builder.Property(a => a.PostalCode).HasMaxLength(32).IsRequired();
        builder.Property(a => a.CountryCode).HasMaxLength(2).IsFixedLength().IsRequired();
        builder.Property(a => a.PhoneNumber).HasMaxLength(64);
        builder.HasIndex(a => a.CustomerId).HasDatabaseName("ix_addresses_customer");
    }
}

public sealed class RmaRequestConfiguration : IEntityTypeConfiguration<RmaRequest>
{
    public void Configure(EntityTypeBuilder<RmaRequest> builder)
    {
        builder.ToTable("rma_requests");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.RmaNumber).HasMaxLength(32).IsRequired();
        builder.Property(r => r.Status).HasConversion<int>();
        builder.Property(r => r.Kind).HasConversion<int>();
        builder.Property(r => r.WarrantyTier).HasMaxLength(64);
        builder.Property(r => r.CurrencyCode).HasMaxLength(3).IsFixedLength();
        builder.Property(r => r.ShippingCharge).HasPrecision(18, 2);
        builder.Property(r => r.DepositAmount).HasPrecision(18, 2);
        builder.Property(r => r.PaymentTransactionId).HasMaxLength(128);
        builder.Property(r => r.EligibilityReason).HasMaxLength(64);
        builder.Property(r => r.CancellationReason).HasMaxLength(512);
        builder.Property(r => r.PolicyRuleTrace).HasMaxLength(2000);
        builder.Property(r => r.TroubleshootingSummary).HasMaxLength(2000);

        // The token is PostgreSQL's own xmin: the id of the transaction that last wrote the row.
        // Mapping it costs no column and no trigger, and it covers every writer of this table
        // rather than only the two the services happen to know about.
        builder.Property(r => r.RowVersion).IsRowVersion();

        builder.HasIndex(r => r.RmaNumber).IsUnique().HasDatabaseName("ux_rma_requests_number");
        builder.HasIndex(r => new { r.Status, r.CreatedAtUtc }).HasDatabaseName("ix_rma_status_created");

        builder.HasOne(r => r.Customer)
            .WithMany()
            .HasForeignKey(r => r.CustomerId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(r => r.ShipToAddress)
            .WithMany()
            .HasForeignKey(r => r.ShipToAddressId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasMany(r => r.Lines)
            .WithOne(l => l.RmaRequest)
            .HasForeignKey(l => l.RmaRequestId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class RmaLineConfiguration : IEntityTypeConfiguration<RmaLine>
{
    public void Configure(EntityTypeBuilder<RmaLine> builder)
    {
        builder.ToTable("rma_lines");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.ProblemCategoryCode).HasMaxLength(64);
        builder.Property(l => l.RequiresPayment).HasDefaultValue(false);
        builder.Property(l => l.ProblemDescription).HasMaxLength(4000).IsRequired();
        builder.Property(l => l.WhatCustomerTried).HasMaxLength(4000);
        builder.Property(l => l.RecommendedStepsJson).HasMaxLength(4000);
        builder.Property(l => l.TriageVerdict).HasMaxLength(64);
        builder.Property(l => l.TriageConfidence).HasPrecision(4, 3);
        builder.Property(l => l.TriageArticleIds).HasMaxLength(1000);

        builder.HasOne(l => l.Device)
            .WithMany()
            .HasForeignKey(l => l.DeviceId)
            .OnDelete(DeleteBehavior.Restrict);

        // A device may legitimately appear on more than one historical request, so this index
        // is not unique; the duplicate check is done against *open* statuses at query time.
        builder.HasIndex(l => l.DeviceId).HasDatabaseName("ix_rma_lines_device");
    }
}

public sealed class McpToolCallConfiguration : IEntityTypeConfiguration<McpToolCall>
{
    public void Configure(EntityTypeBuilder<McpToolCall> builder)
    {
        builder.ToTable("mcp_tool_calls");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Tool).HasMaxLength(64).IsRequired();
        builder.Property(c => c.Caller).HasMaxLength(128).IsRequired();
        builder.Property(c => c.ArgumentHashes).HasMaxLength(1000).IsRequired();

        // Optional, and wide enough for a sentence: only an unmasking call has one, and the guard
        // truncates to this width rather than letting a caller outgrow the column.
        builder.Property(c => c.Reason).HasMaxLength(500);

        // The HTTP request that made the call, when there was one; stdio rows leave it null.
        builder.Property(c => c.RequestId).HasMaxLength(64);

        // The audit trail is read by time and by tool, and an operator follows one request id
        // across both audit tables, so request_id has its own index.
        builder.HasIndex(c => c.AtUtc).HasDatabaseName("ix_mcp_tool_calls_at");
        builder.HasIndex(c => new { c.Tool, c.AtUtc }).HasDatabaseName("ix_mcp_tool_calls_tool_at");
        builder.HasIndex(c => c.RequestId).HasDatabaseName("ix_mcp_tool_calls_request_id");
    }
}

public sealed class McpCallStampConfiguration : IEntityTypeConfiguration<McpCallStamp>
{
    public void Configure(EntityTypeBuilder<McpCallStamp> builder)
    {
        builder.ToTable("mcp_call_stamps");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Caller).HasMaxLength(160).IsRequired();
        builder.Property(s => s.Kind).HasMaxLength(16).IsRequired();

        // Every read is "this caller's stamps of one kind inside the window", and every cleanup is
        // the same predicate with an older cutoff. One index answers both.
        builder.HasIndex(s => new { s.Caller, s.Kind, s.AtUtc })
            .HasDatabaseName("ix_mcp_call_stamps_caller_kind_at");
    }
}

public sealed class TriageRefusalConfiguration : IEntityTypeConfiguration<TriageRefusal>
{
    public void Configure(EntityTypeBuilder<TriageRefusal> builder)
    {
        builder.ToTable("triage_refusals");
        builder.HasKey(r => r.Id);

        // The guard's own wording, not a copy of its vocabulary: wide enough for today's longest
        // reason and for the next one without a migration.
        builder.Property(r => r.Reason).HasMaxLength(64).IsRequired();

        // Redacted, and bounded to a sentence: this is a report of what was asked, not a copy of
        // the customer's conversation.
        builder.Property(r => r.Statement).HasMaxLength(1000).IsRequired();

        // The Web request that produced the refusal, so the row joins that request's log lines.
        builder.Property(r => r.RequestId).HasMaxLength(64);

        // The report reads a window and ranks inside it, and retention deletes by the same column,
        // so time leads the index and the reason is the second key the ranking groups on.
        builder.HasIndex(r => r.AtUtc).HasDatabaseName("ix_triage_refusals_at");
        builder.HasIndex(r => new { r.Reason, r.AtUtc }).HasDatabaseName("ix_triage_refusals_reason_at");
        builder.HasIndex(r => r.RequestId).HasDatabaseName("ix_triage_refusals_request_id");
    }
}

public sealed class SweepRunConfiguration : IEntityTypeConfiguration<SweepRun>
{
    public void Configure(EntityTypeBuilder<SweepRun> builder)
    {
        builder.ToTable("sweep_runs");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Source).HasMaxLength(64).IsRequired();
        builder.Property(r => r.Detail).HasMaxLength(1000);

        // Every read is "the newest run of this sweep", and the queue's health is read on every
        // dashboard view: one index answers all of them.
        builder.HasIndex(r => new { r.Source, r.AtUtc }).HasDatabaseName("ix_sweep_runs_source_at");
    }
}

public sealed class RmaExclusionConfiguration : IEntityTypeConfiguration<RmaExclusion>
{
    public void Configure(EntityTypeBuilder<RmaExclusion> builder)
    {
        builder.ToTable("rma_exclusions");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.SerialNumber).HasMaxLength(64);
        builder.Property(e => e.MatchedOn).HasMaxLength(32);
        builder.Property(e => e.Eligibility).HasMaxLength(64).IsRequired();
        builder.Property(e => e.Reason).HasMaxLength(64).IsRequired();
        builder.Property(e => e.Explanation).HasMaxLength(2000);

        builder.HasOne(e => e.RmaRequest)
            .WithMany(r => r.Exclusions)
            .HasForeignKey(e => e.RmaRequestId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(e => e.Device)
            .WithMany()
            .HasForeignKey(e => e.DeviceId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(e => e.RmaRequestId).HasDatabaseName("ix_rma_exclusions_request");
    }
}

public sealed class ReviewItemConfiguration : IEntityTypeConfiguration<ReviewItem>
{
    public void Configure(EntityTypeBuilder<ReviewItem> builder)
    {
        builder.ToTable("review_items");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Source).HasMaxLength(64).IsRequired();
        builder.Property(r => r.Reason).HasMaxLength(128).IsRequired();
        builder.Property(r => r.Explanation).HasMaxLength(2000);
        builder.Property(r => r.Serials).HasMaxLength(1000);
        builder.Property(r => r.Status).HasMaxLength(16).IsRequired();

        // The two sums a payment mismatch is judged on, in the same shapes rma_requests uses for its
        // money: a numeric amount and a three-letter code. Nullable, because every other review item
        // has no money and an item filed before these columns existed must still load.
        builder.Property(r => r.ProviderAmount).HasPrecision(18, 2);
        builder.Property(r => r.ProviderCurrencyCode).HasMaxLength(3);
        builder.Property(r => r.ProviderId).HasMaxLength(128);
        builder.Property(r => r.ProviderState).HasMaxLength(32);
        builder.Property(r => r.ExpectedAmount).HasPrecision(18, 2);
        builder.Property(r => r.ExpectedCurrencyCode).HasMaxLength(3);
        builder.Property(r => r.ResolvedBy).HasMaxLength(256);
        builder.Property(r => r.Resolution).HasMaxLength(2000);

        // Same token, same reason as RmaRequest: the status guard reads the row and then writes it,
        // so two operators resolving one item both pass the guard. xmin costs no column and covers
        // every writer of the table, including one this service does not know about.
        builder.Property(r => r.RowVersion).IsRowVersion();

        builder.HasIndex(r => new { r.Status, r.CreatedAtUtc }).HasDatabaseName("ix_review_items_status_created");
        // One row per provider refund or dispute: two events about the same object cannot become two
        // review items. PostgreSQL allows any number of NULLs, so other review items are unaffected.
        builder.HasIndex(r => r.ProviderId).IsUnique().HasDatabaseName("ux_review_items_provider_id");
    }
}

public sealed class OperatorActionConfiguration : IEntityTypeConfiguration<OperatorAction>
{
    public void Configure(EntityTypeBuilder<OperatorAction> builder)
    {
        builder.ToTable("operator_actions");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Operator).HasMaxLength(256).IsRequired();
        builder.Property(a => a.Action).HasMaxLength(32).IsRequired();
        builder.Property(a => a.Target).HasMaxLength(64).IsRequired();
        builder.Property(a => a.Detail).HasMaxLength(2000);
        builder.Property(a => a.Amount).HasPrecision(18, 2);
        builder.Property(a => a.CurrencyCode).HasMaxLength(3);
        builder.HasIndex(a => a.AtUtc).HasDatabaseName("ix_operator_actions_at");
    }
}

public sealed class WizardOfferConfiguration : IEntityTypeConfiguration<WizardOffer>
{
    public void Configure(EntityTypeBuilder<WizardOffer> builder)
    {
        builder.ToTable("wizard_offers");
        builder.HasKey(offer => offer.Key);
        builder.Property(offer => offer.Key).HasMaxLength(64).IsRequired();
        builder.Property(offer => offer.Payload).IsRequired();
        builder.HasIndex(offer => offer.ExpiresAtUtc).HasDatabaseName("ix_wizard_offers_expires");
    }
}

public sealed class RateLimitWindowConfiguration : IEntityTypeConfiguration<RateLimitWindow>
{
    public void Configure(EntityTypeBuilder<RateLimitWindow> builder)
    {
        builder.ToTable("rate_limit_windows");
        builder.HasKey(window => window.Key);
        builder.Property(window => window.Key).HasMaxLength(256).IsRequired();
        builder.HasIndex(window => window.WindowStartUtc).HasDatabaseName("ix_rate_limit_windows_start");
    }
}

public sealed class NotificationOutboxMessageConfiguration : IEntityTypeConfiguration<NotificationOutboxMessage>
{
    public void Configure(EntityTypeBuilder<NotificationOutboxMessage> builder)
    {
        builder.ToTable("notification_outbox");
        builder.HasKey(message => message.Id);
        builder.Property(message => message.DedupeKey).HasMaxLength(200).IsRequired();
        builder.Property(message => message.RecipientEmail).HasMaxLength(320).IsRequired();
        builder.Property(message => message.RecipientName).HasMaxLength(256).IsRequired();
        builder.Property(message => message.Subject).HasMaxLength(512).IsRequired();
        builder.Property(message => message.Body).IsRequired();
        builder.Property(message => message.Status).HasMaxLength(16).IsRequired();
        builder.Property(message => message.LastError).HasMaxLength(1000);

        // One key per logical message: a retried request or repeated action hits the conflict and
        // stores no second copy. The due index serves the sender's pending-rows query, and the
        // status-and-created index serves the operator's failed-message list.
        builder.HasIndex(message => message.DedupeKey).IsUnique().HasDatabaseName("ux_notification_outbox_dedupe");
        builder.HasIndex(message => new { message.Status, message.NextAttemptAtUtc }).HasDatabaseName("ix_notification_outbox_due");
        builder.HasIndex(message => new { message.Status, message.CreatedAtUtc }).HasDatabaseName("ix_notification_outbox_status_created");

        // Erasure finds a customer's messages by this id, including rows sent before the address
        // changed; the index answers that lookup without reading the table.
        builder.HasIndex(message => message.CustomerId).HasDatabaseName("ix_notification_outbox_customer");
    }
}

public sealed class ProcessedWebhookEventConfiguration : IEntityTypeConfiguration<ProcessedWebhookEvent>
{
    public void Configure(EntityTypeBuilder<ProcessedWebhookEvent> builder)
    {
        builder.ToTable("webhook_events");

        // Stripe's own id is the key. A surrogate id would let the same delivery be inserted twice,
        // which is the whole thing this table exists to prevent.
        builder.HasKey(e => e.EventId);
        builder.Property(e => e.EventId).HasMaxLength(128).IsRequired();
        builder.Property(e => e.Type).HasMaxLength(128).IsRequired();

        // Time-ordered for an operator reading recent deliveries and for a future retention job.
        builder.HasIndex(e => e.ReceivedAtUtc).HasDatabaseName("ix_webhook_events_received");
    }
}
