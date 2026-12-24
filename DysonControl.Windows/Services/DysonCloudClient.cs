using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace DysonControl.Windows.Services;

/// <summary>A device from the account, with its local MQTT credentials decrypted.</summary>
/// <param name="TopicRoot">MQTT topic prefix exactly as the account reports it.</param>
public sealed record CloudDevice(string Serial, string Name, string ProductType, string TopicRoot, string Firmware, string Password);

/// <summary>What it takes to reach one device through Dyson's AWS IoT broker.</summary>
public sealed record IotCredentials(string Endpoint, string ClientId, string AuthorizerName,
    string TokenKey, string TokenValue, string TokenSignature);

public sealed class DysonCloudException(string message, bool authExpired = false, HttpStatusCode? status = null, bool refused = false)
    : Exception(message)
{
    /// <summary>The saved account token was refused; the user has to sign in again.</summary>
    public bool AuthExpired { get; } = authExpired;

    /// <summary>What Dyson's server answered, when it was an HTTP error. The log uses it instead of the message.</summary>
    public HttpStatusCode? Status { get; } = status;

    /// <summary>
    /// Dyson said no, rather than being out of reach. Asking again soon will
    /// not change that, and could get the account blocked.
    /// </summary>
    public bool Refused { get; } = refused || authExpired || (int?)status is >= 400 and < 500;
}

/// <summary>
/// Signs in to the Dyson account to read each device's local MQTT
/// credentials, and, for devices whose own broker refuses local clients,
/// hands out credentials for Dyson's cloud MQTT proxy. Flow and paths follow
/// libdyson-neon and the community spec (libdyson-wg/appapi).
/// </summary>
public sealed class DysonCloudClient : IDisposable
{
    private const string GlobalHost = "https://appapi.cp.dyson.com";
    private const string ChinaHost = "https://appapi.cp.dyson.cn";

    private readonly HttpClient _http;
    private readonly string _country;
    private string? _challengeId;
    private string? _email;
    private string? _token;

    /// <summary>The account token after <see cref="VerifyAsync"/>, to be kept for later cloud connections.</summary>
    public string? Token => _token;

    /// <param name="server">Another server than Dyson's, for the tests.</param>
    public DysonCloudClient(string country, string? token, Uri? server = null) : this(country)
    {
        _token = token;
        if (server is not null)
            _http.BaseAddress = server;
    }

    public DysonCloudClient(string country)
    {
        _country = string.IsNullOrWhiteSpace(country) ? "US" : country.Trim().ToUpperInvariant();
        _http = new HttpClient
        {
            BaseAddress = new Uri(_country == "CN" ? ChinaHost : GlobalHost),
            Timeout = TimeSpan.FromSeconds(20),
        };
        // The API only answers clients that look like the Android app.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("android client");
    }

    /// <summary>Step 1: checks the account and asks Dyson to email a one-time code.</summary>
    public async Task RequestCodeAsync(string email, CancellationToken ct)
    {
        _email = email.Trim();

        // Dyson refuses the login calls unless this is called first.
        using (var provision = await _http.GetAsync("/v1/provisioningservice/application/Android/version", ct))
            await EnsureOk(provision, Loc.Get("Cloud_NoAnswer"));

        using (var status = await _http.PostAsJsonAsync($"/v3/userregistration/email/userstatus?country={_country}",
                   new { email = _email }, ct))
        {
            await EnsureOk(status, Loc.Get("Cloud_CheckAccount"));
            var body = await status.Content.ReadFromJsonAsync<JsonObject>(ct);
            var accountStatus = body?["accountStatus"]?.ToString();
            if (accountStatus != "ACTIVE")
                throw new DysonCloudException(accountStatus is null
                    ? Loc.Get("Cloud_UnknownEmail")
                    : Loc.GetFormat("Cloud_AccountStatus", accountStatus.ToLowerInvariant()));
        }

        using var auth = await _http.PostAsJsonAsync($"/v3/userregistration/email/auth?country={_country}&culture=en-US",
            new { email = _email }, ct);
        if (auth.StatusCode == HttpStatusCode.TooManyRequests)
            throw new DysonCloudException(Loc.Get("Cloud_TooManyCodes"));
        await EnsureOk(auth, Loc.Get("Cloud_RequestCode"));

        var authBody = await auth.Content.ReadFromJsonAsync<JsonObject>(ct);
        _challengeId = authBody?["challengeId"]?.ToString()
            ?? throw new DysonCloudException(Loc.Get("Cloud_NoChallenge"));
    }

    /// <summary>Step 2: exchanges the password and emailed code for a token.</summary>
    public async Task VerifyAsync(string password, string code, CancellationToken ct)
    {
        if (_challengeId is null || _email is null)
            throw new DysonCloudException(Loc.Get("Cloud_RequestCodeFirst"));

        using var verify = await _http.PostAsJsonAsync("/v3/userregistration/email/verify", new
        {
            email = _email,
            password,
            challengeId = _challengeId,
            otpCode = code.Trim(),
        }, ct);

        if (verify.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new DysonCloudException(Loc.Get("Cloud_WrongCode"));
        await EnsureOk(verify, Loc.Get("Cloud_SignIn"));

        var body = await verify.Content.ReadFromJsonAsync<JsonObject>(ct);
        _token = body?["token"]?.ToString()
            ?? throw new DysonCloudException(Loc.Get("Cloud_NoToken"));
    }

    /// <summary>Step 3: lists the fans and purifiers on the account.</summary>
    public async Task<IReadOnlyList<CloudDevice>> GetDevicesAsync(CancellationToken ct)
    {
        if (_token is null)
            throw new DysonCloudException(Loc.Get("Cloud_SignInFirst"));

        using (var provision = await _http.GetAsync("/v1/provisioningservice/application/Android/version", ct))
            await EnsureOk(provision, Loc.Get("Cloud_NoAnswer"));

        // /v3/manifest is what current tools use, and its credentials are the
        // ones newer firmware accepts; the v2 list is only a fallback.
        var v3 = await GetJsonArrayAsync("/v3/manifest", ct);
        if (v3 is not null)
            return ParseV3(v3);

        var v2 = await GetJsonArrayAsync("/v2/provisioningservice/manifest", ct)
            ?? throw new DysonCloudException(Loc.Get("Cloud_ListAccount"));
        return ParseV2(v2);
    }

    private async Task<JsonArray?> GetJsonArrayAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            return null;
        await EnsureOk(response, Loc.Get("Cloud_List"));
        return await response.Content.ReadFromJsonAsync<JsonArray>(ct);
    }

    /// <summary>
    /// v3: camelCase, with credentials and topic under
    /// connectedConfiguration.mqtt (libdyson-wg/appapi openapi.yaml).
    /// </summary>
    private static List<CloudDevice> ParseV3(JsonArray list)
    {
        var devices = new List<CloudDevice>();
        foreach (var item in list.OfType<JsonObject>())
        {
            var serial = item["serialNumber"]?.ToString();
            var mqtt = item["connectedConfiguration"]?["mqtt"];
            var credentials = mqtt?["localBrokerCredentials"]?.ToString();
            if (string.IsNullOrEmpty(serial) || string.IsNullOrEmpty(credentials))
                continue;   // lights, robots and app-only devices

            var firmware = item["connectedConfiguration"]?["firmware"]?["version"]?.ToString() ?? "";
            var type = item["type"]?.ToString() ?? "";
            var code = ResolveProductType(type, null, item["variant"]?.ToString(), firmware);
            var root = mqtt?["mqttRootTopicLevel"]?.ToString();
            if (string.IsNullOrEmpty(root))
                root = code;
            if (!DysonProduct.IsSupported(code) && !DysonProduct.IsSupported(root))
                continue;
            if (!DysonProduct.IsSupported(code))
                code = root;

            if (TryDecrypt(serial, credentials) is { } password)
                devices.Add(new CloudDevice(serial, item["name"]?.ToString() ?? serial, code, root, firmware, password));
        }
        return devices;
    }

    /// <summary>v2: PascalCase, as read by libdyson-neon.</summary>
    private static List<CloudDevice> ParseV2(JsonArray list)
    {
        var devices = new List<CloudDevice>();
        foreach (var item in list.OfType<JsonObject>())
        {
            var serial = item["Serial"]?.ToString();
            var credentials = item["LocalCredentials"]?.ToString();
            if (string.IsNullOrEmpty(serial) || string.IsNullOrEmpty(credentials))
                continue;

            var firmware = item["Version"]?.ToString() ?? "";
            var type = ResolveProductType(item["ProductType"]?.ToString() ?? "", item["type"]?.ToString(),
                item["variant"]?.ToString(), firmware);
            if (!DysonProduct.IsSupported(type))
                continue;

            if (TryDecrypt(serial, credentials) is { } password)
                devices.Add(new CloudDevice(serial, item["Name"]?.ToString() ?? serial, type, type, firmware, password));
        }
        return devices;
    }

    private static string? TryDecrypt(string serial, string credentials)
    {
        try
        {
            return DysonCredentials.DecryptLocalCredentials(credentials);
        }
        catch (Exception ex)
        {
            SafeLog.Failure("The credentials of a device in the account could not be read", ex);
            return null;
        }
    }

    /// <summary>Credentials for the cloud MQTT proxy of one device (POST /v2/authorize/iot-credentials).</summary>
    public async Task<IotCredentials> GetIotCredentialsAsync(string serial, CancellationToken ct)
    {
        if (_token is null)
            throw new DysonCloudException(Loc.Get("Cloud_SignInFirst"), authExpired: true);

        using (var provision = await _http.GetAsync("/v1/provisioningservice/application/Android/version", ct))
            await EnsureOk(provision, Loc.Get("Cloud_NoAnswer"));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v2/authorize/iot-credentials")
        {
            // Capital S is required; JsonContent.Create would camel-case it to
            // "serial" and Dyson answers 400 "incorrect request".
            Content = new StringContent(new JsonObject { ["Serial"] = serial }.ToJsonString(),
                System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new DysonCloudException(Loc.Get("Cloud_Expired"), authExpired: true, response.StatusCode);
        await EnsureOk(response, Loc.Get("Cloud_IotAccess"));

        var body = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        var creds = body?["IoTCredentials"];
        string Need(JsonNode? node, string name) => node?[name]?.ToString() is { Length: > 0 } v
            ? v
            : throw new DysonCloudException(Loc.GetFormat("Cloud_MissingField", name));

        return new IotCredentials(
            Need(body, "Endpoint"),
            Need(creds, "ClientId"),
            Need(creds, "CustomAuthorizerName"),
            creds?["TokenKey"]?.ToString() is { Length: > 0 } key ? key : "token",
            Need(creds, "TokenValue"),
            Need(creds, "TokenSignature"));
    }

    /// <summary>
    /// The MQTT topic needs the variant letter (438 + K = 438K). It comes
    /// from the "variant" field, the end of "type", or the 4th character of
    /// the firmware version, in that order.
    /// </summary>
    internal static string ResolveProductType(string productType, string? type, string? variant, string firmware)
    {
        var baseType = productType;
        if (!string.IsNullOrEmpty(type))
        {
            if (type.Length > 3 && "EKM".Contains(char.ToUpperInvariant(type[^1])) && char.IsDigit(type[0]))
            {
                baseType = type[..^1];
                variant ??= type[^1].ToString();
            }
            else if (char.IsDigit(type[0]))
            {
                baseType = type;
            }
        }

        if (baseType is not ("438" or "527" or "358"))
            return baseType;

        if (string.IsNullOrEmpty(variant) && firmware.Length >= 4 && firmware.StartsWith(baseType, StringComparison.Ordinal)
            && "EKM".Contains(firmware[3]))
            variant = firmware[3].ToString();
        if (string.IsNullOrEmpty(variant) && baseType == "358" && firmware.StartsWith("ECG2", StringComparison.Ordinal))
            variant = "E";

        return string.IsNullOrEmpty(variant) ? baseType : baseType + variant.ToUpperInvariant();
    }

    private static async Task EnsureOk(HttpResponseMessage response, string what)
    {
        if (response.IsSuccessStatusCode)
            return;
        if ((int)response.StatusCode >= 500)
            throw new DysonCloudException(Loc.GetFormat("Cloud_ServerProblem", what, (int)response.StatusCode), status: response.StatusCode);
        var detail = "";
        try { detail = (await response.Content.ReadAsStringAsync()).Trim(); } catch { }
        if (detail.Length > 160) detail = detail[..160];
        throw new DysonCloudException($"{what} ({(int)response.StatusCode}). {detail}".Trim(), status: response.StatusCode);
    }

    public void Dispose() => _http.Dispose();
}
