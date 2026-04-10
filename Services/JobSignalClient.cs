using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using PrintAgent.Models;

namespace PrintAgent.Services;

public sealed class JobSignalClient(
    IOptions<BackendOptions> backendOptions,
    ILogger<JobSignalClient> logger)
{
    private readonly BackendOptions _backendOptions = backendOptions.Value;
    private readonly ILogger<JobSignalClient> _logger = logger;

    public async Task RunAsync(
        Func<CancellationToken, Task> onConnectedAsync,
        Func<CancellationToken, Task> onJobAvailableAsync,
        CancellationToken cancellationToken)
    {
        var reconnectDelay = TimeSpan.FromSeconds(Math.Max(1, _backendOptions.WebSocketReconnectSeconds));

        while (!cancellationToken.IsCancellationRequested)
        {
            using var socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

            if (!string.IsNullOrWhiteSpace(_backendOptions.ApiKey))
            {
                socket.Options.SetRequestHeader("X-API-KEY", _backendOptions.ApiKey);
            }

            var socketUri = BuildSocketUri();

            try
            {
                _logger.LogInformation("Conectando ao WebSocket do backend em {SocketUri}", socketUri);
                await socket.ConnectAsync(socketUri, cancellationToken);
                _logger.LogInformation("WebSocket conectado com sucesso.");

                await onConnectedAsync(cancellationToken);
                await ReceiveLoopAsync(socket, onJobAvailableAsync, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (WebSocketException ex)
            {
                _logger.LogWarning(ex, "Conexao WebSocket encerrada com erro.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha na conexao WebSocket.");
            }
            finally
            {
                await CloseSocketSafeAsync(socket);
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation(
                    "Tentando reconectar ao WebSocket em {DelaySeconds}s.",
                    reconnectDelay.TotalSeconds);
                await Task.Delay(reconnectDelay, cancellationToken);
            }
        }
    }

    private async Task ReceiveLoopAsync(
        ClientWebSocket socket,
        Func<CancellationToken, Task> onJobAvailableAsync,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        var segment = new ArraySegment<byte>(buffer);

        while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            using var messageStream = new MemoryStream();
            WebSocketReceiveResult result;

            do
            {
                result = await socket.ReceiveAsync(segment, cancellationToken);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                messageStream.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            var message = Encoding.UTF8.GetString(messageStream.ToArray());
            if (!IsJobAvailableMessage(message))
            {
                continue;
            }

            _logger.LogDebug("Evento job_available recebido pelo WebSocket.");
            await onJobAvailableAsync(cancellationToken);
        }
    }

    private Uri BuildSocketUri()
    {
        var baseUri = new Uri(_backendOptions.BaseUrl.TrimEnd('/'));
        var scheme = baseUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        var socketPath = _backendOptions.WebSocketPath.StartsWith('/')
            ? _backendOptions.WebSocketPath
            : "/" + _backendOptions.WebSocketPath;

        var builder = new UriBuilder(baseUri)
        {
            Scheme = scheme,
            Path = socketPath,
            Query = string.Empty
        };

        return builder.Uri;
    }

    private static bool IsJobAvailableMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        if (message.Contains("job_available", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            using var json = JsonDocument.Parse(message);
            if (!json.RootElement.TryGetProperty("type", out var typeElement))
            {
                return false;
            }

            return string.Equals(
                typeElement.GetString(),
                "job_available",
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static async Task CloseSocketSafeAsync(ClientWebSocket socket)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        try
        {
            await socket.CloseAsync(
                WebSocketCloseStatus.NormalClosure,
                "Encerramento do agente.",
                CancellationToken.None);
        }
        catch
        {
            // Ignora falhas de fechamento.
        }
    }
}
