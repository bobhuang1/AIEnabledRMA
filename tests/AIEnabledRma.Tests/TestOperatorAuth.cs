using System.Security.Claims;
using System.Text.Encodings.Web;
using AIEnabledRma.Web.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// Signs a test client in as an operator without the one-click dev sign-in, which only a
/// Development host allows (plan S5).
/// </summary>
/// <remarks>
/// The scheme is added to the operator policy, next to the real cookie scheme, so every other part
/// of the policy — the role assertion above all — is still the one the host built. A request without
/// <see cref="Header"/> gets no result from it, and its challenge and forbid do nothing, so an
/// anonymous request still meets the cookie scheme's redirect to the sign-in page.
/// </remarks>
internal static class TestOperatorAuth
{
    public const string Scheme = "test-operator";

    /// <summary>The header whose value becomes the operator's name.</summary>
    public const string Header = "X-Test-Operator";

    public static void Register(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, Handler>(Scheme, _ => { });
            services.PostConfigure<AuthorizationOptions>(options =>
            {
                var existing = options.GetPolicy(OperatorAuthOptions.Policy)
                    ?? throw new InvalidOperationException("The host registered no operator policy.");
                options.AddPolicy(
                    OperatorAuthOptions.Policy,
                    new AuthorizationPolicyBuilder(existing).AddAuthenticationSchemes(Scheme).Build());
            });
        });

    private sealed class Handler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IOptions<OperatorAuthOptions> operatorOptions)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(Header, out var name) || string.IsNullOrWhiteSpace(name))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(
                [
                    new Claim("sub", name.ToString()),
                    new Claim("preferred_username", name.ToString()),
                    new Claim("roles", operatorOptions.Value.RequiredRole),
                ],
                TestOperatorAuth.Scheme,
                "preferred_username",
                "roles");

            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), TestOperatorAuth.Scheme)));
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties) => Task.CompletedTask;

        protected override Task HandleForbiddenAsync(AuthenticationProperties properties) => Task.CompletedTask;
    }
}
