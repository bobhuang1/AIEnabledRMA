namespace AIEnabledRma.Tests;

/// <summary>
/// Decision D5's card form: the payment page renders Stripe Elements when a publishable key is
/// configured, and the form posts the PaymentMethod id through the field the workflow already
/// reads. `BrowserChatTests` drives the form with local `js.stripe.com` and PaymentIntents stubs;
/// only the live Stripe test-mode run needs the owner's account and keys. These facts pin the wiring.
/// </summary>
public sealed class StripeElementsCardFormTests
{
    [Fact]
    public void The_payment_page_renders_elements_only_when_a_publishable_key_is_set()
    {
        var page = RepositoryText("src", "AIEnabledRma.Web", "Views", "RmaWizard", "Payment.cshtml");

        Assert.Contains("data-publishable-key=\"@publishableKey\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"card-element\"", page, StringComparison.Ordinal);
        Assert.Contains("https://js.stripe.com/v3/", page, StringComparison.Ordinal);
        Assert.Contains("~/js/payment-elements.js", page, StringComparison.Ordinal);
        Assert.Contains("input asp-for=\"PaymentMethodToken\" type=\"hidden\"", page, StringComparison.Ordinal);

        var controller = RepositoryText("src", "AIEnabledRma.Web", "Controllers", "RmaWizardController.cs");
        Assert.Contains("StripePublishableKey", controller, StringComparison.Ordinal);
        Assert.Contains(
            "PaymentGatewayServiceCollectionExtensions.UsesStripe(configuration)",
            controller,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Elements_creates_a_payment_method_and_posts_it_in_the_existing_field()
    {
        var script = RepositoryText("src", "AIEnabledRma.Web", "wwwroot", "js", "payment-elements.js");

        Assert.Contains("createPaymentMethod", script, StringComparison.Ordinal);
        Assert.Contains("PaymentMethodToken", script, StringComparison.Ordinal);
        Assert.Contains("form.submit()", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_content_security_policy_allows_the_origins_elements_needs()
    {
        var program = RepositoryText("src", "AIEnabledRma.Web", "Program.cs");

        Assert.Contains("script-src 'self' https://js.stripe.com", program, StringComparison.Ordinal);
        Assert.Contains("connect-src 'self' https://api.stripe.com", program, StringComparison.Ordinal);
        Assert.Contains("frame-src https://js.stripe.com https://hooks.stripe.com", program, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", program, StringComparison.Ordinal);
    }

    [Fact]
    public void The_publishable_key_is_a_setting_named_by_the_pack_and_the_example()
    {
        Assert.Contains("PublishableKey", RepositoryText("src", "AIEnabledRma.Ai", "StripePaymentGateway.cs"), StringComparison.Ordinal);
        Assert.Contains("Payments__Stripe__PublishableKey", RepositoryText("docker-compose.prod.yml"), StringComparison.Ordinal);
        Assert.Contains("STRIPE_PUBLISHABLE_KEY", RepositoryText("deploy", "prod.env.example"), StringComparison.Ordinal);
    }

    private static string RepositoryText(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName
            ?? throw new DirectoryNotFoundException($"AIEnabledRma.slnx was not found above {AppContext.BaseDirectory}.");

        return File.ReadAllText(Path.Combine([root, .. parts]));
    }
}
