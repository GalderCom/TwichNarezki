using LibVLCSharp.Shared;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using TwichNarezki.Services;



namespace TwichNarezki
{
    public partial class MainWindow : Window
    {


        // Twitch OAuth и EventSub
        private TwitchOAuthService? _twitchOAuth;
        private TwitchEventSubService? _eventSub;
        private CancellationTokenSource? _eventSubCancellation;
        private Task? _eventSubTask;
        private string? _userAccessToken;
        private string? _twitchAccountLogin;
        private static readonly HttpClient _twitchValidationHttp = new();

        // Разметка записи
        private readonly RecordingTimelineService _timeline = new();

        private bool _isLive;
        private string? _selectedChannel;
        private string? _connectedChannel;

        private bool _isRecording;
        private bool _isPaused;
        private const string StreamlinkPath =
            @"C:\Program Files\Streamlink\bin\streamlink.exe";

        private const string StreamlinkPythonPath =
            @"C:\Program Files\Streamlink\Python\python.exe";

        private const int StreamPort = 8901;

        private LibVLC? _libVLC;
        private LibVLCSharp.Shared.MediaPlayer? _mediaPlayer;
        private Media? _currentMedia;

        private readonly RecorderService _recorder = new();
        private Process? _streamlinkServer;

        private readonly DispatcherTimer _recordingTimer = new();
        private readonly DispatcherTimer _indicatorTimer = new();
        private readonly DispatcherTimer _twitchTimer = new();

        private readonly Stopwatch _recordingStopwatch = new();

        private readonly StringBuilder _streamlinkLog = new();
        private readonly object _logLock = new();

        private Task _startupCleanupTask = Task.CompletedTask;

        // Twitch
        private readonly ObservableCollection<StreamerInfo> _streamers = new();
        private TwitchApiService? _twitchApi;
        private CancellationTokenSource? _twitchCancellation;
        private bool _isRefreshingTwitch;

        private bool _isClosing;
        private bool _allowClose;
        private bool _indicatorVisible;
        private bool _isInitialized;
        private string? _selectedRecordingPath;
        private RecordingTimelineEditorView? _timelineEditor;
        private bool _isSwitchingChannel;
        private readonly SegmentedRecordingService _segmentedRecorder = new();
        public MainWindow()
        {
            InitializeComponent();

            StreamerCardsList.ItemsSource = _streamers;

            _recordingTimer.Interval = TimeSpan.FromSeconds(1);
            _recordingTimer.Tick += (_, _) =>
            {
                RecordingTimer.Text =
                    _recordingStopwatch.Elapsed.ToString(@"hh\:mm\:ss");
            };

            _indicatorTimer.Interval = TimeSpan.FromMilliseconds(600);
            _indicatorTimer.Tick += (_, _) =>
            {
                _indicatorVisible = !_indicatorVisible;
                RecordIndicator.Opacity = _indicatorVisible ? 1 : 0.25;
            };

            // Проверка Twitch каждые 60 секунд.
            _twitchTimer.Interval = TimeSpan.FromSeconds(60);
            _twitchTimer.Tick += TwitchTimer_Tick;

            Loaded += MainWindow_Loaded;
        }

        // ==========================================
        // INITIALIZATION
        // ==========================================


        private async void MainWindow_Loaded(
     object sender, RoutedEventArgs e)
        {
            try
            {
                // Инициализация VLC
                Core.Initialize();

                _libVLC = new LibVLC("--no-video-title-show");

                _mediaPlayer = new LibVLCSharp.Shared.MediaPlayer(_libVLC)
                {
                    Volume = 100,
                    Mute = false
                };

                LiveVideo.MediaPlayer = _mediaPlayer;

                // Событие запуска воспроизведения
                _mediaPlayer.Playing += (_, _) =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_isClosing)
                            return;

                        _isPaused = false;
                        PauseIcon.Text = "Ⅱ";
                        PauseButton.ToolTip = "Пауза";

                        OfflineMessage.Visibility = Visibility.Collapsed;

                        SetLiveState(true, "LIVE");
                        RecordingInfo.Text = "Трансляция воспроизводится";
                    }));
                };

                // Загружаем стримеров
                LoadStreamers();

                // Обновляем список записей
                RefreshRecordings();

                // Первоначальный статус
                SetLiveState(false, "ВЫБЕРИ КАНАЛ");
                UpdateStreamCategory();

                // Очистка старых процессов
                _startupCleanupTask = Task.Run(
                    CleanupOrphanedStreamlinkProcesses);

                // Разрешаем выбор каналов
                _isInitialized = true;

                // Восстанавливаем сохранённую авторизацию Twitch при запуске.
                await RestoreTwitchAuthorizationAsync();

                // Загружаем данные Twitch и LIVE-статусы
                await InitializeTwitchAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Ошибка запуска приложения:\n\n{ex}",
                    "Ошибка",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }



        private async void ConnectTwitch_Click(
            object sender,
            RoutedEventArgs e)
        {
            ConnectTwitchButton.IsEnabled = false;

            try
            {
                _twitchOAuth ??= new TwitchOAuthService();

                EventSubStatusText.Text = "Ожидание авторизации Twitch...";

                TwitchOAuthResult result =
                    await _twitchOAuth.AuthorizeAsync();

                if (string.IsNullOrWhiteSpace(result.AccessToken))
                    throw new InvalidOperationException("Twitch не вернул токен доступа.");

                _userAccessToken = result.AccessToken;

                // Проверяем токен через официальный Twitch endpoint и получаем логин аккаунта.
                TwitchTokenInfo account = await ValidateTwitchTokenAsync(_userAccessToken);

                _twitchAccountLogin = account.Login;
                SaveTwitchToken(_userAccessToken);

                SetTwitchConnectedUi(true, _twitchAccountLogin);

                EventSubStatusText.Text = "Twitch авторизован";

                MessageBox.Show(
                    $"Вы успешно подключились к Twitch как {_twitchAccountLogin}.",
                    "Twitch",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);

                if (!string.IsNullOrWhiteSpace(_connectedChannel))
                {
                    await StartEventSubForChannelAsync(_connectedChannel);
                }
                else
                {
                    EventSubStatusText.Text =
                        $"Twitch подключён: {_twitchAccountLogin}. Выбери канал.";
                }
            }
            catch (Exception ex)
            {
                _userAccessToken = null;
                _twitchAccountLogin = null;
                SetTwitchConnectedUi(false);
                EventSubStatusText.Text = "Ошибка авторизации";

                MessageBox.Show(
                    $"Не удалось авторизоваться в Twitch:\n\n{ex.Message}",
                    "Ошибка Twitch",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                if (!_isClosing)
                    ConnectTwitchButton.IsEnabled = true;
            }
        }

        private sealed class TwitchTokenInfo
        {
            public string Login { get; set; } = "";
            public int ExpiresIn { get; set; }
        }

        private async Task RestoreTwitchAuthorizationAsync()
        {
            try
            {
                string? savedToken = LoadTwitchToken();
                if (string.IsNullOrWhiteSpace(savedToken))
                {
                    SetTwitchConnectedUi(false);
                    return;
                }

                TwitchTokenInfo account = await ValidateTwitchTokenAsync(savedToken);

                if (_isClosing)
                    return;

                _userAccessToken = savedToken;
                _twitchAccountLogin = account.Login;
                SetTwitchConnectedUi(true, _twitchAccountLogin);

                EventSubStatusText.Text =
                    $"Twitch подключён: {_twitchAccountLogin}";
            }
            catch (Exception ex) when (
                ex is HttpRequestException ||
                ex is TaskCanceledException)
            {
                // При временной сетевой ошибке не удаляем сохранённый токен.
                Debug.WriteLine("Не удалось проверить сохранённый Twitch-токен: " + ex.Message);
                EventSubStatusText.Text = "Не удалось проверить подключение Twitch";
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Сохранённая авторизация Twitch недействительна: " + ex.Message);
                DeleteTwitchToken();
                _userAccessToken = null;
                _twitchAccountLogin = null;
                SetTwitchConnectedUi(false);
                EventSubStatusText.Text = "Требуется повторное подключение Twitch";
            }
        }

        private async Task<TwitchTokenInfo> ValidateTwitchTokenAsync(string accessToken)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                "https://id.twitch.tv/oauth2/validate");

            request.Headers.TryAddWithoutValidation(
                "Authorization",
                "OAuth " + accessToken);

            using HttpResponseMessage response =
                await _twitchValidationHttp.SendAsync(request);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                throw new UnauthorizedAccessException("Срок действия Twitch-токена истёк. Подключи Twitch заново.");

            response.EnsureSuccessStatusCode();

            await using Stream responseStream =
                await response.Content.ReadAsStreamAsync();

            using JsonDocument document =
                await JsonDocument.ParseAsync(responseStream);

            JsonElement root = document.RootElement;

            string login = root.TryGetProperty("login", out JsonElement loginElement)
                ? loginElement.GetString() ?? ""
                : "";

            int expiresIn = root.TryGetProperty("expires_in", out JsonElement expiresElement)
                ? expiresElement.GetInt32()
                : 0;

            if (string.IsNullOrWhiteSpace(login))
                throw new InvalidOperationException("Twitch не вернул имя авторизованного аккаунта.");

            return new TwitchTokenInfo
            {
                Login = login,
                ExpiresIn = expiresIn
            };
        }

        private void SetTwitchConnectedUi(bool connected, string? login = null)
        {
            if (ConnectTwitchButton.Content is TextBlock buttonText)
            {
                buttonText.Text = connected && !string.IsNullOrWhiteSpace(login)
                    ? $"✓  Подключено: {login}"
                    : "🔗  Подключить Twitch";
            }

            ConnectTwitchButton.Background = connected
                ? new SolidColorBrush(Color.FromRgb(43, 150, 100))
                : new SolidColorBrush(Color.FromRgb(112, 87, 217));

            EventSubStatusText.Text = connected
                ? $"Twitch подключён: {login}"
                : "Twitch не авторизован";
        }

        private static string GetTwitchTokenPath()
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TwichNarezki");

            Directory.CreateDirectory(directory);
            return Path.Combine(directory, "twitch.token");
        }

        private static void SaveTwitchToken(string token)
        {
            byte[] encrypted = WindowsDpapi.Protect(Encoding.UTF8.GetBytes(token));
            File.WriteAllBytes(GetTwitchTokenPath(), encrypted);
        }

        private static string? LoadTwitchToken()
        {
            string path = GetTwitchTokenPath();
            if (!File.Exists(path))
                return null;

            byte[] encrypted = File.ReadAllBytes(path);
            byte[] decrypted = WindowsDpapi.Unprotect(encrypted);
            return Encoding.UTF8.GetString(decrypted);
        }

        private static void DeleteTwitchToken()
        {
            string path = GetTwitchTokenPath();
            if (File.Exists(path))
                File.Delete(path);
        }


        private async Task StartEventSubForChannelAsync(string channel)
        {
            if (_isClosing ||
                string.IsNullOrWhiteSpace(_userAccessToken))
                return;

            await StopEventSubAsync();

            try
            {
                var service = new TwitchEventSubService();

                _eventSub = service;

                service.StatusChanged += message =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_isClosing)
                            return;

                        EventSubStatusText.Text = message;
                    }));
                };

                service.ChannelUpdated += (_, update) =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_isClosing)
                            return;

                        // Обновляем категорию под видео, если изменился текущий канал.
                        if (string.Equals(
                            update.ChannelLogin,
                            _connectedChannel,
                            StringComparison.OrdinalIgnoreCase))
                        {
                            var currentStreamer = _streamers.FirstOrDefault(s =>
                                s.Login.Equals(update.ChannelLogin, StringComparison.OrdinalIgnoreCase));

                            if (currentStreamer != null)
                                currentStreamer.CategoryName = update.CategoryName;

                            UpdateStreamCategory(update.ChannelLogin, update.CategoryName);
                        }

                        // Разметку меняем только для того канала, который сейчас записывается.
                        if (_isRecording &&
                            string.Equals(
                                update.ChannelLogin,
                                _connectedChannel,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            _timeline.AddChannelUpdate(update);
                        }

                        Debug.WriteLine(
                            $"Twitch update: {update.CategoryName}, " +
                            $"{update.Title}");
                    }));
                };

                _eventSubCancellation = new CancellationTokenSource();

                CancellationToken token =
                    _eventSubCancellation.Token;

                // EventSub работает в фоне, не блокируя интерфейс.
                _eventSubTask = Task.Run(async () =>
                {
                    try
                    {
                        await service.StartAsync(
                            channel,
                            _userAccessToken!,
                            token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Нормальное завершение.
                    }
                    catch (Exception ex)
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (!_isClosing)
                            {
                                EventSubStatusText.Text =
                                    "Ошибка EventSub: " + ex.Message;
                            }
                        }));
                    }
                });
            }
            catch (Exception ex)
            {
                EventSubStatusText.Text =
                    "Не удалось запустить EventSub: " + ex.Message;
            }
        }

        private async Task StopEventSubAsync()
        {
            _eventSubCancellation?.Cancel();

            if (_eventSub != null)
            {
                await _eventSub.StopAsync();
            }

            if (_eventSubTask != null)
            {
                try
                {
                    await _eventSubTask.WaitAsync(
                        TimeSpan.FromSeconds(4));
                }
                catch (TimeoutException)
                {
                    Debug.WriteLine("EventSub не завершился вовремя.");
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(
                        "Ошибка завершения EventSub: " + ex.Message);
                }
            }

            _eventSub?.Dispose();
            _eventSub = null;

            _eventSubCancellation?.Dispose();
            _eventSubCancellation = null;

            _eventSubTask = null;
        }

        // ==========================================
        // STREAMER LIST
        // ==========================================

        private sealed class StreamersFile
        {
            public List<StreamerConfig> Streamers { get; set; } = new();
        }

        private sealed class StreamerConfig
        {
            public string Login { get; set; } = "";
            public string DisplayName { get; set; } = "";
            public string Region { get; set; } = "";
        }

        private void LoadStreamers()
        {
            try
            {
                string filePath = Path.Combine(
                    AppContext.BaseDirectory,
                    "Resources",
                    "streamers.json");

                /* MessageBox.Show(
                     $"Приложение загружает список отсюда:\n\n{filePath}",
                     "Путь к списку стримеров");*/

                if (!File.Exists(filePath))
                {
                    MessageBox.Show(
                        $"Файл не найден:\n{filePath}",
                        "Ошибка",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);

                    return;
                }

                string json = File.ReadAllText(filePath);

                StreamersFile? file =
                    JsonSerializer.Deserialize<StreamersFile>(
                        json,
                        new JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true
                        });

                List<StreamerConfig> configs = file?.Streamers ?? new();

                if (configs.Count == 0)
                {
                    MessageBox.Show(
                        "В streamers.json нет ни одного стримера.",
                        "Пустой список",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);

                    return;
                }

                _streamers.Clear();
                ChannelComboBox.Items.Clear();

                foreach (var config in configs)
                {
                    string login = config.Login.Trim();

                    if (string.IsNullOrWhiteSpace(login))
                        continue;

                    if (_streamers.Any(s =>
                        s.Login.Equals(
                            login,
                            StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var streamer = new StreamerInfo
                    {
                        Login = login,
                        DisplayName = string.IsNullOrWhiteSpace(config.DisplayName)
                            ? login
                            : config.DisplayName.Trim(),
                        IsLive = false,
                        IsSelected = false
                    };

                    _streamers.Add(streamer);

                    ChannelComboBox.Items.Add(new ComboBoxItem
                    {
                        Content = streamer.DisplayName,
                        Tag = streamer.Login
                    });
                }

                Debug.WriteLine(
                    $"Загружено стримеров: {_streamers.Count}");

                /*  MessageBox.Show(
                      $"Успешно загружено стримеров: {_streamers.Count}",
                      "Список стримеров");*/
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Не удалось загрузить streamers.json:\n\n{ex}",
                    "Ошибка списка стримеров",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        // ==========================================
        // TWITCH API
        // ==========================================

        private async Task InitializeTwitchAsync()
        {
            if (_isClosing || _streamers.Count == 0)
                return;

            try
            {
                _twitchCancellation?.Dispose();
                _twitchCancellation = new CancellationTokenSource();

                _twitchApi?.Dispose();
                _twitchApi = new TwitchApiService();

                RecordingInfo.Text = "Загрузка данных Twitch...";

                // Загружаем настоящие аватарки.
                await _twitchApi.InitializeAsync(
                    _streamers,
                    _twitchCancellation.Token);

                if (_isClosing)
                    return;

                // Первая проверка LIVE сразу после запуска.
                await RefreshTwitchStatusesAsync();


                // Автоматически выбираем первого стримера, который сейчас в эфире.
                var firstLiveStreamer = _streamers.FirstOrDefault(s => s.IsLive);

                if (firstLiveStreamer != null)
                {
                    _selectedChannel = firstLiveStreamer.Login;

                    // Выбираем его в ComboBox.
                    for (int i = 0; i < ChannelComboBox.Items.Count; i++)
                    {
                        if (ChannelComboBox.Items[i] is ComboBoxItem item &&
                            string.Equals(
                                item.Tag?.ToString(),
                                firstLiveStreamer.Login,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            ChannelComboBox.SelectedIndex = i;
                            break;
                        }
                    }

                    // Обновляем выделение карточки.
                    UpdateStreamerCards();

                    // Подключаем трансляцию.
                    await ChangeChannelAsync(firstLiveStreamer.Login);
                }
                else
                {
                    RecordingInfo.Text = "Сейчас никто из списка не ведёт трансляцию";
                }

                if (_isClosing)
                    return;

                // Дальше проверяем каждые 60 секунд.
                _twitchTimer.Start();

                RecordingInfo.Text =
                    "Нажми на карточку стримера для подключения";
            }
            catch (OperationCanceledException)
            {
                // Нормально при закрытии окна.
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    $"Ошибка инициализации Twitch: {ex}");

                if (!_isClosing)
                {
                    RecordingInfo.Text =
                        "Twitch API недоступен. Проверь Client Secret.";

                    // Не закрываем приложение:
                    // VLC и Streamlink продолжают работать.
                }
            }
        }

        private async void TwitchTimer_Tick(
            object? sender, EventArgs e)
        {
            await RefreshTwitchStatusesAsync();
        }

        private async Task RefreshTwitchStatusesAsync()
        {
            if (_isClosing ||
                _isRefreshingTwitch ||
                _twitchApi == null ||
                _twitchCancellation == null)
            {
                return;
            }

            _isRefreshingTwitch = true;

            try
            {
                await _twitchApi.RefreshLiveStatusesAsync(
                    _streamers,
                    _twitchCancellation.Token);

                if (!string.IsNullOrWhiteSpace(_connectedChannel))
                    UpdateStreamCategory(_connectedChannel);

                Debug.WriteLine(
                    $"Статусы Twitch обновлены: {DateTime.Now:T}");
            }
            catch (OperationCanceledException)
            {
                // Запрос отменён при закрытии окна.
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    $"Ошибка обновления статусов Twitch: {ex.Message}");
            }
            finally
            {
                _isRefreshingTwitch = false;
            }
        }

        private void UpdateStreamCategory(string? channel = null, string? category = null)
        {
            if (StreamCategoryButton == null)
                return;

            string? targetChannel = channel ?? _connectedChannel;

            if (string.IsNullOrWhiteSpace(targetChannel))
            {
                StreamCategoryButton.Visibility = Visibility.Collapsed;
                return;
            }

            var streamer = _streamers.FirstOrDefault(s =>
                s.Login.Equals(targetChannel, StringComparison.OrdinalIgnoreCase));

            string categoryName = category ??
                streamer?.CategoryName ??
                "";

            if (string.IsNullOrWhiteSpace(categoryName))
                categoryName = "Без категории";

            StreamCategoryButton.Content = categoryName;
            StreamCategoryButton.Visibility = Visibility.Visible;
        }

        // ==========================================
        // STREAMER CARDS
        // ==========================================

        private async void StreamerCard_Click(
            object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag == null)
                return;

            if (!_isInitialized ||
                _isRecording ||
                _isSwitchingChannel ||
                _isClosing)
            {
                return;
            }

            string channel = button.Tag.ToString()!;

            int selectedIndex = -1;

            for (int i = 0; i < ChannelComboBox.Items.Count; i++)
            {
                if (ChannelComboBox.Items[i] is ComboBoxItem item &&
                    string.Equals(
                        item.Tag?.ToString(),
                        channel,
                        StringComparison.OrdinalIgnoreCase))
                {
                    selectedIndex = i;
                    break;
                }
            }

            if (selectedIndex < 0)
                return;

            ChannelComboBox.SelectedIndex = selectedIndex;

            _selectedChannel = channel;
            UpdateStreamerCards();

            if (_connectedChannel == channel && _isLive)
            {
                RecordingInfo.Text = "Этот канал уже подключён";
                return;
            }

            await ChangeChannelAsync(channel);
        }

        private void UpdateStreamerCards()
        {
            if (StreamerCardsList == null)
                return;

            foreach (var streamer in StreamerCardsList.Items)
            {
                if (streamer is StreamerInfo info)
                {
                    info.IsSelected = string.Equals(
                        info.Login,
                        _selectedChannel,
                        StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        // ==========================================
        // CHANNEL SELECTION
        // ==========================================

        private string? GetSelectedChannel()
        {
            if (ChannelComboBox.SelectedItem is ComboBoxItem item)
                return item.Tag?.ToString();

            return null;
        }

        private void ChannelComboBox_SelectionChanged(
            object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitialized || _isClosing)
                return;

            _selectedChannel = GetSelectedChannel();

            UpdateStreamerCards();

            if (!string.IsNullOrWhiteSpace(_selectedChannel))
            {
                var streamer = _streamers.FirstOrDefault(s =>
                    s.Login.Equals(
                        _selectedChannel,
                        StringComparison.OrdinalIgnoreCase));

                string displayName =
                    streamer?.DisplayName ?? _selectedChannel;

                if (_connectedChannel == null)
                    StreamerName.Text = displayName;
                else if (!string.Equals(
                    _connectedChannel,
                    _selectedChannel,
                    StringComparison.OrdinalIgnoreCase))
                    StreamerName.Text =
                        $"{displayName} (не подключён)";
            }
            else
            {
                StreamerName.Text = "Канал не выбран";
            }
        }

        // ==========================================
        // CHANGE CHANNEL
        // ==========================================

        private async Task ChangeChannelAsync(string channel)
        {
            if (_isSwitchingChannel || _isRecording || _isClosing)
                return;

            if (string.Equals(
                _connectedChannel,
                channel,
                StringComparison.OrdinalIgnoreCase) && _isLive)
                return;

            _isPaused = false;
            PauseIcon.Text = "Ⅱ";
            PauseButton.ToolTip = "Пауза";

            _isSwitchingChannel = true;




            ChannelComboBox.IsEnabled = false;
            StartButton.IsEnabled = false;

            _selectedChannel = channel;
            _connectedChannel = null;

            UpdateStreamerCards();

            var streamer = _streamers.FirstOrDefault(s =>
                s.Login.Equals(
                    channel,
                    StringComparison.OrdinalIgnoreCase));

            StreamerName.Text = streamer?.DisplayName ?? channel;
            UpdateStreamCategory(channel);

            try
            {
                // Дожидаемся первоначальной очистки старых процессов.
                await _startupCleanupTask;

                if (_isClosing)
                    return;

                // Останавливаем предыдущую трансляцию.
                _mediaPlayer?.Stop();

                _currentMedia?.Dispose();
                _currentMedia = null;

                await StopStreamServerAsync();

                if (_isClosing)
                    return;

                // ПРОВЕРКА СТАТУСА TWITCH ДО ЗАПУСКА STREAMLINK.
                if (streamer == null || !streamer.IsLive)
                {
                    _connectedChannel = null;
                    UpdateStreamCategory();

                    SetLiveState(false, "НЕ В СЕТИ");

                    OfflineMessage.Visibility = Visibility.Visible;

                    StatusText.Text = "СТРИМЕР НЕ В СЕТИ";
                    RecordingInfo.Text =
                        $"{streamer?.DisplayName ?? channel} сейчас не ведёт трансляцию.";

                    StartButton.IsEnabled = false;

                    Debug.WriteLine(
                        $"Канал {channel} не в эфире. Streamlink не запускается.");

                    return;
                }

                // Стример в эфире — скрываем сообщение и подключаемся.
                OfflineMessage.Visibility = Visibility.Collapsed;

                SetLiveState(false, "ПОДКЛЮЧЕНИЕ");

                RecordingInfo.Text = $"Подключение к {channel}...";

                // Streamlink запускается только для LIVE-канала.
                await StartChannelStreamAsync(channel);

                // Подписываемся на изменения категории Twitch.
                if (!string.IsNullOrWhiteSpace(_userAccessToken))
                {
                    await StartEventSubForChannelAsync(channel);
                }
            }
            catch (Exception ex)
            {
                SetLiveState(false, "ОШИБКА");

                OfflineMessage.Visibility = Visibility.Collapsed;

                RecordingInfo.Text = "Не удалось подключить канал";

                _connectedChannel = null;

                await StopStreamServerAsync();

                if (!_isClosing)
                {
                    MessageBox.Show(
                        $"Не удалось подключиться к {channel}.\n\n{ex.Message}",
                        "Ошибка подключения",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
            finally
            {
                _isSwitchingChannel = false;

                if (!_isClosing)
                {
                    ChannelComboBox.IsEnabled = true;

                    StartButton.IsEnabled =
                        _isLive && !_isRecording;
                }
            }
        }

        // ==========================================
        // AUTOMATIC STREAMLINK CLEANUP
        // ==========================================

        private void CleanupOrphanedStreamlinkProcesses()
        {
            try
            {
                string pythonPath =
                    StreamlinkPythonPath.Replace("'", "''");

                string streamlinkPath =
                    StreamlinkPath.Replace("'", "''");

                string script = $@"
$ErrorActionPreference = 'Stop'

$pythonPath = '{pythonPath}'
$streamlinkPath = '{streamlinkPath}'

Get-CimInstance Win32_Process |
Where-Object {{
    $_.ExecutablePath -and
    (
        $_.ExecutablePath -ieq $pythonPath -or
        $_.ExecutablePath -ieq $streamlinkPath
    ) -and
    $_.CommandLine -and
    $_.CommandLine -match [regex]::Escape($streamlinkPath) -and
    $_.CommandLine -match '--player-external-http-port\s+{StreamPort}(\s|$)'
}} |
ForEach-Object {{
    $_.ProcessId
}}
";

                string encodedCommand = Convert.ToBase64String(
                    Encoding.Unicode.GetBytes(script));

                var startInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                startInfo.ArgumentList.Add("-NoProfile");
                startInfo.ArgumentList.Add("-NonInteractive");
                startInfo.ArgumentList.Add("-ExecutionPolicy");
                startInfo.ArgumentList.Add("Bypass");
                startInfo.ArgumentList.Add("-EncodedCommand");
                startInfo.ArgumentList.Add(encodedCommand);

                using var powershell = Process.Start(startInfo);

                if (powershell == null)
                {
                    Debug.WriteLine(
                        "Не удалось запустить PowerShell для очистки Streamlink.");
                    return;
                }

                Task<string> outputTask =
                    powershell.StandardOutput.ReadToEndAsync();

                Task<string> errorTask =
                    powershell.StandardError.ReadToEndAsync();

                if (!powershell.WaitForExit(10000))
                {
                    try
                    {
                        powershell.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                    }

                    Debug.WriteLine(
                        "Превышено время ожидания очистки Streamlink.");
                    return;
                }

                Task.WaitAll(outputTask, errorTask);

                string output = outputTask.Result;
                string error = errorTask.Result;

                if (!string.IsNullOrWhiteSpace(error))
                    Debug.WriteLine("Streamlink cleanup: " + error);

                foreach (string line in output.Split(
                    new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!int.TryParse(line.Trim(), out int processId))
                        continue;

                    try
                    {
                        using Process process =
                            Process.GetProcessById(processId);

                        if (process.HasExited)
                            continue;

                        Debug.WriteLine(
                            $"Завершаем старый Streamlink PID: {processId}");

                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(3000);
                    }
                    catch (ArgumentException)
                    {
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    catch (System.ComponentModel.Win32Exception ex)
                    {
                        Debug.WriteLine(
                            $"Не удалось завершить PID {processId}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    $"Ошибка автоматической очистки Streamlink: {ex.Message}");
            }
        }

        // ==========================================
        // STREAMLINK
        // ==========================================

        private async Task StartChannelStreamAsync(string channel)
        {
            if (_isClosing)
                return;

            await WaitForPortReleaseAsync();

            lock (_logLock)
                _streamlinkLog.Clear();

            StartStreamServer(channel);

            await WaitForStreamServerAsync();

            if (_isClosing)
                return;

            if (_mediaPlayer == null || _libVLC == null)
                throw new Exception("Видеоплеер VLC не инициализирован.");

            _currentMedia?.Dispose();

            _currentMedia = new Media(
                _libVLC,
                $"http://127.0.0.1:{StreamPort}/",
                FromType.FromLocation);

            _currentMedia.AddOption(":network-caching=500");
            _currentMedia.AddOption(":live-caching=500");

            bool started = _mediaPlayer.Play(_currentMedia);

            if (!started)
                throw new Exception("VLC отказался запускать воспроизведение.");

            _connectedChannel = channel;

            RecordingInfo.Text =
                $"Получение видеопотока {channel}...";
        }


        private void StartStreamServer(string channel)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = StreamlinkPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            startInfo.ArgumentList.Add("--loglevel");
            startInfo.ArgumentList.Add("info");

            // HTTP-сервер для VLC.
            startInfo.ArgumentList.Add("--player-external-http");
            startInfo.ArgumentList.Add("--player-external-http-interface");
            startInfo.ArgumentList.Add("127.0.0.1");
            startInfo.ArgumentList.Add("--player-external-http-port");
            startInfo.ArgumentList.Add(StreamPort.ToString());

            // Twitch-канал.
            startInfo.ArgumentList.Add(
                $"https://www.twitch.tv/{channel}");

            // Качество только для просмотра VLC.
            startInfo.ArgumentList.Add("best");

            var process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null)
                    return;

                lock (_logLock)
                    _streamlinkLog.AppendLine(e.Data);
            };

            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null)
                    return;

                lock (_logLock)
                    _streamlinkLog.AppendLine(e.Data);
            };

            if (!process.Start())
            {
                process.Dispose();
                throw new Exception("Не удалось запустить Streamlink.");
            }

            _streamlinkServer = process;

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }


        private async Task WaitForStreamServerAsync()
        {
            for (int i = 0; i < 60; i++)
            {
                if (_isClosing)
                    return;

                if (_streamlinkServer == null)
                    throw new Exception("Процесс Streamlink не запущен.");

                if (_streamlinkServer.HasExited)
                {
                    string log;

                    lock (_logLock)
                        log = _streamlinkLog.ToString();

                    throw new Exception(
                        $"Streamlink завершился с кодом " +
                        $"{_streamlinkServer.ExitCode}.\n\n{log}");
                }

                try
                {
                    using var client = new TcpClient();

                    await client.ConnectAsync(
                        IPAddress.Loopback,
                        StreamPort)
                        .WaitAsync(TimeSpan.FromMilliseconds(700));

                    if (client.Connected)
                        return;
                }
                catch (SocketException)
                {
                }
                catch (TimeoutException)
                {
                }

                await Task.Delay(300);
            }

            string errorLog;

            lock (_logLock)
                errorLog = _streamlinkLog.ToString();

            throw new Exception(
                $"Streamlink не открыл порт {StreamPort} за 18 секунд.\n\n" +
                errorLog);
        }

        // ==========================================
        // PORT CHECK
        // ==========================================

        private bool IsPortAvailable()
        {
            TcpListener? listener = null;

            try
            {
                listener = new TcpListener(
                    IPAddress.Loopback,
                    StreamPort);

                listener.Start();
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
            finally
            {
                listener?.Stop();
            }
        }

        private async Task WaitForPortReleaseAsync()
        {
            for (int i = 0; i < 50; i++)
            {
                if (_isClosing)
                    return;

                if (IsPortAvailable())
                    return;

                await Task.Delay(200);
            }

            throw new Exception(
                $"Порт {StreamPort} всё ещё занят. " +
                "Не удалось автоматически освободить его.");
        }

        // ==========================================
        // STOP STREAMLINK
        // ==========================================

        private async Task StopStreamServerAsync()
        {
            Process? process = _streamlinkServer;
            _streamlinkServer = null;

            if (process == null)
                return;

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);

                    try
                    {
                        await process.WaitForExitAsync()
                            .WaitAsync(TimeSpan.FromSeconds(4));
                    }
                    catch (TimeoutException)
                    {
                        Debug.WriteLine(
                            "Streamlink не завершился за 4 секунды.");

                        try
                        {
                            if (!process.HasExited)
                                process.Kill(entireProcessTree: true);
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Debug.WriteLine(
                    $"Не удалось завершить Streamlink: {ex.Message}");
            }
            finally
            {
                process.Dispose();
            }
        }

        // ==========================================
        // VIDEO
        // ==========================================

        private void LiveVideo_SizeChanged(
            object sender, SizeChangedEventArgs e)
        {
            ApplyVideoCrop();
        }

        private void ApplyVideoCrop()
        {
            if (_mediaPlayer == null) return;

            // Сбрасываем настройки, чтобы Viewbox сам всё отмасштабировал
            _mediaPlayer.AspectRatio = null;
            _mediaPlayer.CropGeometry = null;
        }
        // ==========================================
        // VOLUME
        // ==========================================

        private void VolumeButton_Click(object sender, RoutedEventArgs e)
        {
            VolumePanel.Visibility =
                VolumePanel.Visibility == Visibility.Visible
                    ? Visibility.Collapsed
                    : Visibility.Visible;
        }

        private void VolumeSlider_ValueChanged(
     object sender,
     RoutedPropertyChangedEventArgs<double> e)
        {
            int volume = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);

            if (_mediaPlayer != null)
            {
                _mediaPlayer.Volume = volume;
                _mediaPlayer.Mute = volume == 0;
            }

            if (VolumePercent != null)
                VolumePercent.Text = $"{volume}%";

            if (VolumeIcon != null)
            {
                VolumeIcon.Text = volume == 0
                    ? "🔇"
                    : volume < 50 ? "🔉" : "🔊";
            }
        }

        private async void PauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (_mediaPlayer == null || !_isLive || _isClosing)
                return;

            if (!_isPaused)
            {
                // Ставим воспроизведение на паузу.
                _mediaPlayer.SetPause(true);

                _isPaused = true;
                PauseIcon.Text = "▶";
                PauseButton.ToolTip = "Продолжить";
            }
            else
            {
                try
                {
                    PauseButton.IsEnabled = false;

                    RecordingInfo.Text = "Подключение к текущему эфиру...";

                    // Открываем поток заново, но не перезапускаем Streamlink.
                    await RestartVlcPlaybackAsync();

                    _isPaused = false;
                    PauseIcon.Text = "Ⅱ";
                    PauseButton.ToolTip = "Пауза";
                }
                catch (Exception ex)
                {
                    RecordingInfo.Text =
                        $"Ошибка возобновления: {ex.Message}";
                }
                finally
                {
                    PauseButton.IsEnabled = true;
                }
            }
        }

        private async Task RestartVlcPlaybackAsync()
        {
            if (_isClosing || _mediaPlayer == null || _libVLC == null)
                return;

            // Останавливаем только VLC, Streamlink продолжает работать.
            _mediaPlayer.Stop();

            _currentMedia?.Dispose();

            _currentMedia = new Media(
                _libVLC,
                $"http://127.0.0.1:{StreamPort}/",
                FromType.FromLocation);

            _currentMedia.AddOption(":network-caching=1000");
            _currentMedia.AddOption(":live-caching=1000");

            bool started = _mediaPlayer.Play(_currentMedia);

            if (!started)
                throw new Exception("Не удалось повторно подключиться к эфиру.");

            // Даём VLC время начать воспроизведение.
            await Task.Delay(500);

            if (_isClosing)
                return;
        }


        // ==========================================
        // RECORDINGS LIST
        // ==========================================

        // Снимает кадр, пока трансляция ещё воспроизводится.
        // Временный файл затем привязывается к готовой MP4-записи.
        private string? CaptureRecordingThumbnail()
        {
            try
            {
                if (_mediaPlayer == null)
                    return null;

                string tempPath = Path.Combine(
                    Path.GetTempPath(),
                    $"TwichNarezki_{Guid.NewGuid():N}.jpg");

                bool saved = _mediaPlayer.TakeSnapshot(0, tempPath, 640, 360);
                if (!saved)
                {
                    Debug.WriteLine("VLC не смог сделать снимок трансляции.");
                    return null;
                }

                return tempPath;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Не удалось сделать снимок трансляции: " + ex.Message);
                return null;
            }
        }

        // Сохраняет кадр рядом с MP4 под тем же именем и расширением .jpg.
        private void AttachRecordingThumbnail(string videoPath, string? tempThumbnailPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(tempThumbnailPath) ||
                    !File.Exists(tempThumbnailPath))
                    return;

                string thumbnailPath = Path.ChangeExtension(videoPath, ".jpg");
                File.Copy(tempThumbnailPath, thumbnailPath, true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Не удалось сохранить миниатюру записи: " + ex.Message);
            }
            finally
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(tempThumbnailPath) &&
                        File.Exists(tempThumbnailPath))
                        File.Delete(tempThumbnailPath);
                }
                catch { }
            }
        }

        private void RefreshRecordings()
        {
            try
            {
                var recordings = _recorder.GetRecordings();

                // Имя стримера берём из начала имени файла: Strogo_2026-...mp4 -> Strogo.
                // Для старых файлов без префикса создаётся общая группа «Другие».
                var groups = recordings
                    .GroupBy(recording =>
                    {
                        string baseName = Path.GetFileNameWithoutExtension(recording.FileName);
                        int separatorIndex = baseName.IndexOf('_');
                        return separatorIndex > 0
                            ? baseName.Substring(0, separatorIndex)
                            : "Другие";
                    })
                    .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
                    .Select(group =>
                    {
                        // Используем настоящий Twitch-аватар из уже загруженного списка каналов.
                        var streamer = _streamers.FirstOrDefault(s =>
                            s.Login.Equals(group.Key, StringComparison.OrdinalIgnoreCase));

                        return new RecordingGroupViewModel
                        {
                            StreamerName = streamer?.DisplayName ?? group.Key,
                            StreamerAvatar = streamer?.Avatar,
                            StreamerInitial = string.IsNullOrWhiteSpace(group.Key)
                                ? "?"
                                : group.Key.Substring(0, 1).ToUpperInvariant(),
                            Recordings = group
                            .OrderByDescending(recording => recording.FilePath)
                            .Select(recording => new RecordingCardViewModel
                            {
                                Recording = recording
                            })
                            .ToList()
                        };
                    })
                    .ToList();

                RecordingsList.ItemsSource = groups;
                RecordingsCount.Text = $"({recordings.Count})";

                EmptyRecordingsText.Visibility =
                    recordings.Count == 0
                        ? Visibility.Visible
                        : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                RecordingsList.ItemsSource = null;
                RecordingsCount.Text = "(ошибка)";

                EmptyRecordingsText.Text =
                    "Не удалось загрузить записи: " + ex.Message;

                EmptyRecordingsText.Visibility = Visibility.Visible;
            }
        }

        // Колесо мыши над лентой прокручивает записи этого стримера по горизонтали.
        private void StreamerRecordings_PreviewMouseWheel(
            object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            if (sender is not ScrollViewer scrollViewer)
                return;

            double oldOffset = scrollViewer.HorizontalOffset;
            double newOffset = Math.Max(0, Math.Min(
                scrollViewer.ScrollableWidth, oldOffset - e.Delta));

            if (Math.Abs(newOffset - oldOffset) > 0.1)
            {
                scrollViewer.ScrollToHorizontalOffset(newOffset);
                UpdateStreamerScrollArrows(scrollViewer);
                e.Handled = true;
            }
        }

        private void StreamerRecordings_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is ScrollViewer scrollViewer)
                Dispatcher.BeginInvoke(new Action(() =>
                    UpdateStreamerScrollArrows(scrollViewer)), DispatcherPriority.Loaded);
        }

        private void StreamerRecordings_ScrollChanged(
            object sender, ScrollChangedEventArgs e)
        {
            if (sender is ScrollViewer scrollViewer)
                UpdateStreamerScrollArrows(scrollViewer);
        }

        private void StreamerRecordingsArrow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button)
                return;

            // Кнопка находится рядом со ScrollViewer в одном Grid.
            if (VisualTreeHelper.GetParent(button) is not Grid rowGrid)
                return;

            var scrollViewer = rowGrid.Children.OfType<ScrollViewer>().FirstOrDefault();
            if (scrollViewer == null)
                return;

            double step = Math.Max(300, scrollViewer.ViewportWidth * 0.8);
            double target = string.Equals(button.Tag?.ToString(), "Left", StringComparison.Ordinal)
                ? scrollViewer.HorizontalOffset - step
                : scrollViewer.HorizontalOffset + step;

            scrollViewer.ScrollToHorizontalOffset(Math.Max(0,
                Math.Min(scrollViewer.ScrollableWidth, target)));
            UpdateStreamerScrollArrows(scrollViewer);
        }

        private void UpdateStreamerScrollArrows(ScrollViewer scrollViewer)
        {
            if (VisualTreeHelper.GetParent(scrollViewer) is not Grid rowGrid)
                return;

            var buttons = rowGrid.Children.OfType<Button>().ToList();
            var leftButton = buttons.FirstOrDefault(b => b.Tag?.ToString() == "Left");
            var rightButton = buttons.FirstOrDefault(b => b.Tag?.ToString() == "Right");
            if (leftButton == null || rightButton == null)
                return;

            const double tolerance = 2.0;
            bool canScrollLeft = scrollViewer.HorizontalOffset > tolerance;
            bool canScrollRight = scrollViewer.HorizontalOffset < scrollViewer.ScrollableWidth - tolerance;
            bool hasOverflow = scrollViewer.ScrollableWidth > tolerance;

            leftButton.Visibility = hasOverflow && canScrollLeft
                ? Visibility.Visible : Visibility.Collapsed;
            rightButton.Visibility = hasOverflow && canScrollRight
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshRecordings_Click(
            object sender, RoutedEventArgs e)
        {
            RefreshRecordings();
        }

        private void OpenRecording_Click(
            object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element ||
                element.Tag is not RecordingItem recording)
            {
                return;
            }

            try
            {
                _recorder.OpenRecording(recording.FilePath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    ex.Message,
                    "Ошибка открытия видео",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void CensorRecording_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element ||
                element.Tag is not RecordingItem recording)
                return;

            MainContent.Visibility = Visibility.Collapsed;
            RecordingsPage.Visibility = Visibility.Collapsed;
            SegmentationPage.Visibility = Visibility.Collapsed;
            CensorshipPage.Visibility = Visibility.Visible;
            SetCensorshipNavigation();
            LoadCensorshipRecording(recording.FilePath);
        }

        private void EditRecording_Click(
      object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element ||
                element.Tag is not RecordingItem recording)
                return;

            OpenTimelineEditor(recording.FilePath);
        }

        private void OpenTimelineEditor(string videoPath)
        {
            try
            {
                if (!File.Exists(videoPath))
                {
                    MessageBox.Show("Файл записи не найден.");
                    return;
                }

                _selectedRecordingPath = videoPath;

                var timeline = _timeline.Load(videoPath);

                _timelineEditor = new RecordingTimelineEditorView(
                    videoPath,
                    timeline,
                    _timeline,
                    _isRecording);

                _timelineEditor.CensorshipRequested += (path, start, end, seek) =>
                {
                    MainContent.Visibility = Visibility.Collapsed;
                    RecordingsPage.Visibility = Visibility.Collapsed;
                    SegmentationPage.Visibility = Visibility.Collapsed;
                    CensorshipPage.Visibility = Visibility.Visible;
                    SetCensorshipNavigation();
                    LoadCensorshipRecording(path, start, end, seek);
                };

                _timelineEditor.RequestClose += (_, _) =>
                {
                    _timelineEditor = null;
                    SegmentationHost.Content = null;
                    ShowRecordingsPage();
                };

                SegmentationHost.Content = _timelineEditor;


                MainContent.Visibility = Visibility.Collapsed;
                RecordingsPage.Visibility = Visibility.Collapsed;
                SegmentationPage.Visibility = Visibility.Visible;
                CensorshipPage.Visibility = Visibility.Collapsed;

                SetSegmentationNavigation();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка редактора: {ex.Message}");
            }
        }


        private void DeleteRecording_Click(
            object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element ||
                element.Tag is not RecordingItem recording)
            {
                return;
            }

            var result = MessageBox.Show(
                $"Удалить эту запись?\n\n{recording.FileName}",
                "Подтверждение удаления",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes)
                return;

            try
            {
                _recorder.DeleteRecording(recording.FilePath);

                // Удаляем и JPG-кадр, который хранится рядом с видео.
                string thumbnailPath = Path.ChangeExtension(recording.FilePath, ".jpg");
                if (File.Exists(thumbnailPath))
                    File.Delete(thumbnailPath);

                string timelinePath = RecordingTimelineService.GetTimelinePath(recording.FilePath);
                if (File.Exists(timelinePath))
                    File.Delete(timelinePath);

                RefreshRecordings();

                StatusText.Text = "Видео удалено";
                RecordingInfo.Text = recording.FileName;
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    ex.Message,
                    "Ошибка удаления",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        // ==========================================
        // START RECORDING
        // ==========================================

        private void Start_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecording || _isSwitchingChannel)
                return;

            if (!_isLive ||
                string.IsNullOrWhiteSpace(_connectedChannel))
            {
                MessageBox.Show(
                    "Сначала подключись к LIVE-каналу.");
                return;
            }

            try
            {
                _recorder.StartRecording(_connectedChannel);

                // Начинаем временную шкалу с текущей категории канала.
                string initialCategory = _streamers.FirstOrDefault(s =>
                    s.Login.Equals(_connectedChannel, StringComparison.OrdinalIgnoreCase))
                    ?.CategoryName ?? "Без категории";

                _timeline.StartRecording(_connectedChannel, initialCategory);
                _timeline.StartAutosave(_recorder.CurrentFile!, 15);
                _isRecording = true;

                ChannelComboBox.IsEnabled = false;
                StartButton.IsEnabled = false;

                _recordingStopwatch.Restart();
                _recordingTimer.Start();
                _indicatorTimer.Start();

                RecordLabel.Text = "REC";
                RecordLabel.Foreground = Brushes.Red;

                RecordIndicator.Fill = Brushes.Red;
                RecordIndicator.Opacity = 1;

                StartButton.Visibility = Visibility.Collapsed;
                StopButton.Visibility = Visibility.Visible;
                StopButton.IsEnabled = true;

                StatusText.Text = "Идёт запись";
                RecordingInfo.Text =
                    $"Записывается канал {_connectedChannel}";
            }
            catch (Exception ex)
            {
                _timeline.CancelRecording();

                _isRecording = false;
                StartButton.IsEnabled = _isLive;

                MessageBox.Show(
                    $"Не удалось начать запись:\n{ex.Message}",
                    "Ошибка записи",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        // ==========================================
        // VLC PLAYBACK STATUS
        // ==========================================

        private void SetLiveState(bool isLive, string text)
        {
            if (_isClosing)
                return;

            _isLive = isLive;

            LiveStatusText.Text = isLive ? "В СЕТИ" : text;

            StartButton.IsEnabled =
                isLive && !_isRecording && !_isSwitchingChannel;

            if (!_isRecording)
            {
                StatusText.Text = isLive
                    ? "Готов к записи"
                    : text == "ПОДКЛЮЧЕНИЕ"
                        ? "Подключение..."
                        : text == "ВЫБЕРИ КАНАЛ"
                            ? "Ожидание выбора канала"
                            : "Нет трансляции";

                RecordingInfo.Text = isLive
                    ? "Трансляция доступна"
                    : text == "ПОДКЛЮЧЕНИЕ"
                        ? "Ожидание подключения"
                        : text == "ВЫБЕРИ КАНАЛ"
                            ? "Нажми на карточку стримера"
                            : "Ожидание трансляции";
            }

            if (isLive)
            {
                LiveStatusDot.Fill =
                    new SolidColorBrush(Color.FromRgb(40, 180, 90));

                LiveStatusText.Foreground =
                    new SolidColorBrush(Color.FromRgb(40, 150, 80));
            }
            else
            {
                LiveStatusDot.Fill =
                    new SolidColorBrush(Color.FromRgb(153, 153, 168));

                LiveStatusText.Foreground =
                    new SolidColorBrush(Color.FromRgb(119, 119, 136));
            }
        }

        // ==========================================
        // STOP RECORDING
        // ==========================================

        private async void Stop_Click(
    object sender,
    RoutedEventArgs e)
        {
            if (!_isRecording)
                return;

            StopButton.IsEnabled = false;

            _recordingTimer.Stop();
            _indicatorTimer.Stop();
            _recordingStopwatch.Stop();

            RecordingInfo.Text = "Сохранение видео...";
            StatusText.Text = "Остановка записи";

            try
            {
                // Делаем снимок ДО остановки записи, пока VLC ещё показывает эфир.
                string? tempThumbnailPath = CaptureRecordingThumbnail();
                await Task.Delay(500);

                string? mp4File =
                    await _recorder.StopRecordingAsync();

                if (!string.IsNullOrWhiteSpace(mp4File))
                    AttachRecordingThumbnail(mp4File, tempThumbnailPath);

                _isRecording = false;

                RecordIndicator.Fill = Brushes.Gray;
                RecordIndicator.Opacity = 1;

                RecordLabel.Text = "REC OFF";
                RecordLabel.Foreground = Brushes.Gray;

                RecordingTimer.Text =
                    _recordingStopwatch.Elapsed.ToString(@"hh\:mm\:ss");

                StatusText.Text = "Запись завершена";

                if (!string.IsNullOrWhiteSpace(mp4File))
                {
                    try
                    {
                        await _timeline.SaveAsync(
                                 mp4File,
                                 _recordingStopwatch.Elapsed);
                    }
                    catch (Exception timelineException)
                    {
                        _timeline.CancelRecording();

                        RecordingInfo.Text =
                            "Видео сохранено, но JSON не создан";

                        MessageBox.Show(
                            $"Видео сохранено, но не удалось сохранить разметку:\n\n" +
                            timelineException.Message,
                            "Ошибка разметки",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                }
                else
                {
                    _timeline.CancelRecording();
                    RecordingInfo.Text = "Запись остановлена";
                }

                RefreshRecordings();

                StartButton.Visibility = Visibility.Visible;
                StopButton.Visibility = Visibility.Collapsed;

                ChannelComboBox.IsEnabled = true;
                StartButton.IsEnabled = _isLive;

                if (mp4File != null)
                {
                    MessageBox.Show(
                        $"Видео сохранено:\n{mp4File}\n\n" +
                        $"Разметка: {RecordingTimelineService.GetTimelinePath(mp4File)}",
                        "Готово",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                _isRecording = _recorder.IsRecording;

                StatusText.Text = "Ошибка остановки";
                RecordingInfo.Text = ex.Message;

                if (!_isRecording)
                {
                    _timeline.CancelRecording();

                    StartButton.Visibility = Visibility.Visible;
                    StopButton.Visibility = Visibility.Collapsed;

                    ChannelComboBox.IsEnabled = true;
                    StartButton.IsEnabled = _isLive;
                }

                MessageBox.Show(
                    ex.Message,
                    "Ошибка записи",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                StopButton.IsEnabled = true;
            }
        }

        // ==========================================
        // APPLICATION CLOSING
        // ==========================================

        private void SetActiveNavigation(bool recordingsSelected)
        {
            // Активный пункт меню подсвечивается фиолетовым.
            // У неактивных пунктов фон прозрачный, обводки нет.
            MainNavButton.Background = recordingsSelected
                ? Brushes.Transparent
                : new SolidColorBrush(Color.FromRgb(234, 234, 255));
            MainNavButton.Foreground = recordingsSelected
                ? new SolidColorBrush(Color.FromRgb(90, 90, 106))
                : new SolidColorBrush(Color.FromRgb(91, 75, 206));

            RecordingsNavButton.Background = recordingsSelected
                ? new SolidColorBrush(Color.FromRgb(234, 234, 255))
                : Brushes.Transparent;
            RecordingsNavButton.Foreground = recordingsSelected
                ? new SolidColorBrush(Color.FromRgb(91, 75, 206))
                : new SolidColorBrush(Color.FromRgb(90, 90, 106));

            SegmentationNavButton.Background = Brushes.Transparent;
            SegmentationNavButton.Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 106));
            CensorshipNavButton.Background = Brushes.Transparent;
            CensorshipNavButton.Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 106));
        }

        private void MainNav_Click(object sender, RoutedEventArgs e)
        {
            MainContent.Visibility = Visibility.Visible;
            RecordingsPage.Visibility = Visibility.Collapsed;
            SegmentationPage.Visibility = Visibility.Collapsed;
            CensorshipPage.Visibility = Visibility.Collapsed;
            SetActiveNavigation(recordingsSelected: false);
        }

        private void RecordingsNav_Click(object sender, RoutedEventArgs e)
        {
            MainContent.Visibility = Visibility.Collapsed;
            RecordingsPage.Visibility = Visibility.Visible;
            SegmentationPage.Visibility = Visibility.Collapsed;
            CensorshipPage.Visibility = Visibility.Collapsed;
            SetActiveNavigation(recordingsSelected: true);

            RefreshRecordings();
        }

        private void CensorshipNav_Click(object sender, RoutedEventArgs e)
        {
            MainContent.Visibility = Visibility.Collapsed;
            RecordingsPage.Visibility = Visibility.Collapsed;
            SegmentationPage.Visibility = Visibility.Collapsed;
            CensorshipPage.Visibility = Visibility.Visible;

            SetCensorshipNavigation();
        }

        private void ChooseCensorshipRecording_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Выберите готовую запись для цензуры",
                Filter = "Видео (*.mp4;*.ts;*.mkv;*.mov)|*.mp4;*.ts;*.mkv;*.mov|Все файлы (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false
            };

            if (dialog.ShowDialog(this) != true)
                return;

            LoadCensorshipRecording(dialog.FileName);
        }

        private void LoadCensorshipRecording(
            string videoPath,
            double clipStart = 0,
            double clipEnd = double.MaxValue,
            Action<double>? seek = null)
        {
            if (_isRecording &&
                !string.IsNullOrWhiteSpace(_recorder.CurrentFile) &&
                string.Equals(Path.GetFullPath(videoPath),
                    Path.GetFullPath(_recorder.CurrentFile),
                    StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this,
                    "Нельзя запускать распознавание и экспорт для файла, который сейчас записывается. Выберите завершённую запись.",
                    "Запись активна", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!File.Exists(videoPath))
            {
                MessageBox.Show(this, "Файл записи не найден.");
                return;
            }

            try
            {
                _selectedRecordingPath = videoPath;
                CensorshipHost.Content = new ProfanityCensorshipView(
                    videoPath,
                    clipStart,
                    clipEnd,
                    seek);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Не удалось открыть цензуру",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void SetCensorshipNavigation()
        {
            MainNavButton.Background = Brushes.Transparent;
            MainNavButton.Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 106));
            RecordingsNavButton.Background = Brushes.Transparent;
            RecordingsNavButton.Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 106));
            SegmentationNavButton.Background = Brushes.Transparent;
            SegmentationNavButton.Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 106));
            CensorshipNavButton.Background = new SolidColorBrush(Color.FromRgb(234, 234, 255));
            CensorshipNavButton.Foreground = new SolidColorBrush(Color.FromRgb(91, 75, 206));
        }

        private async Task TestAIPipelineAsync(string videoPath)
        {
            try
            {
                var pipeline = new AIAnalysisPipelineService();

                MessageBox.Show(
                    "Начинаю AI-анализ записи. Это может занять некоторое время.",
                    "AI-анализ");

                var result = await pipeline.AnalyzeRecordingAsync(videoPath);

                if (result.Candidates.Count == 0)
                {
                    MessageBox.Show(
                        "Речь для анализа не найдена.",
                        "AI-анализ");

                    return;
                }

                string report = string.Join(
                    "\n\n",
                    result.Candidates.Select((candidate, index) =>
                        $"Кандидат {index + 1}\n" +
                        $"Время: {TimeSpan.FromSeconds(candidate.StartSeconds):hh\\:mm\\:ss} - " +
                        $"{TimeSpan.FromSeconds(candidate.EndSeconds):hh\\:mm\\:ss}\n" +
                        $"Событие: {candidate.Analysis.EventType}\n" +
                        $"Эмоция: {candidate.Analysis.Emotion}\n" +
                        $"Интересность: {candidate.Analysis.InterestScore}/100\n" +
                        $"Название: {candidate.Analysis.ClipTitle}\n" +
                        $"Текст: {candidate.Transcript}"
                    ));

                MessageBox.Show(
                    report,
                    "Результаты AI-анализа");
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    ex.ToString(),
                    "Ошибка AI-анализа");
            }
        }

        private void SegmentationNav_Click(object sender, RoutedEventArgs e)
        {
            // Если запись идёт — открываем именно текущий TS.
            if (_isRecording &&
                !string.IsNullOrWhiteSpace(_recorder.CurrentFile) &&
                File.Exists(_recorder.CurrentFile))
            {
                OpenTimelineEditor(_recorder.CurrentFile);
                return;
            }

            // Иначе открываем последнюю готовую запись.
            var latest = _recorder.GetRecordings()
                .OrderByDescending(r => r.CreatedAt)
                .FirstOrDefault();

            if (latest == null)
            {
                MessageBox.Show("Пока нет записей.");
                return;
            }

            OpenTimelineEditor(latest.FilePath);
        }


        private void ChanelNavButton(object sender, RoutedEventArgs e)
        {
            // Кнопка «Каналы» возвращает на главную страницу со списком стримеров.
            MainNav_Click(sender, e);
        }

        private void ShowRecordingsPage()
        {
            SegmentationPage.Visibility = Visibility.Collapsed;
            CensorshipPage.Visibility = Visibility.Collapsed;
            MainContent.Visibility = Visibility.Collapsed;
            RecordingsPage.Visibility = Visibility.Visible;
            SetActiveNavigation(recordingsSelected: true);
            RefreshRecordings();
        }

        private void SetSegmentationNavigation()
        {
            MainNavButton.Background = Brushes.Transparent;
            MainNavButton.Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 106));
            RecordingsNavButton.Background = Brushes.Transparent;
            RecordingsNavButton.Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 106));
            SegmentationNavButton.Background = new SolidColorBrush(Color.FromRgb(234, 234, 255));
            SegmentationNavButton.Foreground = new SolidColorBrush(Color.FromRgb(91, 75, 206));
            CensorshipNavButton.Background = Brushes.Transparent;
            CensorshipNavButton.Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 106));
        }
        private async void Window_Closing(
            object? sender,
            System.ComponentModel.CancelEventArgs e)
        {
            if (_allowClose)
                return;

            e.Cancel = true;

            if (_isClosing)
                return;

            _isClosing = true;

            _recordingTimer.Stop();
            _indicatorTimer.Stop();
            _twitchTimer.Stop();

            _twitchCancellation?.Cancel();
            await StopEventSubAsync();
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = false;
            ChannelComboBox.IsEnabled = false;

            try
            {
                if (_isRecording)
                {
                    _recordingStopwatch.Stop();

                    try
                    {
                        string? closingMp4 = await _recorder.StopRecordingAsync()
                            .WaitAsync(TimeSpan.FromSeconds(15));

                        if (!string.IsNullOrWhiteSpace(closingMp4))
                        {
                            await _timeline.SaveAsync(
                                closingMp4,
                                _recordingStopwatch.Elapsed);
                        }
                        else
                        {
                            _timeline.CancelRecording();
                        }
                    }
                    catch (TimeoutException)
                    {
                        _timeline.CancelRecording();
                        Debug.WriteLine(
                            "Остановка записи превысила 15 секунд.");
                    }
                    catch (Exception ex)
                    {
                        _timeline.CancelRecording();
                        Debug.WriteLine(
                            $"Ошибка остановки записи при закрытии: {ex.Message}");
                    }

                    _isRecording = false;
                }

                try
                {
                    _mediaPlayer?.Stop();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(
                        $"Ошибка остановки VLC: {ex.Message}");
                }

                LiveVideo.MediaPlayer = null;

                _currentMedia?.Dispose();
                _currentMedia = null;

                _mediaPlayer?.Dispose();
                _mediaPlayer = null;

                _libVLC?.Dispose();
                _libVLC = null;

                await StopStreamServerAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    $"Ошибка очистки при закрытии: {ex.Message}");
            }
            finally
            {

                _twitchOAuth?.Dispose();
                _twitchOAuth = null;


                _twitchCancellation?.Dispose();
                _twitchCancellation = null;

                _twitchApi?.Dispose();
                _twitchApi = null;

                _allowClose = true;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_isClosing)
                        return;

                    Close();
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }
    }


    // Шифрование токена средствами Windows DPAPI: токен доступен только текущему профилю Windows.
    internal static class WindowsDpapi
    {
        private const int CryptProtectUiForbidden = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DataBlob input,
            string? description,
            IntPtr optionalEntropy,
            IntPtr reserved,
            IntPtr prompt,
            int flags,
            out DataBlob output);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DataBlob input,
            out IntPtr description,
            IntPtr optionalEntropy,
            IntPtr reserved,
            IntPtr prompt,
            int flags,
            out DataBlob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        public static byte[] Protect(byte[] data) => Transform(data, protect: true);

        public static byte[] Unprotect(byte[] data) => Transform(data, protect: false);

        private static byte[] Transform(byte[] data, bool protect)
        {
            if (data == null || data.Length == 0)
                throw new ArgumentException("Нет данных для шифрования/расшифровки.", nameof(data));

            IntPtr inputMemory = Marshal.AllocHGlobal(data.Length);
            try
            {
                Marshal.Copy(data, 0, inputMemory, data.Length);

                var input = new DataBlob
                {
                    Size = data.Length,
                    Data = inputMemory
                };

                DataBlob output;
                IntPtr description = IntPtr.Zero;
                bool success;

                if (protect)
                {
                    success = CryptProtectData(
                        ref input,
                        "TwichNarezki Twitch token",
                        IntPtr.Zero,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        CryptProtectUiForbidden,
                        out output);
                }
                else
                {
                    success = CryptUnprotectData(
                        ref input,
                        out description,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        CryptProtectUiForbidden,
                        out output);
                }

                if (!success)
                    throw new System.ComponentModel.Win32Exception(
                        Marshal.GetLastWin32Error());

                try
                {
                    byte[] result = new byte[output.Size];
                    Marshal.Copy(output.Data, result, 0, output.Size);
                    return result;
                }
                finally
                {
                    if (output.Data != IntPtr.Zero)
                        LocalFree(output.Data);

                    if (description != IntPtr.Zero)
                        LocalFree(description);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(inputMemory);
            }
        }
    }

    // Модель ряда одного стримера на странице записей.
    public sealed class RecordingGroupViewModel
    {
        public string StreamerName { get; set; } = "Другие";
        public object? StreamerAvatar { get; set; }
        public string StreamerInitial { get; set; } = "?";
        public List<RecordingCardViewModel> Recordings { get; set; } = new();
    }

    // Обёртка нужна, чтобы кнопки карточки передавали исходный RecordingItem обработчикам.
    public sealed class RecordingCardViewModel
    {
        public RecordingItem Recording { get; set; } = null!;
    }

    // Загружает миниатюру по пути к видео: имя JPG совпадает с именем MP4.
    public sealed class RecordingThumbnailConverter : IValueConverter
    {
        public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not string videoPath || string.IsNullOrWhiteSpace(videoPath))
                return null;

            string thumbnailPath = Path.ChangeExtension(videoPath, ".jpg");
            if (!File.Exists(thumbnailPath))
                return null;

            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(thumbnailPath, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch
            {
                return null;
            }
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();


       

    }
}
