using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SW.HttpExtensions;

namespace SW.Bus.UnitTests
{
    /// <summary>
    /// What a message's user token is good for: by default whatever the service's own tokens are, and
    /// with an audience of the bus's own, messages only. Needs no broker.
    /// </summary>
    [TestClass]
    public class UserTokenScopeTests
    {
        private const string Key = "current-key-0123456789-0123456789-0123456789";

        /// <summary>What the service's HTTP API checks a bearer token with: the Token section as it is.</summary>
        private static JwtTokenParameters Api => new() { Key = Key, Issuer = "issuer", Audience = "api" };

        private static BusOptions Options(Action<BusOptions> configure = null)
        {
            var options = new BusOptions("test") { Token = Api };
            configure?.Invoke(options);
            return options;
        }

        private static ClaimsIdentity Sam() => new(new[] { new Claim("name", "sam") }, "test");

        private static JwtSecurityToken Parsed(string jwt) => new JwtSecurityTokenHandler().ReadJwtToken(jwt);

        [TestMethod]
        public void Unless_set_a_message_token_is_written_and_read_as_it_always_was()
        {
            var options = Options();
            var jwt = UserTokens.Write(options, Sam());

            Assert.AreEqual("api", Parsed(jwt).Audiences.Single());
            Assert.AreEqual("sam", UserTokens.Read(options, jwt).FindFirst("name")?.Value);
            Assert.IsTrue(Parsed(jwt).ValidTo > DateTime.UtcNow.AddDays(6), "the helper's own lifetime");
        }

        [TestMethod]
        public void With_an_audience_of_the_bus_own_a_message_token_is_not_one_the_api_accepts()
        {
            var options = Options(o => o.UserTokenAudience = "bus");
            var jwt = UserTokens.Write(options, Sam());

            Assert.AreEqual("bus", Parsed(jwt).Audiences.Single());
            Assert.AreEqual("sam", UserTokens.Read(options, jwt).FindFirst("name")?.Value);
            Assert.ThrowsException<SecurityTokenInvalidAudienceException>(() => Api.ReadJwt(jwt));
        }

        [TestMethod]
        public void A_service_reads_only_the_audience_it_writes_and_those_it_lists()
        {
            var old = UserTokens.Write(Options(), Sam());
            var scoped = UserTokens.Write(Options(o => o.UserTokenAudience = "bus"), Sam());

            // Not yet told about the new audience, and no longer told about the old.
            Assert.ThrowsException<SecurityTokenInvalidAudienceException>(() => UserTokens.Read(Options(), scoped));
            Assert.ThrowsException<SecurityTokenInvalidAudienceException>(() =>
                UserTokens.Read(Options(o => o.UserTokenAudience = "bus"), old));

            // Step one of the change: still writing the old, reading both.
            var accepting = Options(o => o.AdditionalUserTokenAudiences.Add("bus"));
            Assert.AreEqual("api", Parsed(UserTokens.Write(accepting, Sam())).Audiences.Single());
            Assert.AreEqual("sam", UserTokens.Read(accepting, old).FindFirst("name")?.Value);
            Assert.AreEqual("sam", UserTokens.Read(accepting, scoped).FindFirst("name")?.Value);

            // Step two: writing the new, still reading what is left of the old.
            var changed = Options(o => { o.UserTokenAudience = "bus"; o.AdditionalUserTokenAudiences.Add("api"); });
            Assert.AreEqual("sam", UserTokens.Read(changed, old).FindFirst("name")?.Value);
            Assert.AreEqual("sam", UserTokens.Read(changed, scoped).FindFirst("name")?.Value);
        }

        [TestMethod]
        public void Additional_audiences_and_additional_keys_work_together_and_nothing_else_is_let_through()
        {
            const string previous = "previous-key-0123456789-0123456789-0123456789";
            var options = Options(o => { o.AdditionalUserTokenAudiences.Add("bus"); o.AdditionalUserTokenKeys.Add(previous); });

            var otherKeyOtherAudience = new JwtTokenParameters { Key = previous, Issuer = "issuer", Audience = "bus" }.WriteJwt(Sam());
            Assert.AreEqual("sam", UserTokens.Read(options, otherKeyOtherAudience).FindFirst("name")?.Value);

            var unknownAudience = new JwtTokenParameters { Key = Key, Issuer = "issuer", Audience = "elsewhere" }.WriteJwt(Sam());
            Assert.ThrowsException<SecurityTokenInvalidAudienceException>(() => UserTokens.Read(options, unknownAudience));

            var otherIssuer = new JwtTokenParameters { Key = Key, Issuer = "other", Audience = "bus" }.WriteJwt(Sam());
            Assert.ThrowsException<SecurityTokenInvalidIssuerException>(() => UserTokens.Read(options, otherIssuer));
        }

        [TestMethod]
        public void A_lifetime_shortens_how_long_a_message_token_is_good_for()
        {
            var jwt = UserTokens.Write(Options(o => o.UserTokenLifetime = TimeSpan.FromHours(1)), Sam());

            var validTo = Parsed(jwt).ValidTo;
            Assert.IsTrue(validTo > DateTime.UtcNow.AddMinutes(55) && validTo < DateTime.UtcNow.AddMinutes(65), validTo.ToString("O"));
        }

        [TestMethod]
        public void The_scope_comes_from_configuration_and_the_callback_overrides_it()
        {
            var options = AddBus(new()
            {
                ["Bus:UserTokenAudience"] = "bus",
                ["Bus:AdditionalUserTokenAudiences:0"] = "api",
                ["Bus:AdditionalUserTokenAudiences:1"] = "older",
                ["Bus:UserTokenLifetime"] = "02:00:00",
                ["Bus:PublishUserToken"] = "false"
            });

            Assert.AreEqual("bus", options.UserTokenAudience);
            CollectionAssert.AreEqual(new[] { "api", "older" }, options.AdditionalUserTokenAudiences.ToList());
            Assert.AreEqual(TimeSpan.FromHours(2), options.UserTokenLifetime);
            Assert.IsFalse(options.PublishUserToken);

            var overridden = AddBus(new() { ["Bus:UserTokenAudience"] = "bus" }, o => o.UserTokenAudience = "other");
            Assert.AreEqual("other", overridden.UserTokenAudience);
        }

        [TestMethod]
        public void By_default_nothing_is_scoped_and_the_user_is_published()
        {
            var options = AddBus(new() { ["Bus:UserTokenAudience"] = "", ["Bus:UserTokenLifetime"] = "" });

            Assert.IsNull(options.UserTokenAudience);
            Assert.AreEqual(0, options.AdditionalUserTokenAudiences.Count);
            Assert.IsNull(options.UserTokenLifetime);
            Assert.IsTrue(options.PublishUserToken);
        }

        [TestMethod]
        public void A_scope_that_could_never_work_fails_at_startup()
        {
            Assert.ThrowsException<BusException>(() => AddBus(new() { ["Bus:UserTokenLifetime"] = "soon" }));
            Assert.ThrowsException<BusException>(() => AddBus(new() { ["Bus:UserTokenLifetime"] = "00:00:00" }));
            Assert.ThrowsException<BusException>(() => AddBus(new() { ["Bus:PublishUserToken"] = "maybe" }));
            Assert.ThrowsException<BusException>(() => AddBus(new(), o => o.AdditionalUserTokenAudiences.Add(" ")));
            Assert.ThrowsException<BusException>(() => AddBus(new() { ["Token:Key"] = null, ["Bus:UserTokenAudience"] = "bus" }));
        }

        private static BusOptions AddBus(Dictionary<string, string> settings, Action<BusOptions> configure = null)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["ConnectionStrings:RabbitMQ"] = "amqp://guest:guest@localhost:5672",
                    ["Token:Key"] = Key,
                    ["Token:Issuer"] = "issuer",
                    ["Token:Audience"] = "api"
                })
                .AddInMemoryCollection(settings)
                .Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton<IHostEnvironment>(new TestEnvironment());
            services.AddBus(configure);
            return (BusOptions)services.Single(s => s.ServiceType == typeof(BusOptions)).ImplementationInstance;
        }

        private class TestEnvironment : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = "test";
            public string ApplicationName { get; set; } = "test";
            public string ContentRootPath { get; set; } = "";
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }
    }
}
