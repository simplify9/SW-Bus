using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SW.Bus.RabbitMqViewer;

namespace SW.Bus.UnitTests;

/// <summary>
/// The viewer's three ways in, on a host of its own: a policy that is actually asked, a login that
/// needs credentials to exist, and no way to end up open without saying so.
/// </summary>
[TestClass]
public class ViewerAuthTests
{
    /// <summary>Signs in whoever sends X-Test-User, and nobody else.</summary>
    class HeaderAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-User", out var user)) return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, user.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    static async Task<IHost> Host(string environment, Action<ViewerOptions> configure, Dictionary<string, string> settings = null)
    {
        var host = new HostBuilder()
            .UseEnvironment(environment)
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(settings ?? []))
            .ConfigureWebHost(web => web.UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("Test", null);
                    services.AddAuthorization(o => o.AddPolicy("OpsOnly", p => p.RequireAuthenticatedUser()));
                    services.AddBusViewer(configure);
                    // The viewer's pages live in its own assembly; a real host finds them through its references.
                    var assembly = typeof(BusViewerExtensions).Assembly;
                    services.AddRazorPages().ConfigureApplicationPartManager(parts =>
                    {
                        foreach (var part in ApplicationPartFactory.GetApplicationPartFactory(assembly).GetApplicationParts(assembly))
                            if (parts.ApplicationParts.All(p => p.Name != part.Name || p.GetType() != part.GetType()))
                                parts.ApplicationParts.Add(part);
                    });
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapRazorPages());
                }))
            .Build();
        await host.StartAsync();
        return host;
    }

    static List<RouteEndpoint> ViewerPages(IHost host) =>
        host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => (e.RoutePattern.RawText ?? "").TrimStart('/').StartsWith("bus-viewer", StringComparison.OrdinalIgnoreCase))
            .ToList();

    static bool IsSignInPage(RouteEndpoint e) =>
        (e.RoutePattern.RawText ?? "").Contains("login", StringComparison.OrdinalIgnoreCase) ||
        (e.RoutePattern.RawText ?? "").Contains("logout", StringComparison.OrdinalIgnoreCase);

    [TestMethod]
    public async Task In_policy_mode_every_page_asks_the_policy_and_an_anonymous_request_is_refused()
    {
        using var host = await Host("Production", o => o.RequirePolicy("OpsOnly"));
        var pages = ViewerPages(host);
        Assert.IsTrue(pages.Count >= 12, $"found {pages.Count} viewer pages");

        // No page but the sign-in ones says it is open to everyone: that would win over the policy.
        foreach (var page in pages.Where(p => !IsSignInPage(p)))
        {
            Assert.IsNull(page.Metadata.GetMetadata<IAllowAnonymous>(), $"{page.RoutePattern.RawText} allows anonymous");
            Assert.IsTrue(page.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.Policy == "OpsOnly"), $"{page.RoutePattern.RawText} doesn't ask the policy");
        }

        // And asked over HTTP, with nobody signed in, each is refused before it reads anything.
        var client = host.GetTestClient();
        foreach (var page in pages.Where(p => !IsSignInPage(p) && !(p.RoutePattern.RawText ?? "").Contains('{')))
        {
            var response = await client.GetAsync("/" + page.RoutePattern.RawText!.TrimStart('/'));
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, page.RoutePattern.RawText);
        }
    }

    [TestMethod]
    public void A_policy_needs_a_name()
    {
        Assert.ThrowsException<ArgumentException>(() => new ViewerOptions().RequirePolicy(" "));
        Assert.ThrowsException<ArgumentException>(() => new ViewerOptions().RequirePolicy(null));
    }

    [TestMethod]
    public async Task The_login_refuses_everyone_until_both_credentials_are_set()
    {
        // As a browser does it: open the page for its anti-forgery token and cookie, then post the form.
        static async Task<HttpResponseMessage> SignIn(IHost host, string user, string password)
        {
            var client = host.GetTestClient();
            var page = await client.GetAsync("/bus-viewer/login");
            var html = await page.Content.ReadAsStringAsync();
            var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
            Assert.AreNotEqual("", token, "the login form carries no anti-forgery token");
            var request = new HttpRequestMessage(HttpMethod.Post, "/bus-viewer/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["Username"] = user, ["Password"] = password, ["__RequestVerificationToken"] = token }),
            };
            foreach (var cookie in page.Headers.GetValues("Set-Cookie"))
                request.Headers.Add("Cookie", cookie.Split(';')[0]);
            return await client.SendAsync(request);
        }
        static bool StartsSession(HttpResponseMessage response) =>
            response.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith(".BusViewerAuth=", StringComparison.Ordinal) && !c.StartsWith(".BusViewerAuth=;", StringComparison.Ordinal));

        // Neither set: an empty form used to match them.
        using (var unset = await Host("Production", o => o.UseBasicAuth()))
        {
            var response = await SignIn(unset, "", "");
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.IsFalse(StartsSession(response));
        }

        // Only the user set: still nobody.
        using (var half = await Host("Production", o => o.UseBasicAuth(), new() { ["BusViewer:Username"] = "ops" }))
        {
            var response = await SignIn(half, "ops", "");
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.IsFalse(StartsSession(response));
        }

        // Both set: the right pair gets a session, a wrong one doesn't.
        using var set = await Host("Production", o => o.UseBasicAuth(), new() { ["BusViewer:Username"] = "ops", ["BusViewer:Password"] = "a-test-password" });
        Assert.IsFalse(StartsSession(await SignIn(set, "ops", "no")));
        var right = await SignIn(set, "ops", "a-test-password");
        Assert.AreEqual(HttpStatusCode.Redirect, right.StatusCode);
        Assert.IsTrue(StartsSession(right));
    }

    [TestMethod]
    public async Task A_viewer_with_no_mode_starts_only_in_development_and_an_open_one_is_asked_for()
    {
        (await Host("Development", _ => { })).Dispose();

        foreach (var environment in new[] { "Staging", "Production" })
        {
            var ex = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => Host(environment, _ => { }));
            StringAssert.Contains(ex.Message, "no authentication");
        }

        // Asked for, it runs outside Production; Production wants the second switch too.
        (await Host("Staging", o => o.AllowAnonymous())).Dispose();
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => Host("Production", o => o.AllowAnonymous()));
        (await Host("Production", o => { o.AllowAnonymous(); o.AllowAnonymousInProduction = true; })).Dispose();
    }
}
