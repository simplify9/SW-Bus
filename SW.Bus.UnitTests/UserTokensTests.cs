using System;
using System.Collections.Generic;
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
    /// <summary>Reading a message's user token with additional keys, and their configuration. Needs no broker.</summary>
    [TestClass]
    public class UserTokensTests
    {
        private const string Current = "current-key-0123456789-0123456789-0123456789";
        private const string Previous = "previous-key-0123456789-0123456789-0123456789";
        private const string Older = "older-key-0123456789-0123456789-0123456789";
        private const string Unknown = "unknown-key-0123456789-0123456789-0123456789";

        [TestMethod]
        public void A_token_signed_with_any_accepted_key_gives_its_user()
        {
            var options = Options(Previous, Older);

            foreach (var key in new[] { Current, Previous, Older })
                Assert.AreEqual("sam", UserTokens.Read(options, Token(key)).FindFirst("name")?.Value);
        }

        [TestMethod]
        public void A_token_signed_with_an_unknown_key_is_refused_with_and_without_additional_keys()
        {
            Assert.ThrowsException<SecurityTokenSignatureKeyNotFoundException>(() => UserTokens.Read(Options(), Token(Unknown)));
            Assert.ThrowsException<SecurityTokenSignatureKeyNotFoundException>(() => UserTokens.Read(Options(), Token(Previous)));
            Assert.ThrowsException<SecurityTokenSignatureKeyNotFoundException>(() => UserTokens.Read(Options(Previous, Older), Token(Unknown)));
        }

        [TestMethod]
        public void Issuer_audience_and_lifetime_are_checked_whichever_key_matches()
        {
            var options = Options(Previous);

            foreach (var key in new[] { Current, Previous })
            {
                Assert.ThrowsException<SecurityTokenInvalidIssuerException>(() => UserTokens.Read(options, Token(key, issuer: "other")));
                Assert.ThrowsException<SecurityTokenInvalidAudienceException>(() => UserTokens.Read(options, Token(key, audience: "other")));
                Assert.ThrowsException<SecurityTokenExpiredException>(() => UserTokens.Read(options, ExpiredToken(key)));
            }
        }

        [TestMethod]
        public void No_additional_keys_by_default()
        {
            Assert.AreEqual(0, AddBus(new()).AdditionalUserTokenKeys.Count);
            Assert.AreEqual(0, AddBus(new() { ["Bus:AdditionalUserTokenKeys"] = "" }).AdditionalUserTokenKeys.Count,
                "an empty variable is no key");
        }

        [TestMethod]
        public void Keys_come_from_a_configuration_list_or_a_single_value()
        {
            CollectionAssert.AreEqual(new[] { Previous, Older }, AddBus(new()
            {
                ["Bus:AdditionalUserTokenKeys:0"] = Previous,
                ["Bus:AdditionalUserTokenKeys:1"] = Older
            }).AdditionalUserTokenKeys.ToArray());

            CollectionAssert.AreEqual(new[] { Previous }, AddBus(new() { ["Bus:AdditionalUserTokenKeys"] = Previous })
                .AdditionalUserTokenKeys.ToArray());
        }

        [TestMethod]
        public void Keys_come_from_environment_variables()
        {
            const string variable = "Bus__AdditionalUserTokenKeys__0";
            Environment.SetEnvironmentVariable(variable, Previous);
            try
            {
                CollectionAssert.AreEqual(new[] { Previous }, AddBus(new()).AdditionalUserTokenKeys.ToArray());
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, null);
            }
        }

        [TestMethod]
        public void The_callback_adds_to_the_configured_keys_and_can_clear_them()
        {
            var configured = new Dictionary<string, string> { ["Bus:AdditionalUserTokenKeys:0"] = Previous };

            CollectionAssert.AreEqual(new[] { Previous, Older },
                AddBus(configured, o => o.AdditionalUserTokenKeys.Add(Older)).AdditionalUserTokenKeys.ToArray());
            Assert.AreEqual(0, AddBus(configured, o => o.AdditionalUserTokenKeys.Clear()).AdditionalUserTokenKeys.Count);
        }

        [TestMethod]
        public void A_blank_or_too_short_key_fails_at_startup_without_showing_it()
        {
            var blank = Assert.ThrowsException<BusException>(() => AddBus(new()
            {
                ["Bus:AdditionalUserTokenKeys:0"] = Previous,
                ["Bus:AdditionalUserTokenKeys:1"] = " "
            }));
            StringAssert.Contains(blank.Message, "'Bus:AdditionalUserTokenKeys' entry 1 is blank");

            var tooShort = Assert.ThrowsException<BusException>(() => AddBus(new() { ["Bus:AdditionalUserTokenKeys:0"] = "short-key" }));
            StringAssert.Contains(tooShort.Message, "'Bus:AdditionalUserTokenKeys' entry 0");
            Assert.IsFalse(tooShort.ToString().Contains("short-key"), "the key must not be in the exception");
        }

        [TestMethod]
        public void Additional_keys_without_the_bus_own_token_parameters_fail_at_startup()
        {
            var exception = Assert.ThrowsException<BusException>(() => AddBus(new()
            {
                ["Token:Key"] = null,
                ["Bus:AdditionalUserTokenKeys:0"] = Previous
            }));
            StringAssert.Contains(exception.Message, "Key, Issuer and Audience");
            Assert.IsFalse(exception.ToString().Contains(Previous), "the key must not be in the exception");
        }

        private static BusOptions Options(params string[] additionalKeys)
        {
            var options = new BusOptions("test") { Token = Parameters(Current) };
            foreach (var key in additionalKeys) options.AdditionalUserTokenKeys.Add(key);
            return options;
        }

        private static JwtTokenParameters Parameters(string key, string issuer = "issuer", string audience = "audience") =>
            new() { Key = key, Issuer = issuer, Audience = audience };

        private static ClaimsIdentity Sam() => new(new[] { new Claim("name", "sam") }, "test");

        private static string Token(string key, string issuer = "issuer", string audience = "audience") =>
            Parameters(key, issuer, audience).WriteJwt(Sam());

        // Expired by more than the five minutes of clock skew the validation allows.
        private static string ExpiredToken(string key)
        {
            var now = DateTime.UtcNow;
            var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
            return handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
            {
                Subject = Sam(),
                Issuer = "issuer",
                Audience = "audience",
                NotBefore = now.AddHours(-2),
                IssuedAt = now.AddHours(-2),
                Expires = now.AddHours(-1),
                SigningCredentials = new SigningCredentials(
                    new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256Signature)
            }));
        }

        /// <summary>The options AddBus registers for a host with this configuration. The bus connects only when a host starts.</summary>
        private static BusOptions AddBus(Dictionary<string, string> settings, Action<BusOptions> configure = null)
        {
            var configuration = new ConfigurationBuilder()
                .AddEnvironmentVariables()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["ConnectionStrings:RabbitMQ"] = "amqp://guest:guest@localhost:5672",
                    ["Token:Key"] = Current,
                    ["Token:Issuer"] = "issuer",
                    ["Token:Audience"] = "audience"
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
