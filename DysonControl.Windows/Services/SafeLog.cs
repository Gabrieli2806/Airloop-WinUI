using System.Net.Sockets;
using System.Net.WebSockets;
using DysonControl.Windows.Services.Mqtt;

namespace DysonControl.Windows.Services;

/// <summary>
/// What the connection and the automations write to app.log. An exception's
/// message can carry the fan's address, the serial or part of a server's
/// answer, so only its type and its numeric codes are written, never its text.
/// </summary>
public static class SafeLog
{
    public static void Write(string line) => AppLog.Write(line);

    public static void Failure(string what, Exception ex) => AppLog.Write($"{what}: {Describe(ex)}");

    /// <summary>For example "HttpRequestException (ConnectionError) &lt; SocketException (HostNotFound)".</summary>
    public static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (Exception? e = ex; e is not null && parts.Count < 4; e = e.InnerException)
        {
            var code = e switch
            {
                SocketException s => s.SocketErrorCode.ToString(),
                WebSocketException w => w.WebSocketErrorCode.ToString(),
                HttpRequestException h => h.StatusCode is { } status ? $"HTTP {(int)status}" : h.HttpRequestError.ToString(),
                DysonCloudException c => c.Status is { } status ? $"HTTP {(int)status}" : c.Refused ? "refused" : null,
                MqttConnectException m => $"MQTT code {m.ReturnCode}",
                _ => null,
            };
            parts.Add(code is null ? e.GetType().Name : $"{e.GetType().Name} ({code})");
        }
        return string.Join(" < ", parts);
    }
}
