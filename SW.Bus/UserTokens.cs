using System;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using SW.HttpExtensions;

namespace SW.Bus;

/// <summary>
/// Reads the user token a message carries, with the bus's own key or one of
/// <see cref="BusOptions.AdditionalUserTokenKeys"/>. No message or exception here may contain a key.
/// </summary>
internal static class UserTokens
{
    internal const string AdditionalKeysSection = "Bus:AdditionalUserTokenKeys";

    /// <summary>
    /// The user of a token signed with the current key or an additional one. Throws what the validation
    /// throws; when no key matches the signature, what it threw for the current key.
    /// </summary>
    public static ClaimsPrincipal Read(BusOptions options, string jwt)
    {
        try
        {
            return Read(options, WithAudience(options.Token, WrittenAudience(options)), jwt);
        }
        // Only an audience that does not match is worth another audience: a signature no key matches, an
        // expired token or one that is not a token stands whatever audience is expected. When none
        // matches, what was thrown for the service's own audience is what is reported.
        catch (SecurityTokenInvalidAudienceException) when (options.AdditionalUserTokenAudiences.Count > 0)
        {
            foreach (var audience in options.AdditionalUserTokenAudiences)
            {
                try
                {
                    return Read(options, WithAudience(options.Token, audience), jwt);
                }
                catch (SecurityTokenInvalidAudienceException)
                {
                }
            }

            throw;
        }
    }

    /// <summary>The token a published message carries for <paramref name="user"/>.</summary>
    public static string Write(BusOptions options, ClaimsIdentity user)
    {
        var parameters = WithAudience(options.Token, WrittenAudience(options));
        return options.UserTokenLifetime is { } lifetime
            ? parameters.WriteJwt(user, lifetime)
            : parameters.WriteJwt(user);
    }

    /// <summary>The audience this service writes and expects: the bus's own when one is set, the token's otherwise.</summary>
    public static string WrittenAudience(BusOptions options) =>
        string.IsNullOrWhiteSpace(options.UserTokenAudience) ? options.Token.Audience : options.UserTokenAudience;

    private static ClaimsPrincipal Read(BusOptions options, JwtTokenParameters parameters, string jwt)
    {
        try
        {
            return parameters.ReadJwt(jwt);
        }
        // Only a signature that does not match is worth another key. The signature is checked first, so
        // any other failure (expired, wrong issuer or audience, not a token) stands whatever the key.
        catch (SecurityTokenInvalidSignatureException) when (options.AdditionalUserTokenKeys.Count > 0)
        {
            foreach (var key in options.AdditionalUserTokenKeys)
            {
                try
                {
                    return WithKey(parameters, key).ReadJwt(jwt);
                }
                catch (SecurityTokenInvalidSignatureException)
                {
                }
            }

            throw;
        }
    }

    internal const string AudienceSetting = "Bus:UserTokenAudience";
    internal const string AdditionalAudiencesSection = "Bus:AdditionalUserTokenAudiences";
    internal const string LifetimeSetting = "Bus:UserTokenLifetime";
    internal const string PublishSetting = "Bus:PublishUserToken";

    /// <summary>Reads the audience, additional audiences, lifetime and publish switch from configuration.</summary>
    public static void AddConfiguredScope(BusOptions options, IConfiguration configuration)
    {
        var audience = configuration[AudienceSetting];
        if (!string.IsNullOrWhiteSpace(audience)) options.UserTokenAudience = audience.Trim();

        var section = configuration.GetSection(AdditionalAudiencesSection);
        if (!string.IsNullOrWhiteSpace(section.Value)) options.AdditionalUserTokenAudiences.Add(section.Value);
        foreach (var entry in section.GetChildren()) options.AdditionalUserTokenAudiences.Add(entry.Value);

        var lifetime = configuration[LifetimeSetting];
        if (!string.IsNullOrWhiteSpace(lifetime))
        {
            if (!TimeSpan.TryParse(lifetime.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                throw new BusException($"'{LifetimeSetting}' value '{lifetime}' is not a time span; write it like 01:00:00.");
            options.UserTokenLifetime = parsed;
        }

        var publish = configuration[PublishSetting];
        if (!string.IsNullOrWhiteSpace(publish))
        {
            if (!bool.TryParse(publish.Trim(), out var parsed))
                throw new BusException($"'{PublishSetting}' value '{publish}' is not valid. Use true or false.");
            options.PublishUserToken = parsed;
        }
    }

    /// <summary>Fails at startup on a scope that could never work, instead of on the first message.</summary>
    public static void ValidateScope(BusOptions options)
    {
        if (options.UserTokenLifetime is { } lifetime && lifetime <= TimeSpan.Zero)
            throw new BusException($"'{LifetimeSetting}' must be more than zero.");

        for (var i = 0; i < options.AdditionalUserTokenAudiences.Count; i++)
            if (string.IsNullOrWhiteSpace(options.AdditionalUserTokenAudiences[i]))
                throw new BusException($"'{AdditionalAudiencesSection}' entry {i} is blank.");

        var scoped = !string.IsNullOrWhiteSpace(options.UserTokenAudience) || options.AdditionalUserTokenAudiences.Count > 0;
        if (scoped && !options.Token.IsValid)
            throw new BusException(
                $"'{AudienceSetting}' and '{AdditionalAudiencesSection}' need the bus's own token parameters: set Key, " +
                $"Issuer and Audience in '{JwtTokenParameters.ConfigurationSection}' or BusOptions.Token.");
    }

    private static JwtTokenParameters WithAudience(JwtTokenParameters token, string audience) =>
        new() { Issuer = token.Issuer, Audience = audience, Key = token.Key };

    /// <summary>Adds the keys in configuration: a list, or a single value for a single key.</summary>
    public static void AddConfiguredKeys(BusOptions options, IConfiguration configuration)
    {
        var section = configuration.GetSection(AdditionalKeysSection);

        // A blank value is an unset variable or an empty list, not a key. A blank entry of the list is a
        // mistake, and is left for ValidateAdditionalKeys to report.
        if (!string.IsNullOrWhiteSpace(section.Value))
            options.AdditionalUserTokenKeys.Add(section.Value);

        foreach (var entry in section.GetChildren())
            options.AdditionalUserTokenKeys.Add(entry.Value);
    }

    /// <summary>
    /// Fails at startup on keys that could never match, instead of on the first message that needed one.
    /// </summary>
    public static void ValidateAdditionalKeys(BusOptions options)
    {
        if (options.AdditionalUserTokenKeys.Count == 0) return;

        if (!options.Token.IsValid)
            throw new BusException(
                $"'{AdditionalKeysSection}' needs the bus's own token parameters: set Key, Issuer and Audience in " +
                $"'{JwtTokenParameters.ConfigurationSection}' or BusOptions.Token.");

        for (var i = 0; i < options.AdditionalUserTokenKeys.Count; i++)
        {
            var key = options.AdditionalUserTokenKeys[i];
            if (string.IsNullOrWhiteSpace(key))
                throw new BusException($"'{AdditionalKeysSection}' entry {i} is blank.");

            try
            {
                WithKey(options.Token, key).WriteJwt(new ClaimsIdentity());
            }
            catch (Exception)
            {
                // The cause is left out: it describes the key.
                throw new BusException(
                    $"'{AdditionalKeysSection}' entry {i} cannot be used as a signing key; it is probably too short " +
                    "(HMAC-SHA256 takes 32 bytes or more).");
            }
        }
    }

    private static JwtTokenParameters WithKey(JwtTokenParameters token, string key) =>
        new() { Issuer = token.Issuer, Audience = token.Audience, Key = key };
}
