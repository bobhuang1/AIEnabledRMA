using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace AIEnabledRma.Tests;

/// <summary>P10: the operator dev sign-in can never reach a non-development host.</summary>
public sealed class WebStartupTests
{
    /// <summary>
    /// Testing is refused as well as Production (plan S5): a staging host started under that name
    /// with the flag on would hand anyone an operator session, and the relaxed cookie with it.
    /// </summary>
    [Theory]
    [InlineData("Production")]
    [InlineData("Testing")]
    [InlineData("Staging")]
    public void Operator_dev_sign_in_is_refused_outside_development(string environment)
    {
        using var factory = new EnvironmentFactory(
            environment,
            ("OperatorAuth:DevSignIn", "true"),
            ("Payments:Fake:AllowInProduction", "true"),
            ("AllowedHosts", "localhost"));

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("DevSignIn", Flatten(ex), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operator_dev_sign_in_still_works_in_development()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new EnvironmentFactory("Development", ("OperatorAuth:DevSignIn", "true"));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, AllowAutoRedirect = false });

        var page = await client.GetStringAsync("/Operator/SignIn", ct);
        var token = System.Text.RegularExpressions.Regex.Match(
            page, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        var posted = await client.PostAsync(
            "/Operator/DevSignIn",
            new FormUrlEncodedContent([new("__RequestVerificationToken", token)]),
            ct);

        Assert.Equal(System.Net.HttpStatusCode.Redirect, posted.StatusCode);
        Assert.Contains(posted.Headers.GetValues("Set-Cookie"), c => c.StartsWith("rma-operator=", StringComparison.Ordinal));
    }

    /// <summary>Plan S8: in Production the Host header must be filtered to named hosts.</summary>
    [Theory]
    [InlineData("*")]
    [InlineData("")]
    [InlineData("returns.example.com;*")]
    public void Production_refuses_allowed_hosts_that_filter_nothing(string allowedHosts)
    {
        using var factory = new EnvironmentFactory(
            "Production",
            ("Payments:Fake:AllowInProduction", "true"),
            ("AllowedHosts", allowedHosts));

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("AllowedHosts", Flatten(ex), StringComparison.Ordinal);
    }

    [Fact]
    public void A_named_host_list_passes_the_allowed_hosts_rule()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AllowedHosts"] = "returns.example.com;localhost" })
            .Build();

        var problems = AIEnabledRma.Domain.Configuration.ProductionConfiguration.Problems(
            configuration, requireDatabase: false, checkAiProvider: false, checkAllowedHosts: true);

        Assert.DoesNotContain(problems, p => p.Contains("AllowedHosts", StringComparison.Ordinal));
    }

    private static string Flatten(Exception ex) =>
        ex.InnerException is null ? ex.Message : ex.Message + " | " + Flatten(ex.InnerException);

    private sealed class EnvironmentFactory(string environment, params (string Key, string Value)[] settings) : WebApplicationFactory<global::WebAppAnchor>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("ConnectionStrings:Rma", "Host=localhost;Database=unused;Username=x;Password=placeholder");
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        }
    }
}
