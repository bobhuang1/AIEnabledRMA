using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AIEnabledRma.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;

namespace AIEnabledRma.Tests;

/// <summary>
/// Drives the customer's problem step in a real browser and reads the answer the assistant produced.
/// </summary>
/// <remarks>
/// <c>scripts/smoke-front-door.sh</c> calls the endpoints with curl, and that is all it can do: no
/// JavaScript runs, the antiforgery token the form carries is never round-tripped, and the page the
/// customer actually reacts to is never rendered. This suite boots the real Web host on a loopback
/// port, opens the site in a Chromium-based browser the machine already has, types a fault the way a
/// customer would, submits the form, and asserts on the answer text in the rendered document.
///
/// Three things have to exist for it to run, and each is a skip rather than a failure when it does
/// not: PostgreSQL (the wizard's steps are stored), a built Web host, and a browser. CI runs the suite
/// in the SDK container, which has no browser, so there it skips; a workstation with Edge or Chrome
/// runs it.
///
/// The Stripe Elements card form is in the tree behind <c>Payments:Provider=stripe</c> and
/// <c>Payments:Stripe:PublishableKey</c>. The browser test proves it without a Stripe account by
/// serving a local <c>js.stripe.com</c> stub and a local Stripe PaymentIntents stub, so the card
/// form's own script, the hidden field it fills and the server's gateway call are all exercised.
/// The live Stripe test-mode run still waits on the owner's account and keys.
/// </remarks>
public sealed class BrowserChatTests : IAsyncLifetime
{
    private const string CustomerEmail = "j.smith@example.com";

    /// <summary>A serial the seeder creates, so the start step reaches the problem step.</summary>
    private const string EligibleSerial = "AX2-0001-0001";

    /// <summary>
    /// A statement the deterministic problem rules refuse, so the answer is rendered on the outcome
    /// page instead of handing the customer to the next step. It also carries a fault the corpus
    /// documents, so the assistant has something to cite.
    /// </summary>
    private const string Statement = "I spilled water on it and now it will not power on.";

    /// <summary>
    /// A serial the seeder ships outside its warranty but inside the return window, so the wizard
    /// quotes a paid repair: the one path that reaches the payment page.
    /// </summary>
    private const string PaidRepairSerial = "AX2-0001-0005";

    /// <summary>
    /// A fault the problem rules do not refuse. The return continues to the details step, which is
    /// where the answer has to be waiting.
    /// </summary>
    private const string UnresolvedStatement = "The screen stays black although the fan is running.";

    private const string Address = "Unit 4, Kingsway Court, Leeds LS1 2AB";

    /// <summary>
    /// A local stand-in for Stripe.js. It defines just the API the page uses: Stripe(key),
    /// elements().create('card').mount(selector), and createPaymentMethod resolving with a
    /// PaymentMethod id. The page's own payment-elements.js is what runs against it.
    /// </summary>
    private const string StripeStubScript = """
        window.__stripeStub = { key: null, mounted: null };
        window.Stripe = function (key) {
            window.__stripeStub.key = key;
            return {
                elements: function () {
                    return {
                        create: function () {
                            return {
                                mount: function (selector) {
                                    window.__stripeStub.mounted = selector;
                                    var host = document.querySelector(selector);
                                    if (host) { host.textContent = 'Local Stripe stub card field'; }
                                }
                            };
                        }
                    };
                },
                createPaymentMethod: function () {
                    return Promise.resolve({ paymentMethod: { id: 'pm_local_stub_card' } });
                }
            };
        };
        """;

    private static readonly DateOnly SeedAnchor = DateOnly.FromDateTime(DateTime.UtcNow);

    private readonly LiveDatabase _database = new("rma_browser_test", MigrateAndSeedTemplate);
    private WebHost? _host;

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        await _database.DisposeAsync();
    }

    /// <summary>
    /// Migrates and seeds the template the test's database is copied from, the same way
    /// <c>WebWizardTests</c> does: the state the deployment runbook leaves behind.
    /// </summary>
    private static async Task MigrateAndSeedTemplate(RmaDbContext db)
    {
        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        await DemoDataSeeder.SeedAsync(db, TestContext.Current.CancellationToken, SeedAnchor);
    }

    [Fact(Timeout = 240_000)]
    public async Task The_customer_types_a_problem_and_the_answer_arrives_in_the_browser()
    {
        await using var session = await OpenAsync(TestContext.Current.CancellationToken);
        var page = session.Page;

        await BeginAsync(page, EligibleSerial);

        // Step 2: the problem, typed into the page the customer sees.
        await page.FillAsync("textarea[name='Statement']", Statement);
        await SubmitAsync(page);

        // The submit ends the wizard at the problem step when the rules refuse the fault, and the
        // answer arrives on that rendered page. Waiting on the heading is waiting on the server's
        // reply, not on a fixed delay.
        await WaitForTextAsync(page, "What we found");

        var answer = await page.InnerTextAsync("body");

        // The answer is the assistant's, rendered from the pipeline's verdict: the heading, the
        // summary it wrote, and at least one verified article it cited.
        Assert.Contains("What we found", answer, StringComparison.Ordinal);
        Assert.Contains("We cannot take this return", answer, StringComparison.Ordinal);
        Assert.Matches(@"kb-\d{4}", answer);

        // And the page ran its own scripts without a browser error: this is the half a request/response
        // test cannot see.
        Assert.Empty(session.Errors);
    }

    /// <summary>
    /// The whole wizard in a browser: a paid repair from the problem step to the confirmation page.
    /// </summary>
    /// <remarks>
    /// <c>WebWizardTests</c> walks the same path with an HTTP client and proves the state machine. This
    /// is the other half: the details page shows the answer it carries, every button submits the form
    /// it is on, the payment page takes a token, and the confirmation page prints the charge before the
    /// final click. A page that renders but does not submit is invisible to the HTTP test.
    /// </remarks>
    [Fact(Timeout = 300_000)]
    public async Task A_paid_repair_is_authorised_and_confirmed_in_the_browser()
    {
        await using var session = await OpenAsync(TestContext.Current.CancellationToken);
        var page = session.Page;

        await BeginAsync(page, PaidRepairSerial);

        // The fault does not end the return, so the answer travels with it to the details step.
        await page.FillAsync("textarea[name='Statement']", UnresolvedStatement);
        await SubmitAsync(page);
        await WaitForTextAsync(page, "Describe the problem");

        var details = await page.InnerTextAsync("body");
        Assert.Contains("What we found", details, StringComparison.Ordinal);
        Assert.Contains("If none of these fixes it", details, StringComparison.Ordinal);

        await page.FillAsync("textarea[name='Lines[0].Description']", "Screen stays black although the fan is running.");
        await page.FillAsync("input[name='Lines[0].WhatCustomerTried']", "Reseated the cable and tried a second outlet.");
        await SubmitAsync(page);

        // Shipping, then the payment page: a paid repair cannot be confirmed before it is authorised.
        await WaitForTextAsync(page, "Where should we send the replacement?");
        Assert.Contains("/RmaWizard/Shipping/", page.Url, StringComparison.OrdinalIgnoreCase);

        await page.FillAsync("input[name='FreeTextAddress']", Address);
        await SubmitAsync(page);

        await WaitForTextAsync(page, "One more step");
        Assert.Contains("/RmaWizard/Payment/", page.Url, StringComparison.OrdinalIgnoreCase);

        await page.FillAsync("input[name='PaymentMethodToken']", "tok_test");
        await SubmitAsync(page);

        // The review page states the charge it will take, in the product's own currency.
        await WaitForTextAsync(page, "Check this over");
        var review = await page.InnerTextAsync("body");
        Assert.Contains("Repair fee", review, StringComparison.Ordinal);
        Assert.Contains("69.00 USD", review, StringComparison.Ordinal);

        await SubmitAsync(page);
        await WaitForTextAsync(page, "Confirmed");

        Assert.Contains("confirmed", await page.InnerTextAsync("body"), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(session.Errors);
    }

    /// <summary>
    /// The Stripe Elements form in a browser, with no Stripe account and no network. The page loads
    /// the real <c>payment-elements.js</c>; only <c>js.stripe.com</c> is answered by a local stub
    /// that mounts a card field and returns a PaymentMethod id. The server then calls a local
    /// PaymentIntents stub, so the test proves the whole card path up to the review page.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task The_stripe_elements_form_posts_the_payment_method_to_the_local_stripe_stub()
    {
        string? stripeAuthorization = null;
        string? stripeBody = null;

        await using var stripeApi = new TestHttpServer(request =>
        {
            if (request.Method == "POST" && request.Path == "/v1/payment_intents")
            {
                stripeAuthorization = request.Header("Authorization");
                stripeBody = request.Body;

                return TestHttpResponse.Json(
                    """{"id":"pi_local_stub","status":"requires_capture","amount":6900,"currency":"usd","metadata":{"purpose":"Deposit"}}""");
            }

            return TestHttpResponse.Json("""{"error":{"message":"unexpected request"}}""", 404);
        });

        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Payments__Provider"] = "stripe",
            ["Payments__Stripe__SecretKey"] = "sk_test_local_stub",
            ["Payments__Stripe__WebhookSecret"] = "whsec_local_stub",
            ["Payments__Stripe__PublishableKey"] = "pk_test_local_stub",
            ["Payments__Stripe__BaseUrl"] = stripeApi.Url + "/",
        };

        await using var session = await OpenAsync(TestContext.Current.CancellationToken, environment);
        var page = session.Page;

        await page.RouteAsync("https://js.stripe.com/**", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 200,
            ContentType = "application/javascript",
            Body = StripeStubScript,
        }));

        await BeginAsync(page, PaidRepairSerial);

        await page.FillAsync("textarea[name='Statement']", UnresolvedStatement);
        await SubmitAsync(page);
        await WaitForTextAsync(page, "Describe the problem");

        await page.FillAsync("textarea[name='Lines[0].Description']", "Screen stays black although the fan is running.");
        await page.FillAsync("input[name='Lines[0].WhatCustomerTried']", "Reseated the cable and tried a second outlet.");
        await SubmitAsync(page);

        await WaitForTextAsync(page, "Where should we send the replacement?");
        await page.FillAsync("input[name='FreeTextAddress']", Address);
        await SubmitAsync(page);

        await WaitForTextAsync(page, "One more step");
        Assert.Contains("/RmaWizard/Payment/", page.Url, StringComparison.OrdinalIgnoreCase);

        // The real page script loaded js.stripe.com through the route stub and mounted the card
        // field into the page's own container.
        await WaitForTextAsync(page, "Local Stripe stub card field");
        Assert.Equal("pk_test_local_stub", await page.EvaluateAsync<string>("window.__stripeStub.key"));
        Assert.Equal("#card-element", await page.EvaluateAsync<string>("window.__stripeStub.mounted"));
        Assert.True(await page.EvaluateAsync<bool>("document.querySelector(\"input[name='PaymentMethodToken']\").type === 'hidden'"));

        await SubmitAsync(page);

        // The stub's PaymentMethod id went through the hidden field to the gateway, and the review
        // page shows the charge the return will take.
        await WaitForTextAsync(page, "Check this over");
        Assert.Contains("69.00 USD", await page.InnerTextAsync("body"), StringComparison.Ordinal);

        Assert.Equal("Bearer sk_test_local_stub", stripeAuthorization);
        Assert.NotNull(stripeBody);
        Assert.Contains("payment_method=pm_local_stub_card", stripeBody, StringComparison.Ordinal);
        Assert.Contains("capture_method=manual", stripeBody, StringComparison.Ordinal);
        Assert.Contains("amount=6900", stripeBody, StringComparison.Ordinal);
        Assert.Empty(session.Errors);
    }

    /// <summary>
    /// Walks the paid path in the browser and audits every rendered page against the accessibility
    /// baseline: language, title, one visible h1, no skipped heading level, accessible names on
    /// controls, links and buttons, captioned tables, alt text on images, no positive tabindex and
    /// no duplicate ids.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task Every_wizard_page_meets_the_accessibility_baseline_in_the_browser()
    {
        await using var session = await OpenAsync(TestContext.Current.CancellationToken);
        var page = session.Page;

        // The 30 s default page load timed out on a busy host when four test shards ran at once,
        // so the first load gets the same longer wait as the text waits below.
        await page.GotoAsync("/RmaWizard/Start", new PageGotoOptions { Timeout = 120_000 });
        await AuditAccessibilityAsync(page, "Start");

        await page.FillAsync("input[name='Customer']", CustomerEmail);
        await page.FillAsync("textarea[name='Identifiers']", PaidRepairSerial);
        await SubmitAsync(page);

        await page.WaitForSelectorAsync("input[name='customerId']");
        await AuditAccessibilityAsync(page, "ChooseCustomer");

        await page.CheckAsync("input[name='customerId']");
        await page.ClickAsync("button:has-text('Use this account')");
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        await WaitForTextAsync(page, "What is going wrong?");
        await AuditAccessibilityAsync(page, "Triage");

        await page.FillAsync("textarea[name='Statement']", UnresolvedStatement);
        await SubmitAsync(page);

        await WaitForTextAsync(page, "Describe the problem");
        await AuditAccessibilityAsync(page, "Problems");

        await page.FillAsync("textarea[name='Lines[0].Description']", "Screen stays black although the fan is running.");
        await page.FillAsync("input[name='Lines[0].WhatCustomerTried']", "Reseated the cable and tried a second outlet.");
        await SubmitAsync(page);

        await WaitForTextAsync(page, "Where should we send the replacement?");
        await AuditAccessibilityAsync(page, "Shipping");

        await page.FillAsync("input[name='FreeTextAddress']", Address);
        await SubmitAsync(page);

        await WaitForTextAsync(page, "One more step");
        await AuditAccessibilityAsync(page, "Payment");

        await page.FillAsync("input[name='PaymentMethodToken']", "tok_test");
        await SubmitAsync(page);

        await WaitForTextAsync(page, "Check this over");
        await AuditAccessibilityAsync(page, "Confirm");

        await SubmitAsync(page);
        await WaitForTextAsync(page, "Your return is confirmed");
        await AuditAccessibilityAsync(page, "Outcome");

        Assert.Empty(session.Errors);
    }

    private static async Task AuditAccessibilityAsync(IPage page, string step)
    {
        var issues = await page.EvaluateAsync<string[]>("""
            () => {
            const issues = [];
            const root = document.documentElement;

            if (!root.getAttribute('lang')) issues.push('html has no lang attribute');
            if (!document.title.trim()) issues.push('document has no title');

            const visible = el => {
                const style = getComputedStyle(el);
                const rect = el.getBoundingClientRect();
                return style.display !== 'none' && style.visibility !== 'hidden' && rect.width > 0 && rect.height > 0;
            };

            const h1s = [...document.querySelectorAll('h1')].filter(visible);
            if (h1s.length !== 1) issues.push(`expected one visible h1, found ${h1s.length}`);

            const headings = [...document.querySelectorAll('h1,h2,h3,h4,h5,h6')].filter(visible);
            let previous = 0;
            for (const heading of headings) {
                const level = Number(heading.tagName.slice(1));
                if (previous > 0 && level > previous + 1) {
                    issues.push(`heading level skipped from h${previous} to h${level}: ${heading.textContent.trim().slice(0, 40)}`);
                }
                previous = level;
            }

            const accessibleName = el => {
                if (el.getAttribute('aria-label')) return el.getAttribute('aria-label').trim();
                const labelledBy = el.getAttribute('aria-labelledby');
                if (labelledBy) {
                    const text = labelledBy.split(/\s+/).map(id => document.getElementById(id)?.textContent ?? '').join(' ').trim();
                    if (text) return text;
                }
                if (el.labels && el.labels.length > 0) {
                    const text = [...el.labels].map(label => label.textContent ?? '').join(' ').trim();
                    if (text) return text;
                }
                return (el.textContent ?? '').trim() || (el.getAttribute('title') ?? '').trim();
            };

            for (const control of document.querySelectorAll('input:not([type="hidden"]), select, textarea')) {
                if (visible(control) && !accessibleName(control)) {
                    issues.push(`form control has no accessible name: ${control.outerHTML.slice(0, 80)}`);
                }
            }

            for (const button of document.querySelectorAll('button')) {
                if (visible(button) && !accessibleName(button)) {
                    issues.push(`button has no accessible name: ${button.outerHTML.slice(0, 80)}`);
                }
            }

            for (const link of document.querySelectorAll('a[href]')) {
                if (visible(link) && !accessibleName(link)) {
                    issues.push(`link has no accessible name: ${link.outerHTML.slice(0, 80)}`);
                }
            }

            for (const table of document.querySelectorAll('table')) {
                const caption = table.querySelector('caption')?.textContent?.trim();
                const label = table.getAttribute('aria-label')?.trim();
                const labelledBy = table.getAttribute('aria-labelledby')?.trim();
                if (!caption && !label && !labelledBy) {
                    issues.push(`table has no caption or aria-label: ${table.outerHTML.slice(0, 80)}`);
                }
            }

            for (const image of document.querySelectorAll('img')) {
                if (!image.hasAttribute('alt')) issues.push(`image has no alt attribute: ${image.outerHTML.slice(0, 80)}`);
            }

            for (const element of document.querySelectorAll('[tabindex]')) {
                if (Number(element.getAttribute('tabindex')) > 0) {
                    issues.push(`positive tabindex on element: ${element.outerHTML.slice(0, 80)}`);
                }
            }

            const ids = new Map();
            for (const element of document.querySelectorAll('[id]')) {
                const id = element.id;
                if (!id) continue;
                ids.set(id, (ids.get(id) ?? 0) + 1);
            }
            for (const [id, count] of ids) {
                if (count > 1) issues.push(`duplicate id: ${id} (${count} times)`);
            }

            return issues;
            }
            """);

        Assert.True(
            issues.Length == 0,
            $"{step} at {page.Url} has accessibility issues:{Environment.NewLine}{string.Join(Environment.NewLine, issues)}");
    }

    /// <summary>
    /// The host and a browser, or a skip. The browser is checked first, so a machine without one does
    /// not start a database connection and a host it cannot use.
    /// </summary>
    private async Task<BrowserSession> OpenAsync(
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var browserPath = InstalledBrowser();

        if (browserPath is null)
        {
            Assert.Skip(
                "No Chromium-based browser is installed on this machine, or RMA_BROWSER_PATH does not point at one. "
                + "The browser test needs one; the smoke script covers the same host without JavaScript.");
        }

        _host = new WebHost(_database.ConnectionString, environment);
        await _host.StartAsync(cancellationToken);

        return await BrowserSession.OpenAsync(browserPath, _host.BaseUrl);
    }

    /// <summary>
    /// The start page and the chooser, filled and submitted by the browser, so the antiforgery token
    /// and the form's own POST are exercised rather than replayed with an HTTP client.
    /// </summary>
    private static async Task BeginAsync(IPage page, string serial)
    {
        // A 30 s default page load timed out on a busy host with four shards running; the wait is
        // longer for the same reason the text waits below are.
        await page.GotoAsync("/RmaWizard/Start", new PageGotoOptions { Timeout = 120_000 });
        await page.FillAsync("input[name='Customer']", CustomerEmail);
        await page.FillAsync("textarea[name='Identifiers']", serial);
        await SubmitAsync(page);

        // A visitor whose address matches an account is shown the chooser: the account is picked
        // there, never inferred from the address alone. The browser takes that step too.
        if (page.Url.Contains("/RmaWizard/ChooseCustomer", StringComparison.OrdinalIgnoreCase))
        {
            await page.CheckAsync("input[name='customerId']");
            await page.ClickAsync("button:has-text('Use this account')");
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        }

        if (!page.Url.Contains("/RmaWizard/Triage/", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Fail($"the start step did not reach the problem step: {page.Url}{Environment.NewLine}{await StoryAsync(page)}");
        }
    }

    /// <summary>Press the page's one submit button, and wait until the navigation settles.</summary>
    private static async Task SubmitAsync(IPage page)
    {
        await page.ClickAsync("button[type='submit']");
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
    }

    /// <summary>
    /// Wait for text the next page renders, and fail with what the page actually showed when it never
    /// arrives.
    /// </summary>
    private static async Task WaitForTextAsync(IPage page, string text)
    {
        try
        {
            await page.WaitForSelectorAsync($"text={text}", new PageWaitForSelectorOptions
            {
                Timeout = 120_000,
            });
        }
        catch (TimeoutException)
        {
            Assert.Fail($"\"{text}\" was not rendered at {page.Url}:{Environment.NewLine}{await StoryAsync(page)}");
        }
    }

    /// <summary>
    /// The browser this machine has, or null. <c>RMA_BROWSER_PATH</c> wins when it points at a file,
    /// so a machine with a browser somewhere unusual does not have to move it.
    /// </summary>
    /// <remarks>
    /// A file being present is not enough. On Ubuntu the <c>chromium</c> package installs a stub that
    /// prints "requires the chromium snap" and exits 1, and a container has no snap. So each candidate
    /// is run with <c>--version</c> and only one that answers is used; the rest are the same as absent.
    /// That is what makes the skip honest rather than a launch failure dressed up as one.
    /// </remarks>
    private static string? InstalledBrowser()
    {
        var configured = Environment.GetEnvironmentVariable("RMA_BROWSER_PATH");

        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Usable(configured) ? configured : null;
        }

        string[] candidates = OperatingSystem.IsWindows()
            ?
            [
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            ]
            :
            [
                "/usr/bin/microsoft-edge",
                "/usr/bin/google-chrome",
                "/usr/bin/google-chrome-stable",
                "/usr/bin/chromium",
                "/usr/bin/chromium-browser",
                "/snap/bin/chromium",
            ];

        return candidates.FirstOrDefault(Usable);
    }

    /// <summary>
    /// What the browser shows, cut to something a failure message can carry: the URL and the visible
    /// text are what separate a redirect from a validation error from a stack trace.
    /// </summary>
    private static async Task<string> StoryAsync(IPage page)
    {
        var text = await page.InnerTextAsync("body");
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        return text.Length <= 1200 ? text : text[..1200] + "...";
    }

    /// <summary>True when the file exists and answers <c>--version</c> with a version.</summary>
    private static bool Usable(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(path, "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });

            if (process is null)
            {
                return false;
            }

            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();

            return process.WaitForExit(15_000) && process.ExitCode == 0 && output.Any(char.IsDigit);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>A browser, a context on the test's host, and the errors its page raised.</summary>
    private sealed class BrowserSession(
        IPlaywright playwright,
        IBrowser browser,
        IBrowserContext context,
        IPage page,
        List<string> errors) : IAsyncDisposable
    {
        public IPage Page => page;

        public IReadOnlyList<string> Errors => errors;

        public static async Task<BrowserSession> OpenAsync(string executablePath, string baseUrl)
        {
            var errors = new List<string>();
            var playwright = await Playwright.CreateAsync();

            // The executable is the machine's own browser: no browser download, so nothing in the
            // repository grows by a hundred megabytes and the version is the one the user has.
            var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                ExecutablePath = executablePath,
                Headless = true,
                Args = ["--no-sandbox", "--disable-dev-shm-usage"],
            });

            var context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                BaseURL = baseUrl,
            });

            var page = await context.NewPageAsync();
            page.PageError += (_, error) => errors.Add(error);

            return new BrowserSession(playwright, browser, context, page, errors);
        }

        public async ValueTask DisposeAsync()
        {
            await context.CloseAsync();
            await browser.CloseAsync();
            playwright.Dispose();
        }
    }

    /// <summary>
    /// The real Web host, started from the built assembly on a loopback port for the length of one
    /// test. A child process rather than <c>WebApplicationFactory</c> because the factory's server is
    /// in memory: a browser can only reach a socket.
    /// </summary>
    private sealed class WebHost(
        string connectionString,
        IReadOnlyDictionary<string, string>? environment = null) : IAsyncDisposable
    {
        private readonly List<string> _log = [];
        private Process? _process;

        public string BaseUrl { get; private set; } = string.Empty;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            var repository = RepositoryPaths.Root();

#if DEBUG
            const string configuration = "Debug";
#else
            const string configuration = "Release";
#endif

            var assembly = Path.Combine(
                repository, "src", "AIEnabledRma.Web", "bin", configuration, "net10.0", "AIEnabledRma.Web.dll");

            if (!File.Exists(assembly))
            {
                Assert.Skip($"the Web host is not built at {assembly}, so there is nothing for a browser to open");
            }

            var port = FreePort();
            BaseUrl = $"http://127.0.0.1:{port}";

            var start = new ProcessStartInfo("dotnet", $"\"{assembly}\"")
            {
                WorkingDirectory = Path.GetDirectoryName(assembly)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };

            // Development is what a workstation runs: the bundled example model, the fake payment
            // gateway, and the corpus beside the assembly are all its defaults.
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["ASPNETCORE_URLS"] = BaseUrl;
            start.Environment["ConnectionStrings__Rma"] = connectionString;
            start.Environment["Rag__KnowledgeBasePath"] = Path.Combine(repository, "knowledge-base");
            start.Environment["Rag__KnowledgeBase__RequireReview"] = "true";
            start.Environment["Logging__LogLevel__Default"] = "Warning";

            if (environment is not null)
            {
                foreach (var (key, value) in environment)
                {
                    start.Environment[key] = value;
                }
            }

            _process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start");

            _process.OutputDataReceived += (_, line) => Capture(line.Data);
            _process.ErrorDataReceived += (_, line) => Capture(line.Data);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();

            // Under CPU contention the host took longer than 90 seconds to answer /health/ready
            // (2027-01-01 full gate), so the default wait is 180 s and RMA_BROWSER_START_TIMEOUT_SECONDS
            // overrides it on a slower host.
            var startSeconds = int.TryParse(
                Environment.GetEnvironmentVariable("RMA_BROWSER_START_TIMEOUT_SECONDS"),
                out var configured) && configured > 0
                ? configured
                : 180;

            using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var deadline = DateTime.UtcNow.AddSeconds(startSeconds);

            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (_process.HasExited)
                {
                    Assert.Fail($"the Web host exited with {_process.ExitCode} before it answered:{Environment.NewLine}{Tail()}");
                }

                try
                {
                    if ((await probe.GetAsync($"{BaseUrl}/health/ready", cancellationToken)).StatusCode == HttpStatusCode.OK)
                    {
                        return;
                    }
                }
                catch (HttpRequestException)
                {
                    // Not listening yet.
                }
                catch (TaskCanceledException)
                {
                    // Still starting: the readiness probe has its own two-second limit.
                }

                await Task.Delay(250, cancellationToken);
            }

            Assert.Fail($"the Web host did not answer /health/ready within {startSeconds} seconds:{Environment.NewLine}{Tail()}");
        }

        private void Capture(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (_log)
            {
                _log.Add(line);

                // A host that never becomes ready must not be able to grow this in a loop.
                if (_log.Count > 200)
                {
                    _log.RemoveAt(0);
                }
            }
        }

        private string Tail()
        {
            lock (_log)
            {
                return string.Join(Environment.NewLine, _log.TakeLast(25));
            }
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();

            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        public ValueTask DisposeAsync()
        {
            if (_process is { HasExited: false })
            {
                try
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(10_000);
                }
                catch (InvalidOperationException)
                {
                    // Already gone between the check and the kill.
                }
            }

            _process?.Dispose();

            return ValueTask.CompletedTask;
        }
    }
}
