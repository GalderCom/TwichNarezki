using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TwichNarezki.Services;
using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Win32;
namespace TwichNarezki
{
    /// <summary>
    /// Встроенный редактор просмотра записи и автоматической разметки категорий.
    /// Видео остаётся единым файлом: здесь только просмотр и навигация по сегментам.
    /// </summary>
    public sealed class RecordingTimelineEditorView : UserControl
    {

        private readonly DispatcherTimer _timelineRefreshTimer = new();
        private readonly RecordingTimelineService? _timelineService;

        private readonly string _videoPath;
        private readonly RecordingTimelineDocument _timeline;
        private readonly bool _isRecordingSource;
        private readonly VideoView _videoView = new();
        private LibVLC? _previewVlc;
        private LibVLCSharp.Shared.MediaPlayer? _previewPlayer;
        private Media? _previewMedia;
        private readonly Canvas _timelineCanvas = new();
        private readonly ScrollViewer _timelineScroll = new();
        private readonly Slider _positionSlider = new();
        private readonly Slider _zoomSlider = new();
        private readonly TextBlock _timeText = new();
        private readonly TextBlock _statusText = new();
        private readonly TextBlock _playButtonText = new();
        private readonly DispatcherTimer _timer = new();

        private double _durationSeconds;
        private bool _isDragging;
        private bool _isTimelineDragging;
        private bool _isReady;
        private bool _isPlaying;
        private bool _initialPauseApplied;
        private bool _isAnalyzingAI;

        public RecordingTimelineEditorView(
       string videoPath,
       RecordingTimelineDocument timeline,
       RecordingTimelineService? timelineService = null,
       bool isRecordingSource = false)
        {
            _videoPath = videoPath;
            _timeline = timeline;
            _timelineService = timelineService;
            _isRecordingSource = isRecordingSource;

            Background = Brush("#F6F8FC");
            _durationSeconds = Math.Max(0, timeline.DurationSeconds);

            BuildInterface();

            _timer.Interval = TimeSpan.FromMilliseconds(100);
            _timer.Tick += (_, _) => UpdatePlaybackPosition();

            _timelineRefreshTimer.Interval = TimeSpan.FromSeconds(1);
            _timelineRefreshTimer.Tick += (_, _) => RefreshLiveTimeline();

            Loaded += (_, _) =>
            {
                InitializeVideoPreview();
                _timer.Start();
                _timelineRefreshTimer.Start();
                RefreshLiveTimeline();
                RenderTimeline();
            };

            Unloaded += (_, _) =>
            {
                _timer.Stop();
                _timelineRefreshTimer.Stop();
                DisposeVideoPreview();
            };
        }

        private void RefreshLiveTimeline()
        {
            if (_timelineService == null)
                return;

            if (!_timelineService.TryGetCurrentSnapshot(out var snapshot))
                return;

            _timeline.DurationSeconds = snapshot.DurationSeconds;

            _timeline.Segments.Clear();
            _timeline.Segments.AddRange(snapshot.Segments.Select(s =>
                new RecordingTimelineSegment
                {
                    CategoryName = s.CategoryName,
                    CategoryId = s.CategoryId,
                    StartSeconds = s.StartSeconds,
                    EndSeconds = s.EndSeconds,
                    ColorHex = s.ColorHex
                }));

            _durationSeconds = Math.Max(0, snapshot.DurationSeconds);

            _positionSlider.Maximum = Math.Max(1, _durationSeconds);

            _timeText.Text =
                FormatTime(_positionSlider.Value) +
                "  /  " +
                FormatTime(_durationSeconds);

            RenderTimeline();
            UpdateStatus();
        }



        public event EventHandler? RequestClose;

        private void BuildInterface()
        {
            // Редактор без медиатеки: всё пространство отдано предпросмотру и таймлайну.
            Background = Brush("#1D212B");

            var root = new Grid
            {
                Margin = new Thickness(18, 14, 18, 16),
                Background = Brush("#1D212B")
            };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(270) });

            // Верхняя панель редактора
            var header = new Grid { Margin = new Thickness(2, 0, 2, 14) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleStack = new StackPanel();
            titleStack.Children.Add(new TextBlock
            {
                Text = "ВИДЕО РЕДАКТОР",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = Brush("#8993A5")
            });
            titleStack.Children.Add(new TextBlock
            {
                Text = System.IO.Path.GetFileName(_videoPath),
                FontSize = 19,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush("#F2F4F8"),
                Margin = new Thickness(0, 3, 0, 0)
            });
            header.Children.Add(titleStack);

            var analyzeButton = MakeButton("✦  Найти хайлайты", "#34304F", "#C9BFFF");
            analyzeButton.Padding = new Thickness(16, 10, 16, 10);
            analyzeButton.Margin = new Thickness(0, 0, 10, 0);
            analyzeButton.VerticalAlignment = VerticalAlignment.Center;
            analyzeButton.IsEnabled = !_isRecordingSource;
            analyzeButton.ToolTip = _isRecordingSource
                ? "AI-анализ станет доступен после завершения записи"
                : "Распознать речь и найти интересные моменты";
            analyzeButton.Click += async (_, _) => await AnalyzeHighlightsAsync();
            Grid.SetColumn(analyzeButton, 1);
            header.Children.Add(analyzeButton);

            var backButton = MakeButton("←  К записям", "#303642", "#E1E5EC");
            backButton.Padding = new Thickness(16, 10, 16, 10);
            backButton.VerticalAlignment = VerticalAlignment.Center;
            backButton.Click += (_, _) => RequestClose?.Invoke(this, EventArgs.Empty);
            Grid.SetColumn(backButton, 2);
            header.Children.Add(backButton);
            root.Children.Add(header);

            // Большой предпросмотр без боковой медиатеки
            var previewShell = new Border
            {
                Background = Brush("#090C12"),
                CornerRadius = new CornerRadius(10),
                BorderBrush = Brush("#343B49"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(1),
                ClipToBounds = true,
                Child = _videoView
            };
            _videoView.HorizontalAlignment = HorizontalAlignment.Stretch;
            _videoView.VerticalAlignment = VerticalAlignment.Stretch;
            Grid.SetRow(previewShell, 1);
            root.Children.Add(previewShell);

            // Транспорт: воспроизведение, позиция и текущее время
            var transport = new Grid
            {
                Height = 62,
                Margin = new Thickness(0, 10, 0, 12),
                Background = Brush("#272D38")
            };
            transport.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            transport.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            transport.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var playButton = new Button
            {
                Width = 42,
                Height = 42,
                Margin = new Thickness(10, 0, 16, 0),
                Background = Brush("#E85D75"),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Content = _playButtonText,
                FontSize = 17,
                FontWeight = FontWeights.Bold
            };
            playButton.Click += (_, _) => TogglePlayback();
            transport.Children.Add(playButton);

            _positionSlider.Minimum = 0;
            _positionSlider.Maximum = Math.Max(1, _durationSeconds);
            _positionSlider.VerticalAlignment = VerticalAlignment.Center;
            _positionSlider.Margin = new Thickness(0, 0, 16, 0);
            _positionSlider.PreviewMouseLeftButtonDown += (_, _) => _isDragging = true;
            _positionSlider.PreviewMouseLeftButtonUp += (_, _) =>
            {
                _isDragging = false;
                SeekToSlider();
                RenderTimeline();
            };
            _positionSlider.ValueChanged += (_, _) =>
            {
                if (_isDragging)
                {
                    _timeText.Text = FormatTime(_positionSlider.Value) + "  /  " + FormatTime(_durationSeconds);
                    RenderPlayhead();
                }
            };
            Grid.SetColumn(_positionSlider, 1);
            transport.Children.Add(_positionSlider);

            _timeText.Text = "00:00  /  " + FormatTime(_durationSeconds);
            _timeText.FontFamily = new FontFamily("Consolas");
            _timeText.FontSize = 13;
            _timeText.Foreground = Brush("#E6EAF0");
            _timeText.VerticalAlignment = VerticalAlignment.Center;
            _timeText.Margin = new Thickness(0, 0, 18, 0);
            Grid.SetColumn(_timeText, 2);
            transport.Children.Add(_timeText);
            Grid.SetRow(transport, 2);
            root.Children.Add(transport);

            // Нижняя рабочая область таймлайна
            var timelineCard = new Border
            {
                Background = Brush("#272D38"),
                CornerRadius = new CornerRadius(10),
                BorderBrush = Brush("#394251"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 13, 16, 10)
            };
            var timelineGrid = new Grid();
            timelineGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            timelineGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            timelineGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            timelineCard.Child = timelineGrid;

            var timelineHeader = new Grid { Margin = new Thickness(1, 0, 1, 10) };
            timelineHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            timelineHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var labels = new StackPanel();
            labels.Children.Add(new TextBlock
            {
                Text = "ТАЙМЛАЙН",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = Brush("#F0F2F6")
            });
            labels.Children.Add(new TextBlock
            {
                Text = "Категории Twitch и найденные AI-моменты",
                FontSize = 10,
                Foreground = Brush("#929CAD"),
                Margin = new Thickness(0, 3, 0, 0)
            });
            timelineHeader.Children.Add(labels);

            var zoomPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            zoomPanel.Children.Add(new TextBlock
            {
                Text = "МАСШТАБ",
                FontSize = 9,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush("#929CAD"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            _zoomSlider.Minimum = 1;
            _zoomSlider.Maximum = 6;
            _zoomSlider.Value = 2;
            _zoomSlider.Width = 110;
            _zoomSlider.VerticalAlignment = VerticalAlignment.Center;
            _zoomSlider.ValueChanged += (_, _) => RenderTimeline();
            zoomPanel.Children.Add(_zoomSlider);
            Grid.SetColumn(zoomPanel, 1);
            timelineHeader.Children.Add(zoomPanel);
            timelineGrid.Children.Add(timelineHeader);

            _timelineCanvas.Height = 184;
            _timelineCanvas.VerticalAlignment = VerticalAlignment.Top;
            _timelineCanvas.Background = Brush("#202630");
            _timelineCanvas.Cursor = Cursors.Hand;
            _timelineCanvas.MouseLeftButtonDown += TimelineCanvas_MouseLeftButtonDown;
            _timelineCanvas.MouseMove += TimelineCanvas_MouseMove;
            _timelineCanvas.MouseLeftButtonUp += TimelineCanvas_MouseLeftButtonUp;
            _timelineCanvas.LostMouseCapture += (_, _) => _isTimelineDragging = false;
            _timelineScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            _timelineScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _timelineScroll.Content = _timelineCanvas;
            Grid.SetRow(_timelineScroll, 1);
            timelineGrid.Children.Add(_timelineScroll);

            _statusText.FontSize = 10;
            _statusText.Foreground = Brush("#9AA4B3");
            _statusText.Margin = new Thickness(1, 8, 0, 0);
            Grid.SetRow(_statusText, 2);
            timelineGrid.Children.Add(_statusText);
            UpdateStatus();

            Grid.SetRow(timelineCard, 3);
            root.Children.Add(timelineCard);
            Content = root;
        }

        private void InitializeVideoPreview()
        {
            try
            {
                Core.Initialize();
                _previewVlc = new LibVLC("--no-video-title-show", "--quiet");
                _previewPlayer = new LibVLCSharp.Shared.MediaPlayer(_previewVlc)
                {
                    Volume = 100,
                    EnableHardwareDecoding = true
                };
                _videoView.MediaPlayer = _previewPlayer;
                _previewPlayer.Playing += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    _isReady = true;
                    if (_previewPlayer?.Length > 0)
                        _durationSeconds = Math.Max(_durationSeconds, _previewPlayer.Length / 1000d);

                    // VLC raises Playing on initial start and when playback resumes.
                    // Pause only after the first frame; pausing on every Playing event
                    // caused the Play button to stop the video immediately.
                    if (!_initialPauseApplied)
                    {
                        _initialPauseApplied = true;
                        _previewPlayer?.SetPause(true);
                        _isPlaying = false;
                        _playButtonText.Text = "▶";
                    }
                    else
                    {
                        _isPlaying = true;
                        _playButtonText.Text = "Ⅱ";
                    }

                    ConfigurePositionSlider();
                    RenderTimeline();
                    UpdateStatus();
                }));
                _previewPlayer.EndReached += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    _isPlaying = false;
                    _playButtonText.Text = "▶";
                    if (_previewPlayer != null)
                    {
                        _previewPlayer.Time = 0;
                        _positionSlider.Value = 0;
                        _timeText.Text = "00:00  /  " + FormatTime(_durationSeconds);
                        RenderPlayhead();
                    }
                }));
                _previewPlayer.EncounteredError += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    _statusText.Text = "VLC не смог декодировать видео. Проверьте файл записи.";
                }));
                _previewMedia = new Media(_previewVlc, new Uri(_videoPath));
                if (!_previewPlayer.Play(_previewMedia))
                    _statusText.Text = "Не удалось запустить воспроизведение файла.";
            }
            catch (Exception ex)
            {
                _statusText.Text = "Ошибка запуска видеоплеера VLC: " + ex.Message;
            }
        }

        private void DisposeVideoPreview()
        {
            try
            {
                _videoView.MediaPlayer = null;
                _previewPlayer?.Stop();
                _previewMedia?.Dispose();
                _previewMedia = null;
                _previewPlayer?.Dispose();
                _previewPlayer = null;
                _previewVlc?.Dispose();
                _previewVlc = null;
            }
            catch { /* Закрытие страницы не должно ломать главное окно. */ }
        }

        private void TogglePlayback()
        {
            if (!_isReady) return;
            if (_isPlaying)
            {
                _previewPlayer?.SetPause(true);
                _isPlaying = false;
                _playButtonText.Text = "▶";
            }
            else
            {
                if (_previewPlayer == null) return;
                if (_previewPlayer.Length > 0 && _previewPlayer.Time >= _previewPlayer.Length)
                    _previewPlayer.Time = 0;
                _previewPlayer.SetPause(false);
                _isPlaying = true;
                _playButtonText.Text = "Ⅱ";
            }
        }

        private void SeekToTime(double seconds)
        {
            if (!_isReady || _previewPlayer == null)
                return;

            seconds = Math.Max(0, Math.Min(_durationSeconds, seconds));
            _previewPlayer.Time = (long)(seconds * 1000);
            _positionSlider.Value = seconds;
            _timeText.Text = FormatTime(seconds) + "  /  " + FormatTime(_durationSeconds);
            RenderPlayhead();
        }

        private async Task AnalyzeHighlightsAsync()
        {
            if (_isAnalyzingAI)
                return;

            if (_isRecordingSource)
            {
                MessageBox.Show("Сначала завершите запись, затем запустите AI-анализ.",
                    "AI-анализ", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!File.Exists(_videoPath))
            {
                MessageBox.Show("Файл записи не найден.", "AI-анализ",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (MessageBox.Show(
                "Запустить распознавание речи и поиск интересных моментов? Анализ выполняется после записи и не влияет на Streamlink.",
                "AI-анализ записи",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            _isAnalyzingAI = true;
            try
            {
                _statusText.Text = "AI анализирует аудио и ищет хайлайты...";
                var pipeline = new AIAnalysisPipelineService(_timelineService);
                var result = await pipeline.AnalyzeRecordingAsync(_videoPath);

                _timeline.AIHighlights = _timelineService?.Load(_videoPath).AIHighlights
                    ?? new System.Collections.Generic.List<AIHighlightSegment>();

                _durationSeconds = Math.Max(_durationSeconds, result.DurationSeconds);
                RenderTimeline();
                UpdateStatus();

                MessageBox.Show(
                    result.Candidates.Count == 0
                        ? "Речь для анализа не найдена. Таймлайн сохранён без AI-хайлайтов."
                        : $"Анализ завершён. Найдено AI-кандидатов: {result.Candidates.Count}. Они добавлены на отдельную дорожку таймлайна.",
                    "AI-анализ",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                _statusText.Text = "Ошибка AI-анализа: " + ex.Message;
                MessageBox.Show(ex.Message, "Ошибка AI-анализа",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _isAnalyzingAI = false;
            }
        }

        private void ConfigurePositionSlider()
        {
            _positionSlider.Maximum = Math.Max(1, _durationSeconds);
            _timeText.Text = "00:00  /  " + FormatTime(_durationSeconds);
        }

        private TimeSpan GetDuration() => TimeSpan.FromSeconds(Math.Max(0.1, _durationSeconds));

        private void SeekToSlider()
        {
            if (_isReady && _previewPlayer != null)
                _previewPlayer.Time = (long)(Math.Max(0, Math.Min(_durationSeconds, _positionSlider.Value)) * 1000);
        }

        private void UpdatePlaybackPosition()
        {
            if (_previewPlayer == null) return;
            if (!_isReady && _previewPlayer.Length > 0)
            {
                _durationSeconds = Math.Max(_durationSeconds, _previewPlayer.Length / 1000d);
                _isReady = true;
                ConfigurePositionSlider();
                RenderTimeline();
                UpdateStatus();
            }
            if (!_isReady || _isDragging) return;
            var current = _previewPlayer.Time / 1000d;
            if (double.IsNaN(current) || double.IsInfinity(current)) return;
            current = Math.Max(0, Math.Min(_durationSeconds, current));
            _positionSlider.Value = current;
            _timeText.Text = FormatTime(current) + "  /  " + FormatTime(_durationSeconds);
            RenderPlayhead();
        }

        private void TimelineCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_isReady) return;

            _isTimelineDragging = true;
            _timelineCanvas.CaptureMouse();
            SeekFromTimelinePointer(e.GetPosition(_timelineCanvas).X);
            e.Handled = true;
        }

        private void TimelineCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isTimelineDragging || e.LeftButton != MouseButtonState.Pressed)
                return;

            SeekFromTimelinePointer(e.GetPosition(_timelineCanvas).X);
            e.Handled = true;
        }

        private void TimelineCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isTimelineDragging) return;

            SeekFromTimelinePointer(e.GetPosition(_timelineCanvas).X);
            _isTimelineDragging = false;
            _timelineCanvas.ReleaseMouseCapture();
            e.Handled = true;
        }

        private void SeekFromTimelinePointer(double x)
        {
            if (!_isReady || _previewPlayer == null || _timelineCanvas.Width <= 0)
                return;

            var ratio = Math.Max(0, Math.Min(1, x / _timelineCanvas.Width));
            var seconds = ratio * Math.Max(0, _durationSeconds);

            _previewPlayer.Time = (long)(seconds * 1000);
            _positionSlider.Value = Math.Max(_positionSlider.Minimum,
                Math.Min(_positionSlider.Maximum, seconds));
            _timeText.Text = FormatTime(seconds) + "  /  " + FormatTime(_durationSeconds);
            RenderPlayhead();
        }

        private void RenderTimeline()
        {
            _timelineCanvas.Children.Clear();
            var duration = Math.Max(1, _durationSeconds);
            var pixelsPerSecond = 2.4 * Math.Pow(1.65, _zoomSlider.Value - 1);
            var width = Math.Max(800, duration * pixelsPerSecond);
            _timelineCanvas.Width = width;

            // Ровная сетка времени с адаптивным шагом
            var tickSeconds = duration <= 30 ? 5 :
                duration <= 120 ? 10 :
                duration <= 300 ? 15 :
                duration <= 600 ? 30 :
                duration <= 1800 ? 60 :
                duration <= 7200 ? 300 : 600;
            for (double t = 0; t <= duration; t += tickSeconds)
            {
                var x = t / duration * width;
                _timelineCanvas.Children.Add(new Line
                {
                    X1 = x,
                    X2 = x,
                    Y1 = 29,
                    Y2 = 170,
                    Stroke = Brush("#3A4351"),
                    StrokeThickness = 1
                });
                var tick = new TextBlock
                {
                    Text = FormatTime(t),
                    FontSize = 10,
                    Foreground = Brush("#AAB3C1"),
                    FontFamily = new FontFamily("Consolas")
                };
                Canvas.SetLeft(tick, Math.Min(x + 4, width - 48));
                Canvas.SetTop(tick, 5);
                _timelineCanvas.Children.Add(tick);
            }

            var track = new Border
            {
                Width = width,
                Height = 70,
                Background = Brush("#303845"),
                CornerRadius = new CornerRadius(10),
                BorderBrush = Brush("#465160"),
                BorderThickness = new Thickness(1)
            };
            Canvas.SetLeft(track, 0);
            Canvas.SetTop(track, 46);
            _timelineCanvas.Children.Add(track);

            // Отдельная дорожка AI-кандидатов под категорийной разметкой.
            var aiTrack = new Border
            {
                Width = width,
                Height = 25,
                Background = Brush("#342F49"),
                CornerRadius = new CornerRadius(6),
                BorderBrush = Brush("#51466F"),
                BorderThickness = new Thickness(1)
            };
            Canvas.SetLeft(aiTrack, 0);
            Canvas.SetTop(aiTrack, 122);
            _timelineCanvas.Children.Add(aiTrack);

            var aiLabel = new TextBlock
            {
                Text = "AI",
                FontSize = 9,
                FontWeight = FontWeights.Bold,
                Foreground = Brush("#C5B7FF")
            };
            Canvas.SetLeft(aiLabel, 7);
            Canvas.SetTop(aiLabel, 127);
            _timelineCanvas.Children.Add(aiLabel);

            foreach (var highlight in (_timeline.AIHighlights ?? new System.Collections.Generic.List<AIHighlightSegment>())
                .Where(h => h.EndSeconds > h.StartSeconds)
                .OrderBy(h => h.StartSeconds))
            {
                var start = Math.Max(0, highlight.StartSeconds);
                var end = Math.Max(start, highlight.EndSeconds);
                var left = start / duration * width;
                var highlightWidth = Math.Max(5, (end - start) / duration * width);
                highlightWidth = Math.Min(highlightWidth, Math.Max(5, width - left));
                string aiColor = highlight.InterestScore >= 80 ? "#E85D75" :
                    highlight.InterestScore >= 60 ? "#E69A36" : "#7C70C9";

                var marker = new Border
                {
                    Width = highlightWidth,
                    Height = 17,
                    Background = Brush(aiColor),
                    CornerRadius = new CornerRadius(4),
                    BorderBrush = Brush(Darken(aiColor)),
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand,
                    ToolTip = $"{highlight.ClipTitle}\n{highlight.EventType} • {highlight.Emotion}\nИнтересность: {highlight.InterestScore}/100\n{FormatTime(start)} — {FormatTime(end)}\n{highlight.Transcript}"
                };
                marker.MouseLeftButtonDown += (_, e) =>
                {
                    SeekToTime(start);
                    e.Handled = true;
                };

                var menu = new ContextMenu();
                var saveHighlight = new MenuItem { Header = "Сохранить AI-фрагмент на ПК" };
                saveHighlight.Click += async (_, _) =>
                {
                    await SaveSegmentAsync(new RecordingTimelineSegment
                    {
                        CategoryName = string.IsNullOrWhiteSpace(highlight.ClipTitle)
                            ? "AI_Highlight" : highlight.ClipTitle,
                        StartSeconds = highlight.StartSeconds,
                        EndSeconds = highlight.EndSeconds
                    });
                };
                menu.Items.Add(saveHighlight);
                marker.ContextMenu = menu;

                Canvas.SetLeft(marker, left);
                Canvas.SetTop(marker, 126);
                _timelineCanvas.Children.Add(marker);
            }

            foreach (var segment in _timeline.Segments.OrderBy(s => s.StartSeconds))
            {
                var start = Math.Max(0, segment.StartSeconds);
                var end = Math.Max(start, segment.EndSeconds);
                var left = start / duration * width;
                var segmentWidth = Math.Max(3, (end - start) / duration * width);
                segmentWidth = Math.Min(segmentWidth, Math.Max(3, width - left));
                var color = IsHexColor(segment.ColorHex) ? segment.ColorHex! : "#7567D8";
                var block = new Border
                {
                    Width = segmentWidth,
                    Height = 54,
                    Background = Brush(color),
                    CornerRadius = new CornerRadius(8),
                    BorderBrush = Brush(Darken(color)),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 0, 8, 0),
                    Child = new TextBlock
                    {
                        Text = segment.CategoryName,
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Brushes.White,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                    ToolTip = $"{segment.CategoryName}\n{FormatTime(start)} — {FormatTime(end)}\nНажмите, чтобы перейти к началу"
                };
                var contextMenu = new ContextMenu();

                var saveItem = new MenuItem
                {
                    Header = "Сохранить фрагмент на ПК"
                };

                saveItem.Click += async (_, _) =>
                {
                    await SaveSegmentAsync(segment);
                };

                contextMenu.Items.Add(saveItem);
                block.ContextMenu = contextMenu;

                Canvas.SetLeft(block, left + 1);
                Canvas.SetTop(block, 54);
                _timelineCanvas.Children.Add(block);
            }
            RenderPlayhead();
        }

        private void RenderPlayhead()
        {
            // Удаляем предыдущий индикатор позиции и рисуем новый поверх дорожки
            var oldMarkers = _timelineCanvas.Children.OfType<FrameworkElement>()
                .Where(x => Equals(x.Tag, "playhead")).ToList();
            foreach (var old in oldMarkers)
                _timelineCanvas.Children.Remove(old);
            if (_timelineCanvas.Width <= 0) return;
            var x = Math.Max(0, Math.Min(_durationSeconds, _positionSlider.Value)) /
                    Math.Max(1, _durationSeconds) * _timelineCanvas.Width;
            var marker = new Line
            {
                X1 = x,
                X2 = x,
                Y1 = 26,
                Y2 = 176,
                Stroke = Brush("#EF476F"),
                StrokeThickness = 2.5,
                IsHitTestVisible = false,
                Tag = "playhead"
            };
            _timelineCanvas.Children.Add(marker);
            var head = new Ellipse
            {
                Width = 12,
                Height = 12,
                Fill = Brush("#EF476F"),
                Stroke = Brushes.White,
                StrokeThickness = 1.5,
                IsHitTestVisible = false,
                Tag = "playhead"
            };
            Canvas.SetLeft(head, x - 5.5);
            Canvas.SetTop(head, 21);
            _timelineCanvas.Children.Add(head);
        }

        private void UpdateStatus()
        {
            var count = _timeline.Segments.Count;
            var aiCount = _timeline.AIHighlights?.Count ?? 0;
            _statusText.Text = count == 0 && aiCount == 0
                ? "Для этой записи пока нет разметки. Нажмите «Найти хайлайты», чтобы запустить AI-анализ."
                : $"Категорий: {count}     •     AI-хайлайтов: {aiCount}     •     Длительность: {FormatTime(_durationSeconds)}";
        }

        private static Button MakeButton(string text, string background, string foreground) => new()
        {
            Content = text,
            Padding = new Thickness(12, 7, 12, 7),
            Background = Brush(background),
            Foreground = Brush(foreground),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };

        private static bool IsHexColor(string? value) =>
            !string.IsNullOrWhiteSpace(value) &&
            System.Text.RegularExpressions.Regex.IsMatch(value, "^#[0-9A-Fa-f]{6}$");

        private static string Darken(string hex)
        {
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(hex);
                return $"#{(byte)(c.R * .78):X2}{(byte)(c.G * .78):X2}{(byte)(c.B * .78):X2}";
            }
            catch { return "#5549A8"; }
        }

        private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));

        private static string FormatTime(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) seconds = 0;
            var time = TimeSpan.FromSeconds(seconds);
            return time.TotalHours >= 1 ? time.ToString(@"hh\:mm\:ss") : time.ToString(@"mm\:ss");
        }

        private static string MakeSafeFileName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "Clip";

            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var safe = new string(value
                .Select(c => invalid.Contains(c) ? '_' : c)
                .ToArray());

            return safe.Length > 80 ? safe[..80] : safe;
        }

        private async Task SaveSegmentAsync(RecordingTimelineSegment segment)
        {
            if (!File.Exists(_videoPath))
            {
                MessageBox.Show("Файл видео не найден.");
                return;
            }

            double start = Math.Max(0, segment.StartSeconds);
            double duration = segment.EndSeconds - start;

            if (duration <= 0.1)
            {
                MessageBox.Show("У сегмента пока нет доступной длительности.");
                return;
            }

            var dialog = new SaveFileDialog
            {
                Title = "Сохранить фрагмент",
                Filter = "Видео MP4 (*.mp4)|*.mp4",
                FileName = $"{MakeSafeFileName(segment.CategoryName)}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp4"
            };

            if (dialog.ShowDialog() != true)
                return;

            const string ffmpegPath = @"C:\Program Files\ffmpeg\bin\ffmpeg.exe";

            if (!File.Exists(ffmpegPath))
            {
                MessageBox.Show("FFmpeg не найден.");
                return;
            }

            var info = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };

            info.ArgumentList.Add("-y");
            info.ArgumentList.Add("-ss");
            info.ArgumentList.Add(start.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            info.ArgumentList.Add("-i");
            info.ArgumentList.Add(_videoPath);
            info.ArgumentList.Add("-t");
            info.ArgumentList.Add(duration.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            info.ArgumentList.Add("-map");
            info.ArgumentList.Add("0:v:0");
            info.ArgumentList.Add("-map");
            info.ArgumentList.Add("0:a?");
            info.ArgumentList.Add("-c:v");
            info.ArgumentList.Add("libx264");
            info.ArgumentList.Add("-preset");
            info.ArgumentList.Add("veryfast");
            info.ArgumentList.Add("-crf");
            info.ArgumentList.Add("20");
            info.ArgumentList.Add("-c:a");
            info.ArgumentList.Add("aac");
            info.ArgumentList.Add("-movflags");
            info.ArgumentList.Add("+faststart");
            info.ArgumentList.Add(dialog.FileName);

            try
            {
                using var process = Process.Start(info);

                if (process == null)
                    throw new Exception("Не удалось запустить FFmpeg.");

                string error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();

                if (process.ExitCode != 0)
                    throw new Exception(error);

                MessageBox.Show(
                    $"Фрагмент сохранён:\n{dialog.FileName}",
                    "Готово",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Не удалось сохранить фрагмент:\n{ex.Message}",
                    "Ошибка",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
    }
}
