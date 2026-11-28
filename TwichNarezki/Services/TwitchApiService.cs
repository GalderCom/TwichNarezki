
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace TwichNarezki.Services
{
    public class StreamerInfo : INotifyPropertyChanged
    {
        private bool _isLive;
        private bool _isSelected;
        private BitmapImage? _avatar;
        private string _categoryName = "";

        public string Login { get; set; } = "";
        public string CategoryName
        {
            get => _categoryName;
            set
            {
                if (_categoryName == value) return;
                _categoryName = value ?? "";
                OnPropertyChanged(nameof(CategoryName));
            }
        }
        public string DisplayName { get; set; } = "";

        public bool IsLive
        {
            get => _isLive;
            set
            {
                if (_isLive == value) return;
                _isLive = value;
                OnPropertyChanged(nameof(IsLive));
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged(nameof(IsSelected));
            }
        }

        public BitmapImage? Avatar
        {
            get => _avatar;
            set
            {
                _avatar = value;
                OnPropertyChanged(nameof(Avatar));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(
                this,
                new PropertyChangedEventArgs(propertyName));
        }
    }

    public sealed class TwitchApiService : IDisposable
    {
        private const string ClientId =
            "hpegih3m3g1qdvl3ufe17tjxs6fidu";

        private const string TokenUrl =
            "https://id.twitch.tv/oauth2/token";

        private const string ApiUrl =
            "https://api.twitch.tv/helix/";

        private readonly HttpClient _http = new();

        private string? _accessToken;
        private DateTime _tokenExpiresAt = DateTime.MinValue;

        private readonly SemaphoreSlim _tokenLock = new(1, 1);

        public async Task InitializeAsync(
      ObservableCollection<StreamerInfo> streamers,
      CancellationToken cancellationToken = default)
        {
            await EnsureTokenAsync(cancellationToken);

            foreach (var group in streamers.Chunk(100))
            {
                cancellationToken.ThrowIfCancellationRequested();

                string logins = string.Join(
                    "&",
                    group.Select(s =>
                        "login=" + Uri.EscapeDataString(s.Login)));

                using var response = await SendApiRequestAsync(
                    "users?" + logins,
                    cancellationToken);

                using var json = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(
                        cancellationToken),
                    cancellationToken: cancellationToken);

                if (!json.RootElement.TryGetProperty("data", out var data))
                    continue;

                var avatarTasks = new List<Task<(StreamerInfo Streamer, BitmapImage? Avatar)>>();

                using var semaphore = new SemaphoreSlim(6);

                foreach (var user in data.EnumerateArray())
                {
                    string login = user.GetProperty("login").GetString() ?? "";
                    string avatarUrl = user.GetProperty(
                        "profile_image_url").GetString() ?? "";
                    string displayName = user.GetProperty(
                        "display_name").GetString() ?? login;

                    var streamer = streamers.FirstOrDefault(
                        s => s.Login.Equals(
                            login,
                            StringComparison.OrdinalIgnoreCase));

                    if (streamer == null)
                        continue;

                    streamer.DisplayName = displayName;

                    avatarTasks.Add(Task.Run(async () =>
                    {
                        await semaphore.WaitAsync(cancellationToken);

                        try
                        {
                            BitmapImage? avatar = await LoadAvatarAsync(
                                avatarUrl,
                                cancellationToken);

                            return (streamer, avatar);
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    }, cancellationToken));
                }

                var results = await Task.WhenAll(avatarTasks);

                foreach (var result in results)
                {
                    result.Streamer.Avatar = result.Avatar;
                }
            }
        }

        public async Task RefreshLiveStatusesAsync(
            ObservableCollection<StreamerInfo> streamers,
            CancellationToken cancellationToken = default)
        {
            await EnsureTokenAsync(cancellationToken);

            var liveCategories = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var group in streamers.Chunk(100))
            {
                cancellationToken.ThrowIfCancellationRequested();

                string query = string.Join(
                    "&",
                    group.Select(s =>
                        "user_login=" +
                        Uri.EscapeDataString(s.Login)));

                using var response = await SendApiRequestAsync(
                    "streams?" + query,
                    cancellationToken);

                using var json = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(
                        cancellationToken),
                    cancellationToken: cancellationToken);

                if (!json.RootElement.TryGetProperty(
                    "data", out var data))
                    continue;

                foreach (var stream in data.EnumerateArray())
                {
                    string login = stream.GetProperty(
                        "user_login").GetString() ?? "";

                    string category = stream.TryGetProperty(
                        "game_name", out var gameName)
                            ? gameName.GetString() ?? ""
                            : "";

                    liveCategories[login] = category;
                }
            }

            // Канал отсутствует в ответе Twitch — он OFFLINE.
            foreach (var streamer in streamers)
            {
                streamer.IsLive = liveCategories.ContainsKey(streamer.Login);
                streamer.CategoryName = liveCategories.TryGetValue(
                    streamer.Login, out string? category)
                        ? category
                        : "";
            }
        }

        private async Task EnsureTokenAsync(
            CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) &&
                DateTime.UtcNow < _tokenExpiresAt)
                return;

            await _tokenLock.WaitAsync(cancellationToken);

            try
            {
                if (!string.IsNullOrWhiteSpace(_accessToken) &&
                    DateTime.UtcNow < _tokenExpiresAt)
                    return;

                // Секрет хранится в переменной среды Windows,
                // а не в исходном коде приложения.
                string? clientSecret =
                    Environment.GetEnvironmentVariable(
                        "TWITCH_CLIENT_SECRET",
                        EnvironmentVariableTarget.User);

                if (string.IsNullOrWhiteSpace(clientSecret))
                {
                    throw new InvalidOperationException(
                        "Не задан TWITCH_CLIENT_SECRET. " +
                        "Добавь Client Secret в переменные среды Windows.");
                }

                using var content = new FormUrlEncodedContent(
                    new Dictionary<string, string>
                    {
                        ["client_id"] = ClientId,
                        ["client_secret"] = clientSecret,
                        ["grant_type"] = "client_credentials"
                    });

                using var response = await _http.PostAsync(
                    TokenUrl,
                    content,
                    cancellationToken);

                response.EnsureSuccessStatusCode();

                using var json = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync(
                        cancellationToken));

                _accessToken = json.RootElement
                    .GetProperty("access_token").GetString();

                int expiresIn = json.RootElement
                    .GetProperty("expires_in").GetInt32();

                _tokenExpiresAt = DateTime.UtcNow.AddSeconds(
                    Math.Max(60, expiresIn - 300));
            }
            finally
            {
                _tokenLock.Release();
            }
        }

        private async Task<HttpResponseMessage> SendApiRequestAsync(
            string endpoint,
            CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                ApiUrl + endpoint);

            request.Headers.Add("Client-Id", ClientId);
            request.Headers.Authorization =
                new AuthenticationHeaderValue(
                    "Bearer",
                    _accessToken);

            var response = await _http.SendAsync(
                request,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                string error = await response.Content
                    .ReadAsStringAsync(cancellationToken);

                response.Dispose();

                throw new HttpRequestException(
                    $"Ошибка Twitch API: {(int)response.StatusCode}. {error}");
            }

            return response;
        }

        private async Task<BitmapImage?> LoadAvatarAsync(
            string url,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(url))
                return null;

            try
            {
                byte[] bytes = await _http.GetByteArrayAsync(
                    url,
                    cancellationToken);

                using var stream = new System.IO.MemoryStream(bytes);

                var image = new BitmapImage();

                image.BeginInit();
                image.CacheOption =
                    BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();

                return image;
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            _http.Dispose();
            _tokenLock.Dispose();
        }
    }
}
