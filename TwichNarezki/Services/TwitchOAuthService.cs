
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TwichNarezki.Services;

public sealed class TwitchOAuthResult
{
    public string AccessToken { get; init; } = "";
    public string RefreshToken { get; init; } = "";
    public int ExpiresIn { get; init; }
    public string TokenType { get; init; } = "bearer";
}

public sealed class TwitchOAuthService : IDisposable
{
    private const string ClientId = "hpegih3m3g1qdvl3ufe17tjxs6fidu";
    private const string RedirectUri = "http://localhost:3000";
    private const int RedirectPort = 3000;

    private const string AuthorizeUrl =
        "https://id.twitch.tv/oauth2/authorize";

    private const string TokenUrl =
        "https://id.twitch.tv/oauth2/token";

    private readonly HttpClient _httpClient = new();
    private bool _disposed;

    public async Task<TwitchOAuthResult> AuthorizeAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string clientSecret =
            Environment.GetEnvironmentVariable("TWITCH_CLIENT_SECRET");

        if (string.IsNullOrWhiteSpace(clientSecret))
        {
            throw new InvalidOperationException(
                "Не найдена переменная окружения TWITCH_CLIENT_SECRET. " +
                "Добавь Client Secret в переменные среды Windows.");
        }

        string state = Convert.ToHexString(
            RandomNumberGenerator.GetBytes(32));

        using var listener = new TcpListener(IPAddress.Loopback, RedirectPort);
        listener.Start();

        using var timeoutCts =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

        try
        {
            string authorizationUrl =
                $"{AuthorizeUrl}?" +
                $"client_id={Uri.EscapeDataString(ClientId)}" +
                $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
                "&response_type=code" +
                $"&state={Uri.EscapeDataString(state)}";

            Process.Start(new ProcessStartInfo
            {
                FileName = authorizationUrl,
                UseShellExecute = true
            });

            using TcpClient client =
                await listener.AcceptTcpClientAsync(timeoutCts.Token);

            string? requestTarget;

            using (var stream = client.GetStream())
            {
                using var reader = new StreamReader(
                    stream,
                    Encoding.ASCII,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: 1024,
                    leaveOpen: true);

                string? requestLine =
                    await reader.ReadLineAsync(timeoutCts.Token);

                requestTarget = ParseRequestTarget(requestLine);

                // Читаем оставшиеся HTTP-заголовки.
                while (true)
                {
                    string? header =
                        await reader.ReadLineAsync(timeoutCts.Token);

                    if (string.IsNullOrEmpty(header))
                        break;
                }

                string html = """
                    <!DOCTYPE html>
                    <html lang="ru">
                    <head>
                        <meta charset="utf-8">
                        <title>TwichNarezki</title>
                    </head>
                    <body style="font-family:Arial;text-align:center;padding:50px">
                        <h2>Авторизация Twitch завершена</h2>
                        <p>Можно закрыть это окно и вернуться в TwichNarezki.</p>
                    </body>
                    </html>
                    """;

                byte[] body = Encoding.UTF8.GetBytes(html);

                string responseHeaders =
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: text/html; charset=utf-8\r\n" +
                    $"Content-Length: {body.Length}\r\n" +
                    "Connection: close\r\n\r\n";

                byte[] headers = Encoding.ASCII.GetBytes(responseHeaders);

                await stream.WriteAsync(headers, timeoutCts.Token);
                await stream.WriteAsync(body, timeoutCts.Token);
                await stream.FlushAsync(timeoutCts.Token);
            }

            if (string.IsNullOrWhiteSpace(requestTarget))
                throw new InvalidOperationException(
                    "Не удалось прочитать ответ авторизации Twitch.");

            var callbackUri = new Uri(
                new Uri(RedirectUri),
                requestTarget);

            var query = ParseQuery(callbackUri.Query);

            if (query.TryGetValue("error", out string? error))
            {
                throw new InvalidOperationException(
                    $"Twitch отклонил авторизацию: {error}");
            }

            if (!query.TryGetValue("state", out string? returnedState) ||
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(state),
                    Encoding.UTF8.GetBytes(returnedState)))
            {
                throw new InvalidOperationException(
                    "Проверка безопасности OAuth не пройдена.");
            }

            if (!query.TryGetValue("code", out string? code) ||
                string.IsNullOrWhiteSpace(code))
            {
                throw new InvalidOperationException(
                    "Twitch не вернул код авторизации.");
            }

            return await ExchangeCodeAsync(
                code,
                clientSecret,
                timeoutCts.Token);
        }
        catch (OperationCanceledException)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                "Время ожидания авторизации Twitch истекло.");
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task<TwitchOAuthResult> ExchangeCodeAsync(
        string code,
        string clientSecret,
        CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["client_secret"] = clientSecret,
            ["code"] = code,
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = RedirectUri
        };

        using var content = new FormUrlEncodedContent(values);

        using HttpResponseMessage response =
            await _httpClient.PostAsync(
                TokenUrl,
                content,
                cancellationToken);

        string responseText =
            await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Ошибка получения Twitch OAuth токена: " +
                $"{(int)response.StatusCode} {response.ReasonPhrase}. " +
                responseText);
        }

        using JsonDocument document =
            JsonDocument.Parse(responseText);

        JsonElement root = document.RootElement;

        return new TwitchOAuthResult
        {
            AccessToken = root.GetProperty("access_token").GetString() ?? "",
            RefreshToken = root.TryGetProperty(
                "refresh_token", out var refresh)
                ? refresh.GetString() ?? ""
                : "",
            ExpiresIn = root.TryGetProperty(
                "expires_in", out var expires)
                ? expires.GetInt32()
                : 0,
            TokenType = root.TryGetProperty(
                "token_type", out var type)
                ? type.GetString() ?? "bearer"
                : "bearer"
        };
    }

    private static string? ParseRequestTarget(string? requestLine)
    {
        if (string.IsNullOrWhiteSpace(requestLine))
            return null;

        string[] parts = requestLine.Split(
            ' ',
            StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length < 2 || parts[0] != "GET")
            return null;

        return parts[1];
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(query))
            return result;

        foreach (string part in query.TrimStart('?').Split('&'))
        {
            if (string.IsNullOrWhiteSpace(part))
                continue;

            string[] pair = part.Split('=', 2);

            string key = Uri.UnescapeDataString(
                pair[0].Replace("+", " "));

            string value = pair.Length > 1
                ? Uri.UnescapeDataString(pair[1].Replace("+", " "))
                : "";

            result[key] = value;
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _httpClient.Dispose();
    }
}
