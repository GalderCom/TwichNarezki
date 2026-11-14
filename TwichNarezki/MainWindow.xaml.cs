using LibVLCSharp.Shared;
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TwichNarezki.Services;

namespace TwichNarezki
{
    public partial class MainWindow : Window
    {
        private bool _isLive;
        private string? _selectedChannel;
        private string? _connectedChannel;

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
        private readonly Stopwatch _recordingStopwatch = new();

        private readonly StringBuilder _streamlinkLog = new();
        private readonly object _logLock = new();

        // Однократная фоновая очистка процессов, оставшихся после прошлого запуска.
        private Task _startupCleanupTask = Task.CompletedTask;

        private bool _isRecording;
        private bool _isClosing;
        private bool _allowClose;
        private bool _indicatorVisible;
        private bool _isInitialized;
        private bool _isSwitchingChannel;

        public MainWindow()
        {
            InitializeComponent();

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

            Loaded += MainWindow_Loaded;
        }

        // ==========================================
        // INITIALIZATION
        // ==========================================

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // Не блокируем открытие окна поиском старых процессов.
            _startupCleanupTask =
                Task.Run(CleanupOrphanedStreamlinkProcesses);

            RefreshRecordings();

            ChannelComboBox.SelectedIndex = -1;
            _selectedChannel = null;
            _connectedChannel = null;

            StreamerName.Text = "Канал не выбран";
            SetLiveState(false, "ВЫБЕРИ КАНАЛ");

            try
            {
                if (!File.Exists(StreamlinkPath))
                    throw new FileNotFoundException(
                        "Streamlink не найден. Проверь путь:",
                        StreamlinkPath);

                Core.Initialize();

                _libVLC = new LibVLC("--no-video-title-show");

                _mediaPlayer =
                    new LibVLCSharp.Shared.MediaPlayer(_libVLC)
                    {
                        Volume = 100,
                        Mute = false
                    };

                _mediaPlayer.Playing += (_, _) =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_isClosing)
                            return;

                        SetLiveState(true, "LIVE");
                        RecordingInfo.Text = "Трансляция воспроизводится";
                    }));
                };

                _mediaPlayer.Stopped += (_, _) =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_isClosing || _isSwitchingChannel)
                            return;

                        SetLiveState(false, "НЕ В СЕТИ");
                    }));
                };

                _mediaPlayer.EncounteredError += (_, _) =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_isClosing)
                            return;

                        SetLiveState(false, "ОШИБКА VLC");
                        RecordingInfo.Text =
                            "VLC не смог получить видеопоток";
                    }));
                };

                LiveVideo.MediaPlayer = _mediaPlayer;

                _isInitialized = true;

                ConnectButton.IsEnabled = false;
                StartButton.IsEnabled = false;

                RecordingInfo.Text =
                    "Выбери канал и нажми «Подключиться»";
            }
            catch (Exception ex)
            {
                SetLiveState(false, "ОШИБКА");
                RecordingInfo.Text = "Ошибка инициализации";

                MessageBox.Show(
                    ex.Message,
                    "Ошибка запуска",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        // ==========================================
        // AUTOMATIC STREAMLINK CLEANUP
        // ==========================================

        private void CleanupOrphanedStreamlinkProcesses()
        {
            try
            {
                string pythonPath = StreamlinkPythonPath.Replace("'", "''");
                string streamlinkPath = StreamlinkPath.Replace("'", "''");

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

                // Считываем вывод сразу, чтобы не заблокировать pipe.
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
                        // PowerShell мог уже завершиться.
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
                        // Процесс уже завершился.
                    }
                    catch (InvalidOperationException)
                    {
                        // Процесс уже завершился.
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

            string? channel = GetSelectedChannel();
            _selectedChannel = channel;

            ConnectButton.IsEnabled =
                !string.IsNullOrWhiteSpace(channel) &&
                !_isRecording &&
                !_isSwitchingChannel;

            if (!string.IsNullOrWhiteSpace(channel))
            {
                if (_connectedChannel == null)
                    StreamerName.Text = channel;
                else if (_connectedChannel != channel)
                    StreamerName.Text = $"{channel} (не подключён)";

                RecordingInfo.Text =
                    _connectedChannel == channel
                        ? "Этот канал уже подключён"
                        : $"Выбран канал {channel}. Нажми «Подключиться»";
            }
            else
            {
                StreamerName.Text = "Канал не выбран";
            }
        }

        // ==========================================
        // CONNECT BUTTON
        // ==========================================

        private async void Connect_Click(
            object sender, RoutedEventArgs e)
        {
            if (_isClosing || _isRecording || _isSwitchingChannel)
                return;

            string? channel = GetSelectedChannel();

            if (string.IsNullOrWhiteSpace(channel))
            {
                MessageBox.Show(
                    "Сначала выбери канал.",
                    "Канал не выбран",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            await ChangeChannelAsync(channel);
        }

        private async Task ChangeChannelAsync(string channel)
        {
            if (_isSwitchingChannel || _isRecording || _isClosing)
                return;

            _isSwitchingChannel = true;

            ChannelComboBox.IsEnabled = false;
            ConnectButton.IsEnabled = false;
            ConnectButton.Content = "Подключение...";
            StartButton.IsEnabled = false;

            _selectedChannel = channel;
            _connectedChannel = null;

            StreamerName.Text = channel;

            SetLiveState(false, "ПОДКЛЮЧЕНИЕ");
            RecordingInfo.Text = $"Подключение к {channel}...";

            try
            {
                // Дожидаемся только первоначальной фоновой очистки.
                await _startupCleanupTask;

                if (_isClosing)
                    return;

                _mediaPlayer?.Stop();

                _currentMedia?.Dispose();
                _currentMedia = null;

                await StopStreamServerAsync();

                if (_isClosing)
                    return;

                await StartChannelStreamAsync(channel);
            }
            catch (Exception ex)
            {
                SetLiveState(false, "ОШИБКА");
                RecordingInfo.Text = "Не удалось подключить канал";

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
                    ConnectButton.Content = "Подключиться";

                    ConnectButton.IsEnabled =
                        !string.IsNullOrWhiteSpace(GetSelectedChannel());

                    StartButton.IsEnabled = _isLive && !_isRecording;
                }
            }
        }

        // ==========================================
        // STREAMLINK
        // ==========================================

        private async Task StartChannelStreamAsync(string channel)
        {
            if (_isClosing)
                return;

            // Streamlink уже остановлен в ChangeChannelAsync.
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

            _currentMedia.AddOption(":network-caching=1000");
            _currentMedia.AddOption(":live-caching=1000");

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

            startInfo.ArgumentList.Add("--player-external-http");
            startInfo.ArgumentList.Add(
                "--player-external-http-interface");
            startInfo.ArgumentList.Add("127.0.0.1");
            startInfo.ArgumentList.Add(
                "--player-external-http-port");
            startInfo.ArgumentList.Add(StreamPort.ToString());
            startInfo.ArgumentList.Add(
                $"https://www.twitch.tv/{channel}");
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
                    // Порт ещё не открыт.
                }
                catch (TimeoutException)
                {
                    // Повторяем проверку.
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
                            // Процесс мог уже завершиться.
                        }
                    }
                }
            }
            catch (InvalidOperationException)
            {
                // Процесс уже завершился.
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
            if (_mediaPlayer == null)
                return;

            _mediaPlayer.AspectRatio = null;
            _mediaPlayer.CropGeometry = null;
        }

        // ==========================================
        // VOLUME
        // ==========================================

        private void VolumeButton_Click(
            object sender, RoutedEventArgs e)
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
            int volume = (int)e.NewValue;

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

        // ==========================================
        // RECORDINGS LIST
        // ==========================================

        private void RefreshRecordings()
        {
            try
            {
                var recordings = _recorder.GetRecordings();

                RecordingsList.ItemsSource = recordings;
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

        private void RefreshRecordings_Click(
            object sender, RoutedEventArgs e)
        {
            RefreshRecordings();
        }

        private void OpenRecording_Click(
            object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element ||
                element.DataContext is not RecordingItem recording)
                return;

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

        private void DeleteRecording_Click(
            object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element ||
                element.DataContext is not RecordingItem recording)
                return;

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

            if (!_isLive || string.IsNullOrWhiteSpace(_connectedChannel))
            {
                MessageBox.Show("Сначала подключись к LIVE-каналу.");
                return;
            }

            try
            {
                _recorder.StartRecording(_connectedChannel);

                _isRecording = true;

                ChannelComboBox.IsEnabled = false;
                ConnectButton.IsEnabled = false;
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
        // LIVE STATUS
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
                            ? "Выбери канал справа"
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
            object sender, RoutedEventArgs e)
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
                string? mp4File =
                    await _recorder.StopRecordingAsync();

                _isRecording = false;

                RecordIndicator.Fill = Brushes.Gray;
                RecordIndicator.Opacity = 1;

                RecordLabel.Text = "REC OFF";
                RecordLabel.Foreground = Brushes.Gray;

                RecordingTimer.Text =
                    _recordingStopwatch.Elapsed.ToString(@"hh\:mm\:ss");

                StatusText.Text = "Запись завершена";

                RecordingInfo.Text = mp4File != null
                    ? "MP4 успешно сохранён"
                    : "Запись остановлена";

                RefreshRecordings();

                StartButton.Visibility = Visibility.Visible;
                StopButton.Visibility = Visibility.Collapsed;

                ChannelComboBox.IsEnabled = true;
                ConnectButton.IsEnabled =
                    !string.IsNullOrWhiteSpace(GetSelectedChannel());

                StartButton.IsEnabled = _isLive;

                if (mp4File != null)
                {
                    MessageBox.Show(
                        $"Видео сохранено:\n{mp4File}",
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
                    StartButton.Visibility = Visibility.Visible;
                    StopButton.Visibility = Visibility.Collapsed;
                    ChannelComboBox.IsEnabled = true;
                    ConnectButton.IsEnabled =
                        !string.IsNullOrWhiteSpace(GetSelectedChannel());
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

            ConnectButton.IsEnabled = false;
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = false;
            ChannelComboBox.IsEnabled = false;

            try
            {
                if (_isRecording)
                {
                    try
                    {
                        await _recorder.StopRecordingAsync()
                            .WaitAsync(TimeSpan.FromSeconds(15));
                    }
                    catch (TimeoutException)
                    {
                        Debug.WriteLine(
                            "Остановка записи превысила 15 секунд.");
                    }
                    catch (Exception ex)
                    {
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
                _allowClose = true;
                Close();
            }
        }
    }
}
