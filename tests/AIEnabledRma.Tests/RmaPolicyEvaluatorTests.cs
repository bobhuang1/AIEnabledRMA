using AIEnabledRma.Domain.Catalog;
using AIEnabledRma.Domain.Rules;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// The evaluator is the only thing allowed to decide an outcome, and a model is never
/// consulted. These tests pin the decisions themselves, because a policy that quietly
/// changes what it approves is a business change, not a refactor.
/// </summary>
public sealed class RmaPolicyEvaluatorTests
{
    private static readonly DateOnly Today = new(2026, 9, 29);

    private static RmaPolicyEvaluator Build(RmaPolicyOptions? options = null) =>
        new(Options.Create(options ?? new RmaPolicyOptions
        {
            Tiers =
            [
                new WarrantyTierPolicy { Name = "standard", IsCovered = true },
                new WarrantyTierPolicy { Name = "no-service", IsCovered = false },
            ],
        }));

    // ---------- warranty selection ----------

    [Fact]
    public void In_warranty_device_is_eligible()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));

        var decision = Build().Evaluate(new RmaPolicyRequest { Device = device, Today = Today });

        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.InWarrantyConfirmedDefect, decision.Reason);
        Assert.True(decision.AllowsRmaCreation);

        // The approval is also the sentence the customer reads. A string mutation that emptied
        // this explanation survived the whole policy filter on 2026-12-03: the decision was
        // pinned and the words that explain it were not.
        Assert.Equal(
            "This item is covered and the fault has been confirmed by troubleshooting.",
            decision.Explanation);
    }

    /// <summary>
    /// A covered plan is recorded by the name the policy was judged against, the way the uncovered
    /// path below records its own tier.
    /// </summary>
    /// <remarks>
    /// Both mutants of this one call survived the policy filter until 2026-12-05, and only
    /// `WebWizardTests` killed them because a wizard page happens to render the list of rule ids:
    /// replacing the whole statement with `;` and emptying the interpolated family to `$`"" were
    /// unread here, since the test above pins the decision and not its audit trail. That made the
    /// wizard class the sole killer of two mutants and the reason it could not leave the filter.
    /// </remarks>
    [Fact]
    public void A_covered_tier_records_the_plan_the_decision_was_judged_against()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1), tier: "standard");

        var decision = Build().Evaluate(new RmaPolicyRequest { Device = device, Today = Today });

        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
        Assert.Contains("warranty.tier:standard", decision.MatchedRuleIds);
    }

    [Fact]
    public void Out_of_warranty_device_routes_to_a_paid_repair()
    {
        var device = TestData.Device(end: new DateOnly(2024, 1, 1));

        var decision = Build().Evaluate(new RmaPolicyRequest { Device = device, Today = Today });

        // Out of warranty is not a refusal: the unit is still repairable, so the policy offers
        // a paid repair that the wizard can create and charge for.
        Assert.Equal(RmaEligibility.EligibleForPaidRepair, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.OutOfWarranty, decision.Reason);
        Assert.True(decision.AllowsRmaCreation);

        // The rule id is the audit trail and the sentence is what the customer is told: both
        // were unpinned, and emptying either half of the message left the filter green.
        Assert.Contains("warranty.expired", decision.MatchedRuleIds);
        Assert.Equal(
            "This item is not currently covered by a warranty, so a free replacement is not "
            + "available. It can still be repaired for a fee.",
            decision.Explanation);
    }

    [Fact]
    public void An_uncovered_tier_routes_to_a_paid_repair()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1), tier: "no-service");

        var decision = Build().Evaluate(new RmaPolicyRequest { Device = device, Today = Today });

        // A plan that does not cover repairs is the same situation as no warranty at all:
        // the customer is offered a paid repair rather than refused.
        Assert.Equal(RmaEligibility.EligibleForPaidRepair, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.OutOfWarranty, decision.Reason);
        Assert.True(decision.AllowsRmaCreation);

        // The tier id names the plan that decided it, and the message quotes the plan name the
        // customer holds — "Standard Coverage", not the stored tier key.
        Assert.Contains("warranty.tier:no-service", decision.MatchedRuleIds);
        Assert.Equal(
            "The 'Standard Coverage' plan does not include a free replacement. It can still be "
            + "repaired for a fee.",
            decision.Explanation);
    }

    [Fact]
    public void Grace_period_keeps_a_recently_expired_unit_covered()
    {
        var options = new RmaPolicyOptions { GracePeriodDays = 30 };
        var expiredTenDaysAgo = TestData.Device(end: Today.AddDays(-10));

        var decision = Build(options).Evaluate(
            new RmaPolicyRequest { Device = expiredTenDaysAgo, Today = Today });

        // The grace period is a configured business promise. If it is not honoured here,
        // configuring it changes nothing and the customer is refused inside the window.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    [Fact]
    public void Grace_period_does_not_extend_beyond_its_window()
    {
        var options = new RmaPolicyOptions { GracePeriodDays = 30 };
        var expiredLongAgo = TestData.Device(end: Today.AddDays(-90));

        var decision = Build(options).Evaluate(
            new RmaPolicyRequest { Device = expiredLongAgo, Today = Today });

        // Beyond the grace window the unit has no cover at all, which routes it to the
        // paid-repair path rather than to a dead end.
        Assert.Equal(RmaEligibility.EligibleForPaidRepair, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.OutOfWarranty, decision.Reason);
    }

    [Fact]
    public void Zero_grace_period_makes_the_expired_unit_a_paid_repair()
    {
        var device = TestData.Device(end: Today.AddDays(-1));

        var decision = Build().Evaluate(new RmaPolicyRequest { Device = device, Today = Today });

        // With no grace configured an expired unit has no active warranty, so the only
        // remaining path is a paid repair.
        Assert.Equal(RmaEligibility.EligibleForPaidRepair, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.OutOfWarranty, decision.Reason);
    }

    [Fact]
    public void Revoked_warranty_record_is_ignored()
    {
        var device = TestData.Device(warrantyActive: false, end: new DateOnly(2027, 1, 1));

        var decision = Build().Evaluate(new RmaPolicyRequest { Device = device, Today = Today });

        // A superseded or revoked record must not keep authorising free returns, and a unit
        // without an active warranty takes the paid-repair path instead of being refused.
        Assert.Equal(RmaEligibility.EligibleForPaidRepair, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.OutOfWarranty, decision.Reason);
    }

    [Fact]
    public void The_latest_ending_record_governs_when_records_overlap()
    {
        var device = TestData.Device(withWarranty: false);
        device.Warranties =
        [
            new Warranty
            {
                Id = Guid.NewGuid(), DeviceId = device.Id, PlanName = "Old", Tier = "standard",
                StartDate = new DateOnly(2024, 1, 1), EndDate = new DateOnly(2024, 6, 1), IsActive = true,
            },
            new Warranty
            {
                Id = Guid.NewGuid(), DeviceId = device.Id, PlanName = "Live", Tier = "standard",
                StartDate = new DateOnly(2024, 1, 1), EndDate = new DateOnly(2027, 1, 1), IsActive = true,
            },
        ];

        var evaluator = Build();
        var warranty = evaluator.SelectWarranty(device, Today);

        Assert.NotNull(warranty);
        Assert.Equal("Live", warranty.PlanName);
    }

    [Fact]
    public void A_tier_without_cover_still_offers_a_paid_repair()
    {
        var device = TestData.Device(tier: "no-service", end: new DateOnly(2027, 1, 1));

        var decision = Build().Evaluate(new RmaPolicyRequest { Device = device, Today = Today });

        // Inside the warranty but not covered: the plan changes what is free, not whether
        // the unit can be repaired for money.
        Assert.Equal(RmaEligibility.EligibleForPaidRepair, decision.Eligibility);
    }

    // ---------- other rules ----------

    [Fact]
    public void An_existing_open_request_escalates_rather_than_denying()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));

        var decision = Build().Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            HasReturnInProgress = true,
        });

        // Escalate, not deny: the customer may already be mid-return and deserves an answer.
        Assert.Equal(RmaEligibility.RequiresHumanReview, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.DuplicateOpenRequest, decision.Reason);
        Assert.Equal(
            "A return for this item is already on its way to us. A specialist will confirm its "
            + "status for you.",
            decision.Explanation);
    }

    [Fact]
    public void Excluded_cause_is_denied_even_on_a_new_in_warranty_unit()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            ExcludedCauses =
            [
                new ProblemCauseRule
                {
                    RuleId = "cause.liquid",
                    Description = "Liquid damage is not covered.",
                    Terms = ["liquid", "spilled"],
                },
            ],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            ProblemDescription = "it stopped working after I spilled coffee on it",
        });

        Assert.Equal(RmaEligibility.NotEligible, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.ExcludedCause, decision.Reason);
        Assert.Contains("cause.liquid", decision.MatchedRuleIds);
    }

    [Fact]
    public void An_excluded_cause_outside_the_warranty_window_is_still_identified()
    {
        var device = TestData.Device(end: new DateOnly(2024, 1, 1));
        var options = new RmaPolicyOptions
        {
            ExcludedCauses =
            [
                new ProblemCauseRule
                {
                    RuleId = "cause.liquid",
                    Description = "Liquid damage is not covered.",
                    Terms = ["liquid"],
                },
            ],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            ProblemDescription = "liquid damage",
        });

        Assert.Equal(RmaDecisionReason.ExcludedCause, decision.Reason);
    }

    [Fact]
    public void A_human_review_region_escalates()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions { HumanReviewOnlyRegions = ["XX"] };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            RegionCode = "XX",
        });

        Assert.Equal(RmaEligibility.RequiresHumanReview, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.EscalatedToAgent, decision.Reason);

        // The region that triggered the escalation is the audit record, and the sentence is the
        // only explanation the customer gets for why a person is now looking at it.
        Assert.Contains("region:XX", decision.MatchedRuleIds);
        Assert.Equal(
            "Returns from your region are reviewed by a specialist before approval.",
            decision.Explanation);
    }

    [Fact]
    public void A_fraud_flagged_serial_escalates_rather_than_denying()
    {
        var device = TestData.Device(serial: "STOLEN-0001", end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions { FraudIndicatorSerialPrefixes = ["STOLEN-"] };

        var decision = Build(options).Evaluate(new RmaPolicyRequest { Device = device, Today = Today });

        // A false positive on the fraud list must not silently discard a real customer's
        // return, so this escalates.
        Assert.Equal(RmaEligibility.RequiresHumanReview, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.SuspectedFraud, decision.Reason);

        // The prefix that matched is the only record of why the unit was escalated, and the
        // message is what the customer is told while it is checked.
        Assert.Contains("fraud.prefix:STOLEN-", decision.MatchedRuleIds);
        Assert.Equal(
            "This serial number has been flagged for manual verification. A support specialist "
            + "will take it from here.",
            decision.Explanation);
    }

    [Fact]
    public void An_empty_device_id_is_not_a_coverage_decision()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        device.Id = Guid.Empty;

        var decision = Build().Evaluate(new RmaPolicyRequest { Device = device, Today = Today });

        Assert.Equal(RmaDecisionReason.DeviceNotFound, decision.Reason);
        Assert.False(decision.AllowsRmaCreation);
        Assert.Equal(
            "That item is not in our product catalog, so we cannot check its coverage.",
            decision.Explanation);
    }

    [Fact]
    public void An_item_shipped_beyond_the_return_window_is_denied()
    {
        var options = new RmaPolicyOptions { ReturnWindowDays = 30 };
        var device = TestData.Device(
            end: new DateOnly(2027, 1, 1),
            shipped: DateTimeOffset.UnixEpoch.AddDays(-90));

        var decision = Build(options).Evaluate(new RmaPolicyRequest { Device = device, Today = Today });

        Assert.Equal(RmaDecisionReason.OutsideReturnWindow, decision.Reason);
        Assert.Equal(
            "This item was shipped more than 30 days ago, so it falls outside our return window.",
            decision.Explanation);
    }

    /// <summary>
    /// A missing purchase record escalates, and says why.
    /// </summary>
    /// <remarks>
    /// Nothing in the suite set <c>ProofOfPurchaseOnFile</c> before 2026-12-03 — the branch had no
    /// scenario test at all, so a report counted its escalation and its message as unpinned.
    /// </remarks>
    [Fact]
    public void Missing_proof_of_purchase_escalates_and_says_so()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));

        var decision = Build().Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            ProofOfPurchaseOnFile = false,
        });

        Assert.Equal(RmaEligibility.RequiresHumanReview, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.ProofOfPurchaseMissing, decision.Reason);
        Assert.Equal(
            "We could not find proof of purchase for this item. A specialist will review the "
            + "purchase record.",
            decision.Explanation);
    }

    /// <summary>
    /// The last day of the window is still inside it: "shipped more than N days ago" is a
    /// comparison at the boundary, not a description of it.
    /// </summary>
    /// <remarks>
    /// The test above ships a unit 90 days ago against a 30-day window, which pins the refusal and
    /// nothing about the edge. A shard trial on 2026-12-03 turned `daysSinceShip > window` into
    /// `>=` — the equality mutant Stryker raises for every comparison — and the whole policy filter,
    /// the wizard and the concurrency tests included, still passed. That survivor would have been
    /// written into the shard's budget as a hole in the policy rather than a hole in its tests.
    /// </remarks>
    [Fact]
    public void The_last_day_of_the_return_window_is_still_inside_it()
    {
        var options = new RmaPolicyOptions
        {
            Tiers = [new WarrantyTierPolicy { Name = "standard", IsCovered = true }],
            ReturnWindowDays = 30,
        };
        var midnight = Today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        var onTheLastDay = TestData.Device(
            end: new DateOnly(2027, 1, 1),
            shipped: new DateTimeOffset(midnight).AddDays(-30));
        var theDayAfter = TestData.Device(
            end: new DateOnly(2027, 1, 1),
            shipped: new DateTimeOffset(midnight).AddDays(-31));

        var inside = Build(options).Evaluate(new RmaPolicyRequest { Device = onTheLastDay, Today = Today });
        var outside = Build(options).Evaluate(new RmaPolicyRequest { Device = theDayAfter, Today = Today });

        Assert.Equal(RmaEligibility.Eligible, inside.Eligibility);
        Assert.Equal(RmaDecisionReason.InWarrantyConfirmedDefect, inside.Reason);
        Assert.Equal(RmaDecisionReason.OutsideReturnWindow, outside.Reason);
    }

    [Fact]
    public void Ai_confidence_is_ignored_while_the_lockdown_is_on()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            AiIsAdvisoryOnly = true,
            HumanReviewConfidenceThreshold = 0.99,
            Tiers = [new WarrantyTierPolicy { Name = "standard", IsCovered = true }],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            AiConfidence = 0.01,
        });

        // The model cannot talk the policy into an approval, and it cannot talk it into a
        // denial either. Advisory means advisory.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    [Fact]
    public void Low_confidence_escalates_once_the_lockdown_is_relaxed()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            AiIsAdvisoryOnly = false,
            HumanReviewConfidenceThreshold = 0.45,
            FallbackEligibility = RmaEligibility.RequiresHumanReview,
            Tiers = [new WarrantyTierPolicy { Name = "standard", IsCovered = true }],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            AiConfidence = 0.1,
        });

        // This is the escape hatch, so it must still route doubt to a person rather than
        // falling through to an approval.
        Assert.Equal(RmaEligibility.RequiresHumanReview, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.LowConfidenceTriage, decision.Reason);

        // The escape hatch leaves a trace, and tells the customer why no answer came back.
        Assert.Contains("ai.confidence.low", decision.MatchedRuleIds);
        Assert.Equal(
            "We could not confirm the fault automatically, so a specialist will review it.",
            decision.Explanation);
    }

    [Fact]
    public void Confidence_never_overrides_a_denial_earlier_in_the_chain()
    {
        // Confidence is the last rule, so a high score must not resurrect a denied unit.
        var device = TestData.Device(
            end: new DateOnly(2027, 1, 1),
            shipped: DateTimeOffset.UnixEpoch.AddDays(-90));
        var options = new RmaPolicyOptions
        {
            AiIsAdvisoryOnly = false,
            HumanReviewConfidenceThreshold = 0.45,
            ReturnWindowDays = 30,
            Tiers = [new WarrantyTierPolicy { Name = "standard", IsCovered = true }],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            AiConfidence = 0.99,
        });

        Assert.Equal(RmaEligibility.NotEligible, decision.Eligibility);
        Assert.Equal(RmaDecisionReason.OutsideReturnWindow, decision.Reason);
    }

    // ---------- boundaries, ordering and excluded-cause matching ----------

    [Fact]
    public void Confidence_exactly_at_the_threshold_is_not_low_confidence()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            AiIsAdvisoryOnly = false,
            HumanReviewConfidenceThreshold = 0.45,
            Tiers = [new WarrantyTierPolicy { Name = "standard", IsCovered = true }],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            AiConfidence = 0.45,
        });

        // "Below this confidence" is the documented rule, so the threshold itself is enough to
        // proceed. The test above this one uses 0.1 against 0.45 and pinned only the far side of the
        // comparison; `<` to `<=` survived the filter on 2026-12-03.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    [Fact]
    public void A_warranty_starting_tomorrow_is_already_in_force()
    {
        // The day of grace on the start date exists for time zones: a record beginning tomorrow is
        // accepted today. `<` instead of `<=` refuses a unit whose cover starts the next morning.
        var startsTomorrow = TestData.Device(start: Today.AddDays(1), end: new DateOnly(2027, 1, 1));

        var decision = Build().Evaluate(new RmaPolicyRequest { Device = startsTomorrow, Today = Today });

        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    [Fact]
    public void A_warranty_ending_today_is_still_in_force()
    {
        var endsToday = TestData.Device(start: new DateOnly(2024, 1, 1), end: Today);

        var decision = Build().Evaluate(new RmaPolicyRequest { Device = endsToday, Today = Today });

        // The last day of cover is a day of cover. `>=` turned into `>` makes it expire a day early,
        // which sends a covered unit to the paid-repair path.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    [Fact]
    public void A_termless_excluded_cause_cannot_match_everything()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            ExcludedCauses =
            [
                new ProblemCauseRule
                {
                    RuleId = "cause.empty",
                    Description = "A rule with no terms.",
                    Terms = [],
                    MatchMode = CauseMatchMode.AllTerms,
                },
            ],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            ProblemDescription = "the screen is cracked",
        });

        // An all-terms rule with no terms matches every text there is, so the filter that drops it is
        // the difference between an unused rule and a rule that denies every return.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    [Fact]
    public void A_blank_term_matches_nothing()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            ExcludedCauses =
            [
                new ProblemCauseRule
                {
                    RuleId = "cause.blank",
                    Description = "A rule whose term is whitespace.",
                    Terms = ["   "],
                },
            ],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            ProblemDescription = "the screen is cracked",
        });

        // A blank term is punctuation in the config, not a phrase: treating it as one would match
        // every problem description ever typed.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    [Fact]
    public void An_inactive_excluded_cause_is_not_applied()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            ExcludedCauses =
            [
                new ProblemCauseRule
                {
                    RuleId = "cause.retired",
                    Description = "No longer applied.",
                    Terms = ["liquid"],
                    IsActive = false,
                },
            ],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            ProblemDescription = "liquid damage",
        });

        // A rule switched off in configuration must not deny anything, whatever its terms say.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    [Fact]
    public void A_region_that_is_not_restricted_does_not_escalate()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions { HumanReviewOnlyRegions = ["XX"] };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            RegionCode = "YY",
        });

        // Only the listed regions are reviewed. A `&&` that became `||` escalates every request that
        // carries a region at all, which is a policy change nobody asked for.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    [Fact]
    public void Every_listed_region_escalates_not_only_the_first()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions { HumanReviewOnlyRegions = ["XX", "YY"] };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            RegionCode = "XX",
        });

        // Any listed region matching is enough; All would ask every configured region to equal this
        // one, so a list of two would never escalate at all.
        Assert.Equal(RmaEligibility.RequiresHumanReview, decision.Eligibility);
    }

    [Fact]
    public void The_latest_starting_record_wins_when_two_end_together()
    {
        var device = TestData.Device(withWarranty: false);
        var endsOn = Today.AddDays(30);

        device.Warranties =
        [
            new Warranty
            {
                Id = Guid.NewGuid(), DeviceId = device.Id, PlanName = "Older", Tier = "standard",
                StartDate = Today.AddDays(-300), EndDate = endsOn, IsActive = true,
            },
            new Warranty
            {
                Id = Guid.NewGuid(), DeviceId = device.Id, PlanName = "Newer", Tier = "standard",
                StartDate = Today.AddDays(-10), EndDate = endsOn, IsActive = true,
            },
        ];

        var warranty = Build().SelectWarranty(device, Today);

        // Two records ending the same day are ordered by start, newest first: the superseding plan is
        // the one that covers the unit, and ascending order would answer with the plan it replaced.
        Assert.NotNull(warranty);
        Assert.Equal("Newer", warranty.PlanName);
    }

    [Fact]
    public void A_still_valid_older_record_does_not_shadow_the_live_one()
    {
        var device = TestData.Device(withWarranty: false);

        device.Warranties =
        [
            new Warranty
            {
                Id = Guid.NewGuid(), DeviceId = device.Id, PlanName = "Old", Tier = "no-service",
                StartDate = Today.AddDays(-300), EndDate = Today.AddDays(5), IsActive = true,
            },
            new Warranty
            {
                Id = Guid.NewGuid(), DeviceId = device.Id, PlanName = "Live", Tier = "standard",
                StartDate = Today.AddDays(-10), EndDate = new DateOnly(2027, 1, 1), IsActive = true,
            },
        ];

        var decision = Build().Evaluate(new RmaPolicyRequest { Device = device, Today = Today });

        // Both records are still running and the one ending later governs. Ordering by the earliest
        // end would pick the superseded, uncovered plan and offer a paid repair for a covered unit.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
        Assert.Equal("Live", Build().SelectWarranty(device, Today)?.PlanName);
    }

    [Fact]
    public void An_all_terms_rule_needs_every_term()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            ExcludedCauses =
            [
                new ProblemCauseRule
                {
                    RuleId = "cause.liquid",
                    Description = "Liquid damage is not covered.",
                    Terms = ["liquid", "spilled"],
                    MatchMode = CauseMatchMode.AllTerms,
                },
            ],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            ProblemDescription = "the unit has liquid damage",
        });

        // All-terms means all of them: one term present is not the failure the rule describes.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    [Fact]
    public void A_contains_rule_needs_only_one_term()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            ExcludedCauses =
            [
                new ProblemCauseRule
                {
                    RuleId = "cause.liquid",
                    Description = "Liquid damage is not covered.",
                    Terms = ["liquid", "spilled"],
                    MatchMode = CauseMatchMode.Contains,
                },
            ],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            ProblemDescription = "coffee spilled on it",
        });

        // A contains rule is an any-of list of substrings; requiring all of them turns it into a
        // rule that only matches a description quoting the whole config.
        Assert.Equal(RmaDecisionReason.ExcludedCause, decision.Reason);
    }

    [Fact]
    public void A_term_with_no_word_in_it_still_matches_literally()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            ExcludedCauses =
            [
                new ProblemCauseRule
                {
                    RuleId = "cause.marker",
                    Description = "A serial marker in the text.",
                    Terms = ["!!!"],
                },
            ],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            ProblemDescription = "the port is brok3n!!!",
        });

        // A term with nothing word-like in it cannot be found by a token scan, so the matcher falls
        // back to literal containment. Removing that fallback makes such a term unmatchable.
        Assert.Equal(RmaDecisionReason.ExcludedCause, decision.Reason);
    }

    [Fact]
    public void Whole_word_matching_does_not_become_substring_matching()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            ExcludedCauses =
            [
                new ProblemCauseRule
                {
                    RuleId = "cause.screen",
                    Description = "Screen damage.",
                    Terms = ["screen"],
                },
            ],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            ProblemDescription = "the unit was screened at the depot",
        });

        // "screened" is not "screen": the whole-word scan is what stops a substring from denying a
        // return the rule was never written for.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    [Fact]
    public void A_term_that_is_only_the_end_of_a_word_does_not_match()
    {
        var device = TestData.Device(end: new DateOnly(2027, 1, 1));
        var options = new RmaPolicyOptions
        {
            ExcludedCauses =
            [
                new ProblemCauseRule
                {
                    RuleId = "cause.phone",
                    Description = "Phone fault.",
                    Terms = ["phone"],
                },
            ],
        };

        var decision = Build(options).Evaluate(new RmaPolicyRequest
        {
            Device = device,
            Today = Today,
            ProblemDescription = "the headphone socket is broken",
        });

        // The whole-word match needs a space before the term as well as after it: without the
        // leading space "phone " is inside "headphone ", so a suffix would deny this return.
        Assert.Equal(RmaEligibility.Eligible, decision.Eligibility);
    }

    // ---------- tier lookup ----------

    [Fact]
    public void GetTier_falls_back_so_a_bad_stored_tier_cannot_block_evaluation()
    {
        var options = new RmaPolicyOptions
        {
            DefaultTier = "standard",
            Tiers = [new WarrantyTierPolicy { Name = "standard", IsCovered = true }],
        };

        Assert.Equal("standard", options.GetTier("typo-in-the-data").Name);
    }

    [Fact]
    public void TryGetTier_refuses_to_substitute()
    {
        var options = new RmaPolicyOptions
        {
            DefaultTier = "standard",
            Tiers = [new WarrantyTierPolicy { Name = "standard", IsCovered = true }],
        };

        // Quoting money must never quietly answer a different question.
        Assert.Null(options.TryGetTier("premium"));
        Assert.Equal("standard", options.TryGetTier("standard")?.Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryGetTier_is_null_for_blank_input(string? input) =>
        Assert.Null(new RmaPolicyOptions().TryGetTier(input));

    // ---------- argument contracts ----------

    [Fact]
    public void Evaluate_rejects_a_null_request() =>
        Assert.Throws<ArgumentNullException>(() => Build().Evaluate(null!));

    [Fact]
    public void SelectWarranty_rejects_a_null_device() =>
        Assert.Throws<ArgumentNullException>(() => Build().SelectWarranty(null!, Today));

    [Fact]
    public void SelectGoverning_rejects_a_null_device() =>
        Assert.Throws<ArgumentNullException>(() => WarrantySelector.SelectGoverning(null!, Today));

    [Fact]
    public void TryGetTier_ignores_surrounding_whitespace_and_case() =>
        Assert.Equal(
            "standard",
            new RmaPolicyOptions
            {
                Tiers = [new WarrantyTierPolicy { Name = "standard" }],
            }.TryGetTier("  STANDARD  ")?.Name);
}
