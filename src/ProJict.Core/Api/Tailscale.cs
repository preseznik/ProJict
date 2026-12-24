using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ProJict.Core.Api;

/// <summary>
/// Where built-in Tailscale (#a0d11f05) is, as its bridge says: its state ("Running", "NeedsLogin", "Starting",
/// "Stopped"...), the page to sign in at while it needs a sign-in, and its addresses and name on your tailnet.
/// </summary>
public sealed record TailscaleStatus(string State, string? SignInUrl, IReadOnlyList<IPAddress> Addresses, string? Name, string? Error = null)
{
    public static readonly TailscaleStatus Stopped = new("Stopped", null, [], null);

    public bool IsRunning => State == "Running";
    /// <summary>It waits for you to sign in, at <see cref="SignInUrl"/>.</summary>
    public bool NeedsSignIn => State == "NeedsLogin" && SignInUrl != null;
    /// <summary>Its IPv4 address on the tailnet (100.x.y.z), which the phone uses.</summary>
    public IPAddress? IPv4 => IsRunning ? Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) : null;

    /// <summary>The bridge's JSON; anything it can't read is an error status, never an exception.</summary>
    public static TailscaleStatus Parse(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(json ?? "");
            var root = document.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
            if (Text("error") is { } error) return new TailscaleStatus("Failed", null, [], null, error);
            var addresses = root.TryGetProperty("ips", out var ips) && ips.ValueKind == JsonValueKind.Array
                ? ips.EnumerateArray().Select(i => i.ValueKind == JsonValueKind.String && IPAddress.TryParse(i.GetString(), out var ip) ? ip : null).OfType<IPAddress>().ToList()
                : [];
            return new TailscaleStatus(Text("state") ?? "Stopped", Tailscale.IsSignInUrl(Text("authUrl")) ? Text("authUrl") : null, addresses,
                Text("dnsName")?.TrimEnd('.'));
        }
        catch (JsonException ex)
        {
            return new TailscaleStatus("Failed", null, [], null, ex.Message);
        }
    }
}

/// <summary>
/// A one-time key for the phone to join your Tailscale without signing in (#3130ba7d): single use, approved already,
/// and gone within minutes. It goes only into the pairing QR code.
/// </summary>
public sealed record TailscaleGrant(string AuthKey, DateTime Expires);

/// <summary>Built-in Tailscale's names and rules (#a0d11f05).</summary>
public static class Tailscale
{
    /// <summary>Tailscale's API, where the phone's one-time keys are made.</summary>
    public const string ApiBase = "https://api.tailscale.com/";
    /// <summary>How long a phone's one-time key lasts: time enough to scan the code.</summary>
    public const int PhoneKeySeconds = 600;

    /// <summary>
    /// The request for the phone's key (POST api/v2/tailnet/-/keys): single use, not ephemeral (the phone stays on your
    /// Tailscale), approved already, and short-lived.
    /// </summary>
    public static System.Text.Json.Nodes.JsonObject PhoneKeyRequest(int expirySeconds = PhoneKeySeconds) => new()
    {
        ["capabilities"] = new System.Text.Json.Nodes.JsonObject
        {
            ["devices"] = new System.Text.Json.Nodes.JsonObject
            {
                ["create"] = new System.Text.Json.Nodes.JsonObject { ["reusable"] = false, ["ephemeral"] = false, ["preauthorized"] = true },
            },
        },
        ["expirySeconds"] = expirySeconds,
        ["description"] = "ProJict phone pairing",
    };

    /// <summary>The key from Tailscale's answer; null if it isn't one (an auth key starts "tskey-auth-").</summary>
    public static TailscaleGrant? ParsePhoneKey(string? json, DateTime now)
    {
        try
        {
            using var document = JsonDocument.Parse(json ?? "");
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String || key.GetString() is not { } text ||
                !text.StartsWith("tskey-auth-", StringComparison.Ordinal)) return null;
            var expires = root.TryGetProperty("expires", out var e) && e.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(e.GetString(),
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at)
                ? at.LocalDateTime : now.AddSeconds(PhoneKeySeconds);
            return new TailscaleGrant(text, expires);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Why Tailscale didn't make the key, in words (never with the token or key in it).</summary>
    public static string PhoneKeyProblem(int status) => status switch
    {
        401 => "Tailscale didn't take the API access token: it may have expired (they last up to 90 days). Paste a new one.",
        403 => "The API access token isn't allowed to make keys: make one in Tailscale's admin page under Settings › Keys.",
        429 => "Tailscale asked to wait: try again in a minute.",
        >= 500 => "Tailscale's API didn't answer properly; try again later.",
        _ => $"Tailscale didn't make the key (HTTP {status}).",
    };

    /// <summary>A Tailscale API access token looks like "tskey-api-…".</summary>
    public static bool LooksLikeApiToken(string? text) => text?.Trim() is { Length: > 20 } t && t.StartsWith("tskey-api-", StringComparison.Ordinal) && !t.Any(char.IsWhiteSpace);

    /// <summary>The node's name on your tailnet: "projict-" and this computer's name, as Tailscale allows names (a-z, 0-9, -).</summary>
    public static string HostName(string machine)
    {
        var name = new StringBuilder();
        foreach (var c in machine.ToLowerInvariant())
            if (char.IsAsciiLetterOrDigit(c)) name.Append(c);
            else if (name.Length > 0 && name[^1] != '-') name.Append('-');
        var part = name.ToString().Trim('-');
        var host = part.Length == 0 ? "projict" : "projict-" + part;
        return host.Length <= 63 ? host : host[..63].TrimEnd('-');
    }

    /// <summary>Only Tailscale's own sign-in page is ever opened (an https address on login.tailscale.com).</summary>
    public static bool IsSignInUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        string.Equals(uri.Host, "login.tailscale.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>"Running" and the like in words, for Settings › API.</summary>
    public static string Describe(TailscaleStatus status, bool turnedOn, bool available, bool apiServesNetwork, int port) =>
        !available ? "Tailscale isn't included in this build of ProJict."
        : !turnedOn ? "Off. Turn it on, and your phone reaches ProJict through Tailscale away from home, without the Tailscale app."
        : !apiServesNetwork ? "Waiting for the API: turn it on and tick “Also let other devices on my network connect” above (your phone talks to ProJict over HTTPS)."
        : status.Error is { } error ? "Tailscale stopped: " + error
        : status.NeedsSignIn ? "Sign in to Tailscale to connect this computer: Sign in opens Tailscale's page in your browser, once."
        : status.IPv4 is { } ip ? $"On your Tailscale as {status.Name?.Split('.')[0] ?? "this computer"}: your phone reaches ProJict at https://{ip}:{port}, at home or away."
        : "Connecting to Tailscale…";
}
