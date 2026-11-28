
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace TwichNarezki.Services;

public sealed class TwitchChannelUpdateEventArgs : EventArgs
{
    public string ChannelLogin { get; init; } = "";
    public string ChannelName { get; init; } = "";
    public string Title { get; init; } = "";
    public string CategoryId { get; init; } = "";
    public string CategoryName { get; init; } = "";
    public DateTime ReceivedAt { get; init; } = DateTime.Now;
}

public sealed class TwitchEventSubService : IDisposable
{
    private const string ClientId = "hpegih3m3g1qdvl3ufe17tjxs6fidu";

    private const string EventSubUrl =
        "wss://eventsub.wss.twitch.tv/ws";

    private const string HelixUrl =
        "https://api.twitch.tv/helix/";

    private readonly HttpClient _httpClient = new();

    private CancellationTokenSource? _cancellation;
    private ClientWebSocket? _activeSocket;

    private bool _disposed;
    private readonly object _sync = new();

    public event EventHandler<TwitchChannelUpdateEventArgs>? ChannelUpdated;

    public event Action<string>? StatusChanged;

    public async Task StartAsync(
        string channelLogin,
        string userAccessToken,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(channelLogin))
            throw new ArgumentException(
                "Не указан Twitch-канал.",
                nameof(channelLogin));

        if (string.IsNullOrWhiteSpace(userAccessToken))
            throw new ArgumentException(
                "Не указан User Access Token.",
                nameof(userAccessToken));

        CancellationTokenSource linkedCts;

        lock (_sync)
        {
            _cancellation?.Cancel();
            _cancellation?.Dispose();

            _cancellation =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);

            linkedCts = _cancellation;
        }

        await RunAsync(
            channelLogin.Trim(),
            userAccessToken,
            linkedCts.Token);
    }

    private async Task RunAsync(
        string channelLogin,
        string userAccessToken,
        CancellationToken cancellationToken)
    {
        string broadcasterId =
            await GetBroadcasterIdAsync(
                channelLogin,
                userAccessToken,
                cancellationToken);

        int retryDelaySeconds = 3;

        while (!cancellationToken.IsCancellationRequested)
        {
            ClientWebSocket? socket = null;

            try
            {
                NotifyStatus("Подключение к Twitch EventSub...");

                socket = new ClientWebSocket();

                lock (_sync)
                    _activeSocket = socket;

                await socket.ConnectAsync(
                    new Uri(EventSubUrl),
                    cancellationToken);

                string sessionId =
                    await WaitForWelcomeAsync(
                        socket,
                        cancellationToken);

                await SubscribeAsync(
                    broadcasterId,
                    sessionId,
                    userAccessToken,
                    cancellationToken);

                NotifyStatus(
                    $"EventSub подключён: {channelLogin}");

                retryDelaySeconds = 3;

                while (!cancellationToken.IsCancellationRequested)
                {
                    string? message =
                        await ReceiveMessageAsync(
                            socket,
                            cancellationToken);

                    if (message == null)
                        break;

                    using JsonDocument document =
                        JsonDocument.Parse(message);

                    JsonElement root = document.RootElement;

                    if (!root.TryGetProperty(
                            "metadata", out JsonElement metadata))
                        continue;

                    string messageType =
                        GetString(metadata, "message_type");

                    switch (messageType)
                    {
                        case "session_keepalive":
                            break;

                        case "notification":
                            ProcessNotification(root);
                            break;

                        case "session_reconnect":
                            {
                                string reconnectUrl =
                                    root.GetProperty("payload")
                                        .GetProperty("session")
                                        .GetProperty("reconnect_url")
                                        .GetString() ?? "";

                                if (string.IsNullOrWhiteSpace(reconnectUrl))
                                    throw new InvalidOperationException(
                                        "Twitch не передал reconnect_url.");

                                NotifyStatus(
                                    "Twitch выполняет переподключение...");

                                var newSocket = new ClientWebSocket();

                                try
                                {
                                    await newSocket.ConnectAsync(
                                        new Uri(reconnectUrl),
                                        cancellationToken);

                                    // Twitch переносит подписки на новую сессию.
                                    // Повторно создавать подписку не нужно.
                                    await WaitForWelcomeAsync(
                                        newSocket,
                                        cancellationToken);

                                    ClientWebSocket oldSocket = socket;
                                    socket = newSocket;

                                    lock (_sync)
                                        _activeSocket = newSocket;

                                    oldSocket.Dispose();

                                    NotifyStatus(
                                        $"EventSub переподключён: {channelLogin}");
                                }
                                catch
                                {
                                    newSocket.Dispose();
                                    throw;
                                }

                                break;
                            }

                        case "revocation":
                            NotifyStatus(
                                "Twitch отозвал подписку EventSub. " +
                                "Проверь авторизацию.");
                            break;
                    }
                }
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                NotifyStatus(
                    $"Ошибка EventSub: {ex.Message}. " +
                    $"Повтор через {retryDelaySeconds} сек.");

                try
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(retryDelaySeconds),
                        cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                retryDelaySeconds = Math.Min(
                    retryDelaySeconds * 2,
                    30);
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_activeSocket, socket))
                        _activeSocket = null;
                }

                socket?.Dispose();
            }
        }

        NotifyStatus("EventSub отключён.");
    }

    private async Task<string> GetBroadcasterIdAsync(
        string channelLogin,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{HelixUrl}users?login={Uri.EscapeDataString(channelLogin)}");

        AddHeaders(request, accessToken);

        using HttpResponseMessage response =
            await _httpClient.SendAsync(
                request,
                cancellationToken);

        string body =
            await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Не удалось получить Twitch User ID: " +
                $"{(int)response.StatusCode}. {body}");
        }

        using JsonDocument document = JsonDocument.Parse(body);

        JsonElement data = document.RootElement.GetProperty("data");

        if (data.GetArrayLength() == 0)
        {
            throw new InvalidOperationException(
                $"Twitch-канал {channelLogin} не найден.");
        }

        return data[0].GetProperty("id").GetString()
            ?? throw new InvalidOperationException(
                "Twitch не вернул ID канала.");
    }

    private async Task SubscribeAsync(
        string broadcasterId,
        string sessionId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var payload = new
        {
            type = "channel.update",
            version = "2",
            condition = new
            {
                broadcaster_user_id = broadcasterId
            },
            transport = new
            {
                method = "websocket",
                session_id = sessionId
            }
        };

        string json = JsonSerializer.Serialize(payload);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{HelixUrl}eventsub/subscriptions");

        AddHeaders(request, accessToken);

        request.Content = new StringContent(
            json,
            Encoding.UTF8,
            "application/json");

        using HttpResponseMessage response =
            await _httpClient.SendAsync(
                request,
                cancellationToken);

        string body =
            await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Не удалось создать EventSub подписку: " +
                $"{(int)response.StatusCode}. {body}");
        }
    }

    private static async Task<string> WaitForWelcomeAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        using var timeoutCts =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);

        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        while (true)
        {
            string? message =
                await ReceiveMessageAsync(
                    socket,
                    timeoutCts.Token);

            if (message == null)
                throw new WebSocketException(
                    "Twitch закрыл соединение до welcome.");

            using JsonDocument document =
                JsonDocument.Parse(message);

            JsonElement root = document.RootElement;

            if (!root.TryGetProperty(
                    "metadata", out JsonElement metadata))
                continue;

            string messageType =
                GetString(metadata, "message_type");

            if (messageType == "session_welcome")
            {
                return root.GetProperty("payload")
                    .GetProperty("session")
                    .GetProperty("id")
                    .GetString()
                    ?? throw new InvalidOperationException(
                        "Twitch не вернул ID WebSocket-сессии.");
            }

            if (messageType == "session_reconnect")
            {
                throw new InvalidOperationException(
                    "Twitch запросил переподключение до welcome.");
            }
        }
    }

    private static async Task<string?> ReceiveMessageAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];

        using var messageStream = new MemoryStream();

        while (true)
        {
            WebSocketReceiveResult result =
                await socket.ReceiveAsync(
                    new ArraySegment<byte>(buffer),
                    cancellationToken);

            if (result.MessageType == WebSocketMessageType.Close)
                return null;

            if (result.MessageType == WebSocketMessageType.Binary)
                continue;

            messageStream.Write(
                buffer,
                0,
                result.Count);

            if (result.EndOfMessage)
                break;
        }

        return Encoding.UTF8.GetString(
            messageStream.ToArray());
    }

    private void ProcessNotification(JsonElement root)
    {
        if (!root.TryGetProperty(
                "payload", out JsonElement payload))
            return;

        if (!payload.TryGetProperty(
                "event", out JsonElement eventData))
            return;

        var args = new TwitchChannelUpdateEventArgs
        {
            ChannelLogin = GetString(
                eventData, "broadcaster_user_login"),

            ChannelName = GetString(
                eventData, "broadcaster_user_name"),

            Title = GetString(
                eventData, "title"),

            CategoryId = GetString(
                eventData, "category_id"),

            CategoryName = GetString(
                eventData, "category_name"),

            ReceivedAt = DateTime.Now
        };

        ChannelUpdated?.Invoke(this, args);

        NotifyStatus(
            $"Изменение канала: {args.CategoryName}");
    }

    private static string GetString(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(
                propertyName, out JsonElement value))
            return "";

        return value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    private static void AddHeaders(
        HttpRequestMessage request,
        string accessToken)
    {
        request.Headers.Add("Client-Id", ClientId);

        request.Headers.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                accessToken);
    }

    private void NotifyStatus(string message)
    {
        try
        {
            StatusChanged?.Invoke(message);
        }
        catch
        {
            // Ошибка обработчика интерфейса не должна останавливать EventSub.
        }
    }

    public Task StopAsync()
    {
        lock (_sync)
        {
            _cancellation?.Cancel();

            try
            {
                _activeSocket?.Abort();
            }
            catch
            {
                // Сокет мог быть уже закрыт.
            }
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        lock (_sync)
        {
            _cancellation?.Cancel();

            try
            {
                _activeSocket?.Abort();
                _activeSocket?.Dispose();
            }
            catch
            {
                // Игнорируем ошибки закрытия.
            }

            _activeSocket = null;

            _cancellation?.Dispose();
            _cancellation = null;
        }

        _httpClient.Dispose();
    }
}
