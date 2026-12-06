using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Privacy;

namespace AIEnabledRma.Tests;

/// <summary>
/// The redactor is the last thing between a customer's words and a model provider. These tests
/// are written the way an attacker would read it: a corpus of ordinary fault statements, each
/// carrying one planted value, and the assertion that the value cannot be found afterwards.
/// </summary>
public sealed class PiiRedactorTests
{
    private static readonly string[] Planted =
    [
        "ada.lovelace@example.com",
        "020 7946 0018",
        "4111 1111 1111 1111",
        "2210 Harrison Street",
        "ORD-2026-77812",
        "99-1234567",
        "Josephine Smith",
    ];

    private static readonly string[] Corpus =
    [
        "The unit will not power on. Email me at ada.lovelace@example.com if you need anything.",
        "Indicator stays dark. Call 020 7946 0018 in the afternoon.",
        "I paid with 4111 1111 1111 1111 last time and want the same card refunded.",
        "Please ship the replacement to 2210 Harrison Street, it is a business address.",
        "Order ORD-2026-77812 arrived without the power supply.",
        "My tax id is 99-1234567 if you need it for the invoice.",
        "I'm Josephine Smith and the serial AX2-0001-0005 still will not power on.",
    ];

    private static IPiiRedactionSession Session() =>
        new PiiRedactor().BeginSession(
            customerNames: ["Josephine Smith"],
            protectedValues: ["AX2-0001-0005", "Vertex Widget", "VW-100"]);

    [Fact]
    public void No_planted_value_survives_the_corpus()
    {
        var session = Session();

        foreach (var statement in Corpus)
        {
            var redacted = session.Redact(statement).Text;

            foreach (var value in Planted)
            {
                Assert.DoesNotContain(value, redacted, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void The_redacted_corpus_still_reads_as_a_fault_report()
    {
        // Over-redaction is a real cost: the model has to be able to answer "the light is dark".
        var redacted = Session().Redact(Corpus[0]).Text;

        Assert.Contains("The unit will not power on.", redacted, StringComparison.Ordinal);
        Assert.Contains("[EMAIL_1]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_device_serial_is_kept_because_policy_needs_it()
    {
        var redacted = Session().Redact(Corpus[6]).Text;

        Assert.Contains("AX2-0001-0005", redacted, StringComparison.Ordinal);
        Assert.Contains("[NAME_1]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Placeholders_are_stable_within_a_conversation_and_distinct_across_values()
    {
        var session = Session();

        var first = session.Redact("write to ada.lovelace@example.com").Text;
        var second = session.Redact("again, ada.lovelace@example.com please").Text;
        var other = session.Redact("or grace.hopper@example.com").Text;

        // Stability is what lets the model say "the address above" without being told it.
        Assert.Contains("[EMAIL_1]", first, StringComparison.Ordinal);
        Assert.Contains("[EMAIL_1]", second, StringComparison.Ordinal);
        Assert.Contains("[EMAIL_2]", other, StringComparison.Ordinal);
        Assert.DoesNotContain("[EMAIL_3]", other, StringComparison.Ordinal);
    }

    [Fact]
    public void A_card_number_must_pass_the_luhn_check_to_be_redacted()
    {
        var session = Session();

        var valid = session.Redact("card 4111 1111 1111 1111").Text;
        var invalid = session.Redact("build 4111 1111 1111 1112").Text;

        Assert.Contains("[CARD_1]", valid, StringComparison.Ordinal);
        Assert.DoesNotContain("4111 1111 1111 1111", valid, StringComparison.Ordinal);

        // The check digit is what keeps firmware builds and batch codes out of the redactor's
        // way; a rejection here is the feature, not a miss.
        Assert.Contains("4111 1111 1111 1112", invalid, StringComparison.Ordinal);
    }

    [Fact]
    public void A_date_or_a_year_is_not_mistaken_for_a_phone_number()
    {
        var session = Session();

        var redacted = session.Redact("it failed on 2026-09-29 and was bought in 2024").Text;

        Assert.Contains("2026-09-29", redacted, StringComparison.Ordinal);
        Assert.Contains("2024", redacted, StringComparison.Ordinal);
        Assert.Empty(session.Redact("it failed on 2026-09-29").Counts);
    }

    [Fact]
    public void The_result_reports_counts_by_kind_and_never_the_values()
    {
        var result = Session().Redact(Corpus[0] + " and 020 7946 0018");

        Assert.Equal(1, result.Counts["EMAIL"]);
        Assert.Equal(1, result.Counts["PHONE"]);
        Assert.Equal(2, result.TotalCount);

        // The report is logged. It must not be a second copy of what was redacted.
        var report = string.Join(';', result.Counts.Select(c => $"{c.Key}={c.Value}"));
        Assert.DoesNotContain("@", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Detection_finds_an_identifier_without_replacing_it()
    {
        var session = Session();

        Assert.True(session.ContainsIdentifiers("my email is ada.lovelace@example.com"));
        Assert.True(session.ContainsIdentifiers("ship to 2210 Harrison Street"));
        Assert.False(session.ContainsIdentifiers("the indicator light stays dark"));
        Assert.False(session.ContainsIdentifiers("serial AX2-0001-0005 is affected"));
    }

    // ---------- the deterministic name pass: a title or an introduction ----------

    /// <summary>
    /// A third party's name reaches a fault description with no customer record beside it, so the
    /// supplied-name pass cannot see it. A title is the one thing that makes the words after it a
    /// person by construction, and finding it needs no model.
    /// </summary>
    [Fact]
    public void A_title_makes_the_words_after_it_a_person()
    {
        var session = Session();

        var fitted = session.Redact("Mr Harrison fitted the replacement and it still will not power on.").Text;
        var confirmed = session.Redact("Dr. Ada Lovelace confirmed the indicator stays dark.").Text;

        Assert.Contains("[NAME_1]", fitted, StringComparison.Ordinal);
        Assert.DoesNotContain("Harrison", fitted, StringComparison.Ordinal);

        Assert.DoesNotContain("Ada", confirmed, StringComparison.Ordinal);
        Assert.DoesNotContain("Lovelace", confirmed, StringComparison.Ordinal);
    }

    [Fact]
    public void A_self_introduction_names_a_person_with_no_customer_record()
    {
        var session = Session();

        var named = session.Redact("Hi, my name is Marcus Webb and the fan never spins.").Text;
        var contracted = session.Redact("I'm Priya Raman. The unit is dead.").Text;

        Assert.Contains("[NAME_1]", named, StringComparison.Ordinal);
        Assert.DoesNotContain("Marcus", named, StringComparison.Ordinal);
        Assert.DoesNotContain("Webb", named, StringComparison.Ordinal);

        Assert.DoesNotContain("Priya", contracted, StringComparison.Ordinal);
        Assert.DoesNotContain("Raman", contracted, StringComparison.Ordinal);
    }

    /// <summary>
    /// "Mr McDonald" and "I'm Anne-Marie O'Brien": the capital is not always the word's first
    /// letter, and a name word that stopped at it left the person as typed.
    /// </summary>
    /// <remarks>
    /// The old word was one `[A-Z][a-z]+`, which cannot span the internal capital of `McDonald` or
    /// the apostrophe after a lone `O`; the trailing boundary then failed and the match was skipped,
    /// so the statement came back unchanged and the pass looked like it was working. The three
    /// spellings are asserted together because they are one rule in `NameWord`.
    /// </remarks>
    [Fact]
    public void A_name_with_an_internal_capital_or_an_apostrophe_is_redacted()
    {
        // A session each, so the placeholder numbers are the first one in both and the assertion is
        // about the name being replaced rather than about the order the session saw them in.
        var internalCapital = Session().Redact("Mr McDonald fitted the replacement.").Text;
        var apostrophe = Session().Redact("I'm Anne-Marie O'Brien and the hinge sticks.").Text;

        Assert.Contains("[NAME_1]", internalCapital, StringComparison.Ordinal);
        Assert.DoesNotContain("McDonald", internalCapital, StringComparison.Ordinal);

        // One person, one placeholder: a pattern that stopped at "Anne-Marie" would leave the
        // surname behind, which is worse than leaving the whole name because it reads as redacted.
        Assert.Contains("[NAME_1]", apostrophe, StringComparison.Ordinal);
        Assert.DoesNotContain("Anne-Marie", apostrophe, StringComparison.Ordinal);
        Assert.DoesNotContain("O'Brien", apostrophe, StringComparison.Ordinal);
        Assert.DoesNotContain("[NAME_2]", apostrophe, StringComparison.Ordinal);

        // Detection reads the same patterns, so the scan sees the identifiers too.
        Assert.True(Session().ContainsIdentifiers("Mr McDonald called about the serial"));
        Assert.True(Session().ContainsIdentifiers("I'm Anne-Marie O'Brien, same fault"));
    }

    /// <summary>
    /// Stability is what lets the model say "the person above": the same name has to keep one
    /// placeholder however the customer arrives at it, and whether or not the caller also supplied it.
    /// </summary>
    [Fact]
    public void One_person_keeps_one_placeholder_across_a_title_and_an_introduction()
    {
        var session = Session();

        var titled = session.Redact("Mr Harrison called about the serial.").Text;
        var introduced = session.Redact("I'm Harrison again, same fault.").Text;
        var supplied = session.Redact("Josephine Smith asked for an update.").Text;

        Assert.Contains("[NAME_1]", titled, StringComparison.Ordinal);
        Assert.Contains("[NAME_1]", introduced, StringComparison.Ordinal);
        Assert.DoesNotContain("[NAME_2]", introduced, StringComparison.Ordinal);
        Assert.Contains("[NAME_2]", supplied, StringComparison.Ordinal);
    }

    /// <summary>
    /// The cost of the pass is measured here: a capitalised product, platform or day after a cue is
    /// not a person, and redacting it would take the fault's own subject away from the model.
    /// </summary>
    [Fact]
    public void A_product_name_is_not_a_person_even_after_a_cue()
    {
        var session = Session();
        const string Platform = "This is Windows 11 and the fan stops after a minute.";
        const string Product = "The Vertex Widget X1 is dead, and the VW-100 mount will not fit.";

        var platform = session.Redact(Platform);
        var product = session.Redact(Product);

        Assert.Equal(Platform, platform.Text);
        Assert.Empty(platform.Counts);

        Assert.Contains("Vertex Widget X1", product.Text, StringComparison.Ordinal);
        Assert.Contains("VW-100", product.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("[NAME_", product.Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// What the shorter deny-list costs, recorded here rather than discovered later: a capitalised
    /// ordinary word after a cue is now a person to this pass.
    /// </summary>
    /// <remarks>
    /// The list used to hold the sentence continuations ("Not", "Sorry", "Still", …), the weekdays
    /// and the months, and almost all of them only ever matched a word capitalised after "this is".
    /// The cue stayed and they went, because the cue is what catches "This is Marcus Webb" and a
    /// missed name is the failure this pass exists to prevent, while a masked "Sorry" costs the model
    /// one word of a sentence it can still read. Both halves are asserted so a later reader sees the
    /// trade was chosen: an introduction still redacts, and the continuation is now masked.
    /// </remarks>
    [Fact]
    public void A_capitalised_continuation_after_a_cue_is_masked_rather_than_kept()
    {
        var introduced = Session().Redact("This is Marcus Webb from the repair shop.").Text;
        var continuation = Session().Redact("I'm Sorry for the delay, the unit is still dead.").Text;

        // The half that matters: the cue still finds an introduction.
        Assert.Contains("[NAME_1]", introduced, StringComparison.Ordinal);
        Assert.DoesNotContain("Marcus", introduced, StringComparison.Ordinal);

        // The cost of the trim: "Sorry" names nobody, and nothing in the list says so any more.
        Assert.Contains("[NAME_1]", continuation, StringComparison.Ordinal);
        Assert.DoesNotContain("Sorry", continuation, StringComparison.Ordinal);
    }

    [Fact]
    public void A_serial_stated_in_an_introduction_is_still_kept()
    {
        var redacted = Session()
            .Redact("I'm Priya Raman, serial AX2-0001-0005, and it will not power on.").Text;

        Assert.Contains("AX2-0001-0005", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Priya", redacted, StringComparison.Ordinal);
    }

    /// <summary>
    /// Sentence-initial capitals are everywhere in a fault description, and most of them name a part
    /// rather than a person. Without a cue in front of it, a capital is not a name.
    /// </summary>
    [Fact]
    public void A_capitalised_word_that_names_nobody_is_left_alone()
    {
        const string Statement = "The Indicator stays dark. Call Support. Fan Does not spin.";

        var result = Session().Redact(Statement);

        Assert.Equal(Statement, result.Text);
        Assert.Empty(result.Counts);
    }

    /// <summary>
    /// The cue is matched without regard to case and the name after it is not: "I'm still waiting" is
    /// a sentence continuing, and only a capitalised word can be the person who is writing.
    /// </summary>
    [Fact]
    public void An_introduction_cue_in_front_of_an_ordinary_word_names_nobody()
    {
        const string Statement = "This is urgent, and I'm still waiting for a reply.";

        var result = Session().Redact(Statement);

        Assert.Equal(Statement, result.Text);
        Assert.Empty(result.Counts);
    }

    [Fact]
    public void Detection_sees_a_name_that_a_title_or_an_introduction_makes_explicit()
    {
        var session = Session();

        Assert.True(session.ContainsIdentifiers("Dr Ada Lovelace confirmed it"));
        Assert.True(session.ContainsIdentifiers("my name is Marcus Webb"));
        Assert.False(session.ContainsIdentifiers("This is Windows 11 and it fails"));
    }

    [Fact]
    public void A_name_a_recogniser_proposes_keeps_the_placeholder_a_supplied_name_gets()
    {
        var session = new PiiRedactor().BeginSession(customerNames: ["Harrison"]);

        var proposed = session.RedactNames("fitted by Harrison on Tuesday", ["Harrison"]);
        var supplied = session.Redact("Harrison called again");

        Assert.Contains("[NAME_1]", proposed.Text, StringComparison.Ordinal);
        Assert.Contains("[NAME_1]", supplied.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Harrison", proposed.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_role_word_in_front_of_a_proposed_name_does_not_protect_it()
    {
        var redactor = new PiiRedactor();

        var trimmed = redactor.BeginSession().RedactNames("checked by Engineer Mercer", ["Engineer Mercer"]);
        var refused = redactor.BeginSession().RedactNames("Fault Code", ["Fault Code"]);

        Assert.Contains("[NAME_1]", trimmed.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Mercer", trimmed.Text, StringComparison.Ordinal);

        // Nothing is left once the role words are gone, so the candidate is refused whole rather
        // than leaving "Code" behind as a name.
        Assert.Equal("Fault Code", refused.Text);
        Assert.Empty(refused.Counts);
    }

    [Fact]
    public void A_two_character_name_is_masked_and_a_name_past_the_length_bound_is_not()
    {
        var redactor = new PiiRedactor();

        // Two characters is where a Han name often sits, and it is the lower bound of the rule.
        var shortName = redactor.BeginSession().RedactNames("张伟 reported it", ["张伟"]);

        var atBound = new string('B', 64);
        var maskedAtBound = redactor.BeginSession().RedactNames("x " + atBound, [atBound]);

        var tooLong = new string('A', 65);
        var kept = redactor.BeginSession().RedactNames("x " + tooLong, [tooLong]);

        Assert.Contains("[NAME_1]", shortName.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(atBound, maskedAtBound.Text, StringComparison.Ordinal);
        Assert.Equal("x " + tooLong, kept.Text);
    }

    [Fact]
    public void A_supplied_customer_name_is_masked_whatever_its_case()
    {
        // People type their own name in lower case; the customer record does not.
        var result = new PiiRedactor()
            .BeginSession(customerNames: ["Josephine Smith"])
            .Redact("josephine smith called about the serial");

        Assert.Contains("[NAME_1]", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_blank_text_holds_no_identifier()
    {
        Assert.False(Session().ContainsIdentifiers("   "));
    }

    [Fact]
    public void A_value_seen_twice_is_counted_twice()
    {
        var result = Session().Redact("write to ada@example.com, or ada@example.com again");

        Assert.Equal(2, result.Counts["EMAIL"]);
    }

    [Theory]
    [InlineData("4111 1111 1111 1111")] // 16 digits
    [InlineData("4222 2222 2222 2")] // 13 digits, the shortest a card may be
    [InlineData("4012 8888 8888 1881")] // valid only if the doubled digit is really doubled
    [InlineData("3782 822463 10005")] // valid only if a doubled digit over nine loses nine
    public void A_valid_card_of_any_allowed_length_is_redacted(string card)
    {
        var result = new PiiRedactor().BeginSession().Redact(card);

        Assert.DoesNotContain(card, result.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("4222 2222 2222 2")] // 13 digits
    [InlineData("3782 822463 10005")] // 15 digits
    public void A_card_that_is_also_phone_shaped_is_still_counted_as_a_card(string card)
    {
        // Both are inside the phone pattern's 7..15 digit window, so the text alone cannot tell a
        // card from a phone: the count of each kind is what says which rule claimed it.
        var result = new PiiRedactor().BeginSession().Redact(card);

        Assert.Equal(1, result.Counts["CARD"]);
    }

    [Theory]
    [InlineData("5551234")] // 7 digits: the shortest a phone may be
    [InlineData("555123456789012")] // 15 digits: the longest, and not Luhn-valid, so not a card
    public void A_phone_at_either_length_bound_is_redacted(string number)
    {
        var result = new PiiRedactor().BeginSession().Redact(number);

        Assert.DoesNotContain(number, result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_value_that_merely_contains_a_protected_one_is_kept()
    {
        // IsProtected has three arms, and the one that matters here is the value containing the
        // protected serial: without it a serial with an appendix is treated as an identifier.
        var result = new PiiRedactor()
            .BeginSession(protectedValues: ["B-1234"])
            .Redact("the unit AB-1234 failed");

        Assert.Contains("AB-1234", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_address_written_with_extra_spaces_keeps_one_placeholder()
    {
        // The placeholder is keyed by the collapsed match, so the same address typed with two spaces
        // in one message and one in the next has to land on one index. The role-word trim re-splits a
        // name candidate and hides this; an address key reaches Collapse directly.
        var session = new PiiRedactor().BeginSession();

        var first = session.Redact("ship to 2210  Harrison Street").Text;
        var second = session.Redact("ship to 2210 Harrison Street").Text;

        Assert.Equal(first, second);
    }

    [Fact]
    public void A_dashed_order_of_digits_is_a_phone_rather_than_an_identifier()
    {
        // The serial pattern's dashed alternative is `\d{6,12}-[A-Z0-9]{2,8}`, which accepts an
        // all-digit right side: a token can match it while carrying no letter at all. The kind it is
        // counted under is what tells the two answers apart — refusing it here leaves the phone rule
        // to mask the number, accepting it makes it an identifier.
        var result = new PiiRedactor().BeginSession().Redact("order 123456-7890 shipped");

        Assert.Contains("[PHONE_1]", result.Text, StringComparison.Ordinal);
        Assert.Equal(1, result.Counts["PHONE"]);
        Assert.False(result.Counts.ContainsKey("IDENTIFIER"));
    }

    [Fact]
    public void An_identifier_needs_a_letter_and_a_digit()
    {
        var redactor = new PiiRedactor();

        // The pattern needs a separator: a bare letter-and-digit run is refused on purpose, so
        // "AB-1234" is the shape that reaches HasLetterAndDigit at all.
        var mixed = redactor.BeginSession().Redact("token AB-1234 was rejected");
        var lettersOnly = redactor.BeginSession().Redact("token ABCDEFGH was rejected");

        Assert.Contains("[IDENTIFIER_1]", mixed.Text, StringComparison.Ordinal);
        Assert.Equal("token ABCDEFGH was rejected", lettersOnly.Text);
    }

    [Fact]
    public void A_full_name_a_recogniser_proposes_is_masked_whole_even_when_a_shorter_name_arrives_first()
    {
        // The candidate list is the model's, so its order is the model's too. Longest first is what
        // keeps "Priya" from splitting "Priya Raman" into a placeholder and a leaked surname.
        var result = new PiiRedactor().BeginSession().RedactNames("Priya Raman called", ["Priya", "Priya Raman"]);

        Assert.Contains("[NAME_1]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Raman", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_code_fragment_the_role_word_trim_leaves_behind_is_not_a_name()
    {
        // Measured on the seam on 2026-12-06: the model answers "Fault Code E4", the trim strips the
        // two role words, and the fragment left over is a fault code the model needs to read.
        const string Text = "Fault Code E4 is shown and the unit is dark";

        var result = new PiiRedactor().BeginSession().RedactNames(Text, ["Fault Code E4"]);

        Assert.Equal(Text, result.Text);
        Assert.Empty(result.Counts);
    }

    [Fact]
    public void A_recogniser_cannot_mask_a_placeholder_or_a_value_the_task_needs()
    {
        // The second bracket token carries no index, so the digit rule alone would let it through:
        // refusing it is the work of the rule that says a bracket token is the redactor's own output,
        // and the row at `PiiRedactor.cs:307` in mutation/trials/name-pass.txt survived until this
        // case was here to kill it.
        const string Text = "the [EMAIL_1] and [REDACTED] went to Vertex Widget about SN-4X1 on Windows";

        var result = new PiiRedactor()
            .BeginSession(protectedValues: ["SN-4X1", "Vertex Widget"])
            .RedactNames(Text, ["[EMAIL_1]", "[REDACTED]", "Vertex Widget", "SN-4X1", "Windows", ""]);

        Assert.Equal(Text, result.Text);
        Assert.Empty(result.Counts);
    }
}
