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
/// The Elements card form is not in the tree (decision D5: the Stripe account, and a CSP change for
/// <c>js.stripe.com</c>), so there is no card form to drive yet. The problem step is the customer page
/// that does talk to the assistant, and it is the one this test proves.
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
    /// The host and a browser, or a skip. The browser is checked first, so a machine without one does
    /// not start a database connection and a host it cannot use.
    /// </summary>
    private async Task<BrowserSession> OpenAsync(CancellationToken cancellationToken)
    {
        var browserPath = InstalledBrowser();

        if (browserPath is null)
        {
            Assert.Skip(
                "No Chromium-based browser is installed on this machine, or RMA_BROWSER_PATH does not point at one. "
                + "The browser test needs one; the smoke script covers the same host without JavaScript.");
        }

        _host = new WebHost(_database.ConnectionString);
        await _host.StartAsync(cancellationToken);

        return await BrowserSession.OpenAsync(browserPath, _host.BaseUrl);
    }

    /// <summary>
    /// The start page and the chooser, filled and submitted by the browser, so the antiforgery token
    /// and the form's own POST are exercised rather than replayed with an HTTP client.
    /// </summary>
    private static async Task BeginAsync(IPage page, string serial)
    {
        await page.GotoAsync("/RmaWizard/Start");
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
    private sealed class WebHost(string connectionString) : IAsyncDisposable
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

            _process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start");

            _process.OutputDataReceived += (_, line) => Capture(line.Data);
            _process.ErrorDataReceived += (_, line) => Capture(line.Data);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();

            using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var deadline = DateTime.UtcNow.AddSeconds(90);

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

            Assert.Fail($"the Web host did not answer /health/ready within 90 seconds:{Environment.NewLine}{Tail()}");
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
