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
            return options.Token.ReadJwt(jwt);
        }
        // Only a signature that does not match is worth another key. The signature is checked first, so
        // any other failure (expired, wrong issuer or audience, not a token) stands whatever the key.
        catch (SecurityTokenInvalidSignatureException) when (options.AdditionalUserTokenKeys.Count > 0)
        {
            foreach (var key in options.AdditionalUserTokenKeys)
            {
                try
                {
                    return WithKey(options.Token, key).ReadJwt(jwt);
                }
                catch (SecurityTokenInvalidSignatureException)
                {
                }
            }

            throw;
        }
    }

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
