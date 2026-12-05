using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AIEnabledRma.Domain.Abstractions;

namespace AIEnabledRma.Privacy;

/// <summary>
/// Pattern-based PII detection for text that is about to be sent to a model.
/// </summary>
/// <remarks>
/// Detection is deliberately conservative in one direction only: a false positive costs the model
/// a placeholder it can work around, while a false negative hands a customer's address to a
/// provider. Values are replaced, never added to a report; the caller receives counts by kind so
/// it can log "redacted 2 emails" without logging the emails.
///
/// Ordering matters. Email goes first because it contains an <c>@</c> nothing else wants; the card
/// before the phone because a card number is a long run of digits the phone pattern would happily
/// claim; the order-number pattern before the phone for the same reason, so <c>RMA-2026-00001</c>
/// stays one identifier rather than a phone number with a prefix; and the address before the phone
/// so a house number is not read as one.
/// </remarks>
public sealed partial class PiiRedactor : IPiiRedactor
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    public IPiiRedactionSession BeginSession(
        IEnumerable<string>? customerNames = null,
        IEnumerable<string>? protectedValues = null) =>
        new Session(customerNames, protectedValues);

    // ---------- recognisers ----------

    [GeneratedRegex(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex Email();

    /// <summary>Digit runs long enough to be a card, with or without grouping separators.</summary>
    [GeneratedRegex(
        @"(?<![\d])(?:\d[ \-]?){12,18}\d(?![\d])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex CardCandidate();

    /// <summary>SSN, national tax id, or any dashed number that is clearly an identifier.</summary>
    [GeneratedRegex(
        @"(?<![\dA-Za-z\-])\d{2,3}-\d{2,7}(?:-\d{2,4})?(?![\dA-Za-z\-])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex DashedIdentifier();

    /// <summary>A house number followed by a street name and a street suffix.</summary>
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])\d{1,6}[A-Za-z]?\s+(?:[A-Z][A-Za-z'.\-]+\s+){0,4}(?:street|avenue|road|lane|drive|boulevard|court|place|terrace|close|crescent|highway|parkway|square|way|row|walk|st\.?|ave\.?|rd\.?|ln\.?|dr\.?|blvd\.?|ct\.?|pl\.?|ter\.?|hwy\.?|pkwy\.?|sq\.?)(?![A-Za-z])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex NumberedAddress();

    /// <summary>"Harrison Street" with no house number, which is still an address in a sentence.</summary>
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(?:[A-Z][A-Za-z'\-]+\s+){1,3}(?:Street|Avenue|Road|Lane|Drive|Boulevard|Court|Place|Terrace|Close|Crescent|Highway|Parkway|Square|Way)(?![A-Za-z])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex StreetOnly();

    /// <summary>Serial-, order- and case-like tokens: letters and digits joined by a separator.</summary>
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(?:[A-Z]{2,5}[-–—]?\d{2,8}(?:[-–—]\d{2,8})*|\d{6,12}[-–—][A-Z0-9]{2,8})(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex SerialOrOrder();

    /// <summary>
    /// A word that can be somebody's name: one letter-led word, optionally hyphenated or carrying an
    /// apostrophe, and never a token with a digit in it. Being capitalised is the whole test, which
    /// is why this pass needs a cue in front of it rather than scanning every capital.
    /// </summary>
    /// <remarks>
    /// Three shapes, because English names do not put their only capital at the front of the word:
    /// a plain word (<c>Harrison</c>), one with an internal capital (<c>McDonald</c>,
    /// <c>MacLeod</c>), and one that leads with a single capital before its apostrophe
    /// (<c>O'Brien</c>, <c>D'Angelo</c>). Each takes the same hyphen-or-apostrophe tail, so
    /// <c>Anne-Marie</c> and <c>O'Brien</c> are one word rather than a name and the fragment beside
    /// it. The group is not optional decoration: this constant is concatenated into two cue
    /// patterns, and an ungrouped alternation would bind the words that follow the name to its last
    /// branch only. A single <c>[A-Z][a-z]+</c> could not span <c>Mc|Donald</c> or an <c>O</c> with
    /// no lowercase after it, so the trailing boundary check failed and the whole word was skipped —
    /// the pass then redacted nothing, which is the failure that looks like a working redactor. The
    /// typographic apostrophe is accepted as well as the straight one, because a phone keyboard
    /// produces the first.
    /// </remarks>
    private const string NameWord =
        @"(?:[A-Z][a-z]+"              // Harrison, Anne
        + @"|[A-Z][a-z]*[A-Z][a-z]+"   // McDonald, MacLeod, DeVries
        + @"|[A-Z]['’][A-Z][a-z]+)"    // O'Brien, D'Angelo
        + @"(?:[-'’][A-Za-z][a-z]+)*"; // the tail: -Marie, 's

    /// <summary>
    /// "Mr Harrison", "Dr. Ada Lovelace": a title is a person by construction, so the words after it
    /// are a name and no model is needed to decide that. Up to three words, because "Dr Ada Lovelace"
    /// is one person and "Mrs Van Der Berg" is another.
    /// </summary>
    /// <remarks>
    /// The title is replaced with the name rather than kept: leaving "Mr." beside a placeholder tells
    /// the model nothing it needs for a fault, and a title word is not itself an identifier.
    /// </remarks>
    [GeneratedRegex(
        @"(?<![A-Za-z])(?:Mr|Mrs|Ms|Mx|Miss|Dr|Prof|Sir|Dame|Rev)\.?[ 	]+(?<name>"
        + NameWord + @"(?:[ 	]+" + NameWord + @"){0,2})(?![A-Za-z])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex TitledName();

    /// <summary>
    /// "my name is Marcus Webb", "I'm Priya Raman", "this is…": the customer introducing themselves.
    /// The cue is matched without regard to case, because people type "i'm", while the name after it
    /// stays case-sensitive — an introduction to "still" or "urgent" is a sentence, not a person.
    /// </summary>
    [GeneratedRegex(
        @"(?<![A-Za-z])(?i:my name is|my name's|i'm|i’m|i am|this is|call me)[ 	]+(?<name>"
        + NameWord + @"(?:[ 	]+" + NameWord + @"){0,2})(?![A-Za-z])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex IntroducedName();

    /// <summary>
    /// Words that come after a cue without naming anybody. The cue pattern cannot tell "This is
    /// Windows 11" from "This is Marcus Webb", so the first word of the candidate decides: a
    /// capitalised platform, vendor or fault noun is not a person, and a name pass that redacted
    /// them would cost the model the platform the fault is on.
    /// </summary>
    /// <remarks>
    /// A deny-list is the deterministic way to keep the pass narrow. What it cannot do is recognise a
    /// name that is spelled like a product nobody listed, or one introduced in another language —
    /// that is the part a local NER model would have to do.
    ///
    /// It holds only those two kinds now. It used to carry the sentence continuations ("Not",
    /// "Sorry", "Still", …), the weekdays and the months as well — more than half the list — and
    /// almost all of them only ever matched a word the writer happened to capitalise after
    /// "this is". The cue is the part worth keeping, because it is what catches "This is Marcus
    /// Webb" and a missed name is the failure this pass exists to prevent; the entries that only
    /// served capitalised continuations were the machinery this list was mostly made of, and they
    /// are gone. The cost is a placeholder where an ordinary word was capitalised after a cue, which
    /// `A_capitalised_continuation_after_a_cue_is_masked_rather_than_kept` records.
    /// </remarks>
    private static readonly HashSet<string> NotAName = new(StringComparer.OrdinalIgnoreCase)
    {
        // Platforms, vendors and standards.
        "Windows", "Mac", "MacBook", "Linux", "Android", "iPhone", "iPad", "Chrome", "Edge", "Firefox",
        "Excel", "Word", "Outlook", "Teams", "Zoom", "Google", "Amazon", "Samsung", "Apple",
        "Microsoft", "Dell", "Lenovo", "Intel", "NVIDIA", "USB", "HDMI", "Bluetooth", "PDF",

        // Fault nouns: the labels a fault description is written in.
        "Fault", "Error", "Code", "Serial", "Model", "Order", "Unit", "Device", "Product", "Support",
        "Engineer", "Technician", "Customer", "Case", "Ticket", "Address", "Phone", "Email",
        "Invoice", "Warranty",
    };

    /// <summary>Phone numbers in the shapes people write them.</summary>
    [GeneratedRegex(
        @"(?<![\w+])(?:\+\d{1,3}[\s.\-]?)?(?:\(\d{1,4}\)[\s.\-]?)?\d[\d\s.\-()]{5,}\d(?![\w])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex Phone();

    private sealed class Session : IPiiRedactionSession
    {
        private readonly ConcurrentDictionary<(string Kind, string Key), int> _assigned = new();
        private readonly ConcurrentDictionary<string, int> _next = new(StringComparer.Ordinal);
        private readonly IReadOnlyList<string> _names;
        private readonly IReadOnlyList<string> _protected;

        public Session(IEnumerable<string>? customerNames, IEnumerable<string>? protectedValues)
        {
            _names = (customerNames ?? [])
                .Select(n => n?.Trim())
                .Where(n => !string.IsNullOrWhiteSpace(n) && n!.Length >= 2)
                .Select(n => n!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(n => n.Length)
                .ToList();

            _protected = (protectedValues ?? [])
                .Select(v => v?.Trim())
                .Where(v => !string.IsNullOrWhiteSpace(v) && v!.Length >= 3)
                .Select(v => v!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public PiiRedactionResult Redact(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return new PiiRedactionResult(text ?? string.Empty, new Dictionary<string, int>());
            }

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var result = text;

            result = Substitute(result, Email(), "EMAIL", m => m.Value.ToLowerInvariant(), counts);
            result = Substitute(
                result,
                CardCandidate(),
                "CARD",
                m => Digits(m.Value),
                counts,
                m => IsLuhnValid(m.Value) && Digits(m.Value).Length is >= 13 and <= 19);

            // A dashed identifier can be a tax id ("99-1234567") or a social security number; both
            // are identity, and neither is needed to diagnose a fault.
            result = Substitute(result, DashedIdentifier(), "ID", m => Digits(m.Value), counts);

            result = Substitute(result, NumberedAddress(), "ADDRESS", Normalize, counts);
            result = Substitute(result, StreetOnly(), "ADDRESS", Normalize, counts);

            result = Substitute(
                result,
                SerialOrOrder(),
                "IDENTIFIER",
                m => m.Value.ToUpperInvariant(),
                counts,
                m => !IsProtected(m.Value) && HasLetterAndDigit(m.Value));

            result = Substitute(
                result,
                Phone(),
                "PHONE",
                m => Digits(m.Value),
                counts,
                // The serial was protected above, and its digit half looks like a phone number.
                // Without this guard the serial survives the identifier pass and is then eaten
                // by the phone pass, which is the one thing the policy needs to keep.
                m => !IsProtected(m.Value) && IsPhoneShaped(m.Value));

            // The deterministic half of the name problem. A title or an introduction names a person
            // by construction, so these are found without a model; a name typed into a fault
            // description with no cue in front of it is still somebody's name and still needs one.
            result = RedactNamePass(result, TitledName(), counts);
            result = RedactNamePass(result, IntroducedName(), counts);

            foreach (var name in _names)
            {
                result = SubstituteName(result, name, counts);
            }

            return new PiiRedactionResult(result, counts);
        }

        /// <summary>
        /// Masks the names a recogniser proposed. The candidate is checked rather than trusted: a
        /// model that answered with a placeholder, a protected serial or a vendor name would
        /// otherwise turn something the model needs into a person who was never there, and a
        /// candidate longer than a name is not one.
        /// </summary>
        public PiiRedactionResult RedactNames(string text, IEnumerable<string> names)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(text) || names is null)
            {
                return new PiiRedactionResult(text ?? string.Empty, counts);
            }

            var candidates = names
                .Select(name => TrimLeadingRoleWords(Collapse(name ?? string.Empty)))
                .Where(IsRecognisableName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                // Longest first, so a full name is one placeholder rather than a surname inside a
                // name that a shorter candidate would have split.
                .OrderByDescending(name => name.Length)
                .ToList();

            var result = text;
            foreach (var name in candidates)
            {
                result = SubstituteName(result, name, counts);
            }

            return new PiiRedactionResult(result, counts);
        }

        /// <summary>
        /// Drops the role word in front of a proposed name: a model shown "checked by Engineer
        /// Mercer" answers "Engineer Mercer", and the deny-list that stops "Engineer" being a name
        /// was rejecting the surname with it. Measured on 2026-12-06: that was the one cue-less case
        /// of six the pass still missed. The last word is never dropped, so a candidate made only of
        /// role words ("Fault Code") still reaches <see cref="IsRecognisableName"/> and is refused.
        /// </summary>
        private static string TrimLeadingRoleWords(string candidate)
        {
            var words = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var start = 0;

            while (start < words.Length - 1 && NotAName.Contains(words[start]))
            {
                start++;
            }

            return string.Join(' ', words[start..]);
        }

        private bool IsRecognisableName(string candidate) =>
            candidate.Length is >= 2 and <= 64
            // A placeholder is the redactor's own output. Masking it would erase the kind the model
            // was told about and leave a person's name in its place.
            && candidate.IndexOfAny(['[', ']']) < 0
            // A remainder of digits or punctuation is neither a name nor worth a placeholder.
            && candidate.Any(char.IsLetter)
            // No name in any script carries a digit, and the role-word trim below can leave a code
            // fragment behind: asked about "Fault Code E4", the model answers "Fault Code E4", the
            // trim strips "Fault" and "Code", and "E4" would otherwise have been masked as a person
            // — measured on 2026-12-06 as the pass's only false positive in seven name-free statements.
            && !candidate.Any(char.IsDigit)
            && LooksLikeAName(candidate);

        private string SubstituteName(string text, string name, IDictionary<string, int> counts) =>
            Substitute(
                text,
                new Regex(
                    $@"(?<![A-Za-z0-9]){Regex.Escape(name)}(?![A-Za-z0-9])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    MatchTimeout),
                "NAME",
                _ => name.ToLowerInvariant(),
                counts);

        /// <summary>
        /// Replaces a titled or introduced name with a <c>NAME</c> placeholder, keyed by the name
        /// itself so the same person keeps one placeholder whether they arrived through a title or an
        /// introduction — and so a name the caller also supplied collapses onto the same index.
        /// </summary>
        private string RedactNamePass(string text, Regex pattern, IDictionary<string, int> counts) =>
            Substitute(
                text,
                pattern,
                "NAME",
                match => Collapse(match.Groups["name"].Value).ToLowerInvariant(),
                counts,
                match => LooksLikeAName(match.Groups["name"].Value));

        private bool LooksLikeAName(string name)
        {
            var candidate = Collapse(name);
            if (candidate.Length == 0 || IsProtected(candidate))
            {
                return false;
            }

            var first = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            return !NotAName.Contains(first);
        }

        public bool ContainsIdentifiers(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            // A probe session: detection must not consume placeholder numbers from the live one.
            var probe = new Session(_names, _protected);
            return !string.Equals(probe.Redact(text).Text, text, StringComparison.Ordinal);
        }

        private string Substitute(
            string text,
            Regex pattern,
            string kind,
            Func<Match, string> key,
            IDictionary<string, int> counts,
            Func<Match, bool>? accept = null) =>
            pattern.Replace(text, match =>
            {
                if (accept is not null && !accept(match))
                {
                    return match.Value;
                }

                var value = key(match);
                if (string.IsNullOrWhiteSpace(value))
                {
                    return match.Value;
                }

                var index = _assigned.GetOrAdd(
                    (kind, value),
                    _ => _next.AddOrUpdate(kind, 1, (_, current) => current + 1));

                counts[kind] = counts.TryGetValue(kind, out var seen) ? seen + 1 : 1;
                return $"[{kind}_{index}]";
            });

        private bool IsProtected(string value) =>
            _protected.Any(p =>
                string.Equals(p, value.Trim(), StringComparison.OrdinalIgnoreCase)
                // Either direction: a fragment of the serial must be kept, and so must a value
                // that merely contains it.
                || value.Contains(p, StringComparison.OrdinalIgnoreCase)
                || p.Contains(value.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Luhn check digit. Without it, every long number in a fault description — a firmware
        /// build, a batch code — would be redacted as a card and the model would lose the detail
        /// it needs; with it, the false positives are rare enough to accept the false negatives.
        /// </summary>
        private static bool IsLuhnValid(string candidate)
        {
            var digits = Digits(candidate);
            if (digits.Length < 13)
            {
                return false;
            }

            var sum = 0;
            var doubleIt = false;
            for (var i = digits.Length - 1; i >= 0; i--)
            {
                var digit = digits[i] - '0';
                if (doubleIt)
                {
                    digit *= 2;
                    if (digit > 9)
                    {
                        digit -= 9;
                    }
                }

                sum += digit;
                doubleIt = !doubleIt;
            }

            return sum % 10 == 0;
        }

        private static bool IsPhoneShaped(string raw)
        {
            var digits = Digits(raw);
            if (digits.Length is < 7 or > 15)
            {
                return false;
            }

            // A date or a time is not a phone number, and redacting them loses the fault date the
            // customer was describing.
            var trimmed = raw.Trim();
            if (trimmed.Contains(':')
                || DateOnlyRegex().IsMatch(trimmed)
                || YearOnlyRegex().IsMatch(trimmed))
            {
                return false;
            }

            return true;
        }

        private static bool HasLetterAndDigit(string value) =>
            value.Any(char.IsAsciiLetter) && value.Any(char.IsAsciiDigit);

        private static string Normalize(Match match) => Collapse(match.Value).ToLowerInvariant();

        private static string Collapse(string value) =>
            string.Join(' ', value.Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        private static string Digits(string value) => new(value.Where(char.IsAsciiDigit).ToArray());
    }

    [GeneratedRegex(@"^\d{4}[-/.]\d{1,2}[-/.]\d{1,2}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex DateOnlyRegex();

    [GeneratedRegex(@"^(19|20)\d{2}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex YearOnlyRegex();
}
