using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QuantConnect.Brokerages.Longbridge;

internal sealed class LongbridgeRestClient : IDisposable
{
    private readonly string _key, _secret, _token;
    private readonly bool _paper;
    private readonly HttpClient _http;
    private bool _verified;
    // Both the brokerage and the quote handler's account preflight share this process-wide trade quota.
    private static readonly TradeQuota ProcessQuota = new();
    private readonly TradeQuota _quota;
    internal bool IsUs { get; }

    internal static LongbridgeRestClient FromEnvironment(string mode)
    {
        if (mode is not ("live" or "paper"))
            throw new ArgumentException("longbridge-mode must be paper or live.");
        var prefix = "LONGBRIDGE_" + mode.ToUpperInvariant() + "_";
        string Credential(string name) =>
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(prefix + name))
                ? Environment.GetEnvironmentVariable(prefix + name)
                : throw new InvalidOperationException("Set " + prefix + name + " for this account.");
        return new(mode, Credential("APP_KEY"), Credential("APP_SECRET"), Credential("ACCESS_TOKEN"),
            new HttpClientHandler { AllowAutoRedirect = false }, ProcessQuota);
    }

    internal LongbridgeRestClient(string mode, string key, string secret, string token, HttpMessageHandler handler, TradeQuota quota = null)
    {
        if (mode is not ("live" or "paper") || token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Longbridge requires an explicit mode and API-key credentials.");
        _quota = quota ?? new TradeQuota();
        _key = key;
        _secret = secret;
        _token = token;
        _paper = mode == "paper";
        IsUs = new[] { key, secret, token }.Any(x => x.StartsWith("us_", StringComparison.Ordinal));
        if (IsUs && _paper)
            throw new InvalidOperationException("Longbridge US accounts do not have a broker paper environment.");
        if (TokenChannel(token) is { } claimedChannel) VerifyChannel(claimedChannel);
        _http = new(handler) { BaseAddress = new Uri("https://openapi.longbridge.com/"), Timeout = TimeSpan.FromSeconds(10) };
    }

    internal void VerifyAccount()
    {
        _verified = false;
        var claim = TokenChannel(_token);
        if (claim != null) VerifyChannel(claim);
        if (IsUs)
        {
            // This authenticated endpoint is exclusive to US live accounts.
            Get("/v1/us/assets/overview").GetProperty("currency");
        }
        else
        {
            var positions = Get("/v1/asset/stock");
            var channels = positions.Rows("list").Select(v => v.GetProperty("account_channel").GetString()).ToList();
            if (channels.Count == 0 && claim == null)
                throw new InvalidOperationException("Longbridge did not identify this account's paper/live channel.");
            foreach (var channel in channels) VerifyChannel(channel);
        }
        _verified = true;
    }

    private void VerifyChannel(string channel)
    {
        if (string.IsNullOrWhiteSpace(channel) || (channel == "lb_papertrading") != _paper ||
            (!_paper && channel.Contains("paper", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Longbridge account channel does not match the selected paper/live mode.");
    }

    private static string TokenChannel(string token)
    {
        var segments = token.Split('.');
        if (segments.Length != 3) return null;
        try
        {
            var encoded = segments[1].Replace('-', '+').Replace('_', '/');
            using var claims = JsonDocument.Parse(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')));
            var root = claims.RootElement;
            if (root.Text("ac") is { Length: > 0 } ac) return ac;
            if (root.Text("sub") is { Length: > 0 } sub && sub.TrimStart().StartsWith('{'))
            {
                using var subject = JsonDocument.Parse(sub);
                if (subject.RootElement.Text("account_channel") is { Length: > 0 } channel) return channel;
            }
            return root.Text("account_channel");
        }
        catch (Exception ex) when (ex is JsonException or FormatException) { return null; }
    }

    internal JsonElement Get(string path, string query = "") => Send(HttpMethod.Get, path, query);
    internal JsonElement Send(HttpMethod method, string path, string query = "", object payload = null)
    {
        if (method != HttpMethod.Get && !_verified)
            throw new InvalidOperationException("Account has not been verified.");
        var body = payload == null ? null : JsonSerializer.Serialize(payload);
        lock (_quota)
        {
            _quota.Wait();
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(method, path + (query.Length == 0 ? "" : "?" + query));
            request.Headers.Add("Authorization", _token);
            request.Headers.Add("X-Api-Key", _key);
            request.Headers.Add("X-Timestamp", timestamp);
            request.Headers.Add("X-Api-Signature", Signature(method.Method, path, query, _key, _secret, _token, timestamp, body));
            request.Headers.Add("X-Dc-Region", IsUs ? "us" : "ap");
            if (_paper) request.Headers.Add("X-Papertrading", "true");
            if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = _http.Send(request);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Longbridge {method} {path}: HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            using var json = JsonDocument.Parse(response.Content.ReadAsStream());
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("code", out var status) ||
                status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var code))
                throw new InvalidDataException("Malformed Longbridge response status.");
            if (code != 0)
            {
                var message = root.Text("message") ?? "Request rejected";
                foreach (var credential in new[] { _key, _secret, _token }) message = message.Replace(credential, "[redacted]");
                throw new LongbridgeRejection(code, message);
            }
            if (!root.TryGetProperty("data", out var data)) throw new InvalidDataException("Missing Longbridge response data.");
            return data.Clone();
        }
    }

    internal static string Signature(string method, string path, string query, string key, string secret, string token, string time, string body)
    {
        const string signed = "authorization;x-api-key;x-timestamp";
        static string Hash(string s) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(s)));
        var canon = $"{method}|{path}|{query}|authorization:{token}\nx-api-key:{key}\nx-timestamp:{time}\n|{signed}|" +
                    (body == null ? "" : Hash(body));
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes("HMAC-SHA256|" + Hash(canon)));
        return "HMAC-SHA256 SignedHeaders=" + signed + ", Signature=" + Convert.ToHexStringLower(digest);
    }
    public void Dispose() => _http.Dispose();

    internal sealed class TradeQuota
    {
        private readonly Queue<long> _times = new();
        private long _last;

        internal void Wait()
        {
            if (_times.Count == 30)
            {
                var delay = TimeSpan.FromSeconds(30) - Stopwatch.GetElapsedTime(_times.Dequeue());
                if (delay > TimeSpan.Zero) Thread.Sleep(delay + TimeSpan.FromMilliseconds(1));
            }
            if (_last != 0)
            {
                var delay = TimeSpan.FromMilliseconds(20) - Stopwatch.GetElapsedTime(_last);
                if (delay > TimeSpan.Zero) Thread.Sleep(delay + TimeSpan.FromMilliseconds(1));
            }
            _last = Stopwatch.GetTimestamp();
            _times.Enqueue(_last);
        }
    }
}

internal sealed class LongbridgeRejection(int code, string message) : Exception($"Longbridge {code}: {message}");

internal static class JsonFields
{
    internal static string Text(this JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ToString().Trim() : null;
    internal static IEnumerable<JsonElement> Rows(this JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) yield break;
        foreach (var row in value.EnumerateArray()) yield return row;
    }
    internal static decimal Number(this JsonElement item, string key) =>
        decimal.Parse(item.GetProperty(key).ToString(), NumberStyles.Float, CultureInfo.InvariantCulture);
    internal static decimal NumberOrZero(this JsonElement item, string key) =>
        string.IsNullOrEmpty(item.Text(key)) ? 0m : item.Number(key);
}
