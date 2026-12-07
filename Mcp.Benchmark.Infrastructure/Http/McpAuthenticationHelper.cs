using System;
using System.Net.Http.Headers;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.Infrastructure.Http;

/// <summary>
/// Shared helper for building Authorization headers from <see cref="AuthenticationConfig"/>.
/// Centralizes bearer token normalization logic so HTTP callers and SDK transports stay consistent.
/// </summary>
internal static class McpAuthenticationHelper
{
    internal static Func<System.Text.Json.JsonElement, bool> CreatePrivateValueRetentionGuard(McpServerConfig server)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        var contextAvailable = Capture();
        return value =>
        {
            if (!contextAvailable || !Capture()) return false;
            return Inspect(value);
        };

        bool Inspect(System.Text.Json.JsonElement value) => value.ValueKind switch
        {
            System.Text.Json.JsonValueKind.Object => value.EnumerateObject().All(property =>
                SafeText(property.Name) && Inspect(property.Value)),
            System.Text.Json.JsonValueKind.Array => value.EnumerateArray().All(Inspect),
            System.Text.Json.JsonValueKind.String => SafeText(value.GetString()!),
            _ => SafeText(value.GetRawText())
        };

        bool SafeText(string text) => !known.Any(secret => text.Contains(secret, StringComparison.Ordinal));

        bool CaptureHeader(string name, string value)
        {
            Add(value);
            if (name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)) return false;
            if (!name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var component in value.Split(';'))
            {
                var part = component.Trim(' ', '\t');
                var separator = part.IndexOf('=');
                if (separator <= 0 || part.AsSpan(0, separator).ContainsAnyExcept(
                    "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!#$%&'*+-.^_`|~".AsSpan()))
                    return false;
                var rawValue = part[(separator + 1)..];
                var payload = rawValue;
                if (rawValue.StartsWith('"'))
                {
                    if (rawValue.Length < 2 || !rawValue.EndsWith('"')) return false;
                    payload = rawValue[1..^1];
                }
                // RFC 6265 cookie-octet excludes quotes, separators, escapes and whitespace.
                if (payload.Any(character => character is not ('!' or >= '#' and <= '+' or >= '-' and <= ':' or
                    >= '<' and <= '[' or >= ']' and <= '~')))
                    return false;
                Add(rawValue);
                Add(payload);
            }
            return true;
        }

        bool Capture()
        {
            if (server.HasRedactedEndpointComponents()) return false;
            var authentication = server.Authentication;
            var token = ResolveToken(authentication);
            var configuredCredential = !string.IsNullOrWhiteSpace(token) || !string.IsNullOrEmpty(authentication?.Password);
            Add(token);
            Add(authentication?.Password);
            var redacted = server.CloneWithoutSecrets();
            foreach (var header in server.Headers)
                if (redacted.Headers.GetValueOrDefault(header.Key) != header.Value)
                { if (!CaptureHeader(header.Key, header.Value)) return false; configuredCredential |= !string.IsNullOrEmpty(header.Value); }
            foreach (var variable in server.Environment)
                if (redacted.Environment.GetValueOrDefault(variable.Key) != variable.Value) Add(variable.Value);
            if (authentication != null)
                foreach (var header in authentication.CustomHeaders)
                    if (redacted.Authentication?.CustomHeaders.GetValueOrDefault(header.Key) != header.Value)
                    { if (!CaptureHeader(header.Key, header.Value)) return false; configuredCredential |= !string.IsNullOrEmpty(header.Value); }
            if (authentication?.TokenRef != null && string.IsNullOrWhiteSpace(token)) return false;
            return authentication == null ||
                !(authentication.Required || authentication.AllowInteractive ||
                  !string.IsNullOrWhiteSpace(authentication.Type) && !authentication.Type.Equals("none", StringComparison.OrdinalIgnoreCase)) ||
                configuredCredential;
        }

        void Add(string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            known.Add(value);
            var normalized = NormalizeBearerToken(value);
            if (normalized.Length > 0) known.Add(normalized);
            if (AuthenticationHeaderValue.TryParse(value, out var header) && !string.IsNullOrEmpty(header.Parameter))
                known.Add(header.Parameter);
        }
    }

    public static bool IsRuntimeProtocolHeader(string name) =>
        string.Equals(name, McpSpecConstants.ProtocolVersionHeader, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, McpSpecConstants.MethodHeader, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, McpSpecConstants.NameHeader, StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(McpSpecConstants.ParameterHeaderPrefix, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, McpSpecConstants.SessionIdHeader, StringComparison.OrdinalIgnoreCase);

    public static bool IsRuntimeIdentityHeader(string name) =>
        IsRuntimeProtocolHeader(name) || string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase);

    public static void ApplyCustomHeaders(HttpRequestHeaders headers, AuthenticationConfig? authentication)
    {
        if (authentication is null) return;
        foreach (var header in authentication.CustomHeaders)
        {
            if (string.IsNullOrWhiteSpace(header.Key) || header.Value is null) continue;
            try
            {
                headers.Remove(header.Key);
                headers.Add(header.Key, header.Value);
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException or InvalidOperationException)
            {
                throw new InvalidOperationException("Configured request header has an invalid name or value.");
            }
        }
    }

    /// <summary>
    /// Builds an Authorization header value (e.g. "Bearer &lt;token&gt;") based on the authentication config.
    /// </summary>
    /// <returns>
    /// A string suitable for an HTTP Authorization header, or <c>null</c> if no auth should be applied,
    /// or <c>string.Empty</c> when an explicit empty token was provided ("no auth, do not fall back").
    /// </returns>
    public static string? BuildAuthorizationHeaderValue(AuthenticationConfig? authentication)
    {
        if (authentication == null)
        {
            return null;
        }

        var resolvedToken = ResolveToken(authentication);
        if (string.IsNullOrWhiteSpace(resolvedToken))
        {
            // Explicit auth config with empty token means: "no auth".
            // Callers can use this to avoid falling back to any global/default auth.
            return string.Empty;
        }

        var token = NormalizeBearerToken(resolvedToken);

        if (authentication.Type?.Equals("bearer", StringComparison.OrdinalIgnoreCase) == true)
        {
            return $"Bearer {token}";
        }

        // For unknown types, respect the raw token string once normalized.
        return token;
    }

    public static string? ResolveToken(AuthenticationConfig? authentication)
    {
        if (!string.IsNullOrWhiteSpace(authentication?.Token))
        {
            return authentication.Token;
        }

        var reference = authentication?.TokenRef;
        if (reference == null ||
            string.IsNullOrWhiteSpace(reference.Name) ||
            !string.Equals(reference.Provider, SecretRefProviders.Environment, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Environment.GetEnvironmentVariable(reference.Name.Trim());
    }

    public static bool HasCredential(AuthenticationConfig? authentication) =>
        !string.IsNullOrWhiteSpace(ResolveToken(authentication));

    /// <summary>
    /// Normalizes a bearer token by trimming and removing any leading "Bearer " prefix.
    /// </summary>
    public static string NormalizeBearerToken(string token)
    {
        var normalized = token?.Trim() ?? string.Empty;
        if (normalized.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized.Substring("Bearer ".Length).Trim();
        }

        return normalized;
    }

    /// <summary>
    /// Applies an Authorization header to <see cref="HttpRequestHeaders"/> when the provided
    /// header value is non-empty.
    /// </summary>
    public static void ApplyAuthorizationHeader(HttpRequestHeaders headers, string? headerValue)
    {
        if (headers == null)
        {
            throw new ArgumentNullException(nameof(headers));
        }

        headers.Authorization = null;

        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return;
        }

        headers.Authorization = AuthenticationHeaderValue.Parse(headerValue);
    }
}
