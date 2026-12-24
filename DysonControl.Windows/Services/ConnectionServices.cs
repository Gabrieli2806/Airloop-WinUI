using System.Net;
using System.Net.WebSockets;
using DysonControl.Windows.Services.Mqtt;

namespace DysonControl.Windows.Services;

/// <summary>An open byte stream to a broker, and what has to be disposed to close it.</summary>
public sealed record CloudTransport(Stream Stream, IDisposable Owner);

/// <summary>
/// What a <see cref="DysonConnection"/> needs from outside: saved secrets,
/// Dyson's cloud, the network search and the clock. The app passes the real
/// ones (<see cref="DeviceManager"/>); the tests pass fakes on this PC, so
/// they never reach a fan, Dyson or the credential locker.
/// </summary>
public sealed class ConnectionServices
{
    public required Func<string, string?> GetPassword { get; init; }
    public required Func<string?> GetAccountToken { get; init; }

    /// <summary>Account token and serial in, credentials for the cloud broker out.</summary>
    public required Func<string, string, CancellationToken, Task<IotCredentials>> GetIotCredentials { get; init; }

    public required Func<IotCredentials, CancellationToken, Task<CloudTransport>> OpenCloud { get; init; }

    /// <summary>Looks for the device on the local network; null when it is not there.</summary>
    public required Func<SavedDevice, string, CancellationToken, Task<string?>> FindAddress { get; init; }

    public required Action SaveSettings { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;
    public int LocalPort { get; init; } = 1883;

    /// <summary>Opens the WebSocket that Dyson's cloud broker speaks MQTT over.</summary>
    public static async Task<CloudTransport> OpenWebSocketAsync(Uri address, IotCredentials iot, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.AddSubProtocol("mqtt");
            socket.Options.SetRequestHeader(iot.TokenKey, iot.TokenValue);
            socket.Options.SetRequestHeader("X-Amz-CustomAuthorizer-Name", iot.AuthorizerName);
            socket.Options.SetRequestHeader("X-Amz-CustomAuthorizer-Signature", iot.TokenSignature);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await socket.ConnectAsync(address, timeout.Token).ConfigureAwait(false);
            return new CloudTransport(new WebSocketByteStream(socket), socket);
        }
        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            var status = socket.HttpStatusCode;
            socket.Dispose();
            throw new DysonCloudException(Loc.Get("Conn_CloudRefused"), status: status);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
