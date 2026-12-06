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
        private readonly TextBox _segmentStartBox = new();
        private readonly TextBox _segmentEndBox = new();
        private readonly TextBox _segmentTitleBox = new();
        private RecordingTimelineSegment? _selectedSegment;
        private double _pixelsPerSecond = 1;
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
            Background = Brush("#F3F5F8");

            var root = new Grid { Margin = new Thickness(18, 14, 18, 16), Background = Brush("#F3F5F8") };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(270) });

            var header = new Grid { Margin = new Thickness(2, 0, 2, 12) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var titleStack = new StackPanel();
            titleStack.Children.Add(new TextBlock
            {
                Text = "ВИДЕО РЕДАКТОР", FontSize = 11, FontWeight = FontWeights.Bold,
                Foreground = Brush("#687386")
            });
            titleStack.Children.Add(new TextBlock
            {
                Text = System.IO.Path.GetFileName(_videoPath), FontSize = 19,
                FontWeight = FontWeights.SemiBold, Foreground = Brush("#202938"),
                Margin = new Thickness(0, 3, 0, 0)
            });
            header.Children.Add(titleStack);

            var analyzeButton = MakeButton("✦  Найти хайлайты", "#EAF1FC", "#245FAE");
            analyzeButton.Padding = new Thickness(16, 9, 16, 9);
            analyzeButton.Margin = new Thickness(0, 0, 10, 0);
            analyzeButton.VerticalAlignment = VerticalAlignment.Center;
            analyzeButton.IsEnabled = !_isRecordingSource;
            analyzeButton.ToolTip = _isRecordingSource
                ? "AI-анализ станет доступен после завершения записи"
                : "Распознать речь и найти интересные моменты";
            analyzeButton.Click += async (_, _) => await AnalyzeHighlightsAsync();
            Grid.SetColumn(analyzeButton, 1);
            header.Children.Add(analyzeButton);

            var censorButton = MakeButton("✦  Цензура", "#FFF1E8", "#A94D18");
            censorButton.Padding = new Thickness(14, 9, 14, 9);
            censorButton.Margin = new Thickness(0, 0, 10, 0);
            censorButton.VerticalAlignment = VerticalAlignment.Center;
            censorButton.ToolTip = "Найти нецензурные слова и заменить их бипом";
            censorButton.Click += (_, _) => OpenCensorshipWindow();
            Grid.SetColumn(censorButton, 2);
            header.Children.Add(censorButton);

            var backButton = MakeButton("←  К записям", "#FFFFFF", "#3D4858");
            backButton.BorderBrush = Brush("#D8DEE8");
            backButton.BorderThickness = new Thickness(1);
            backButton.Padding = new Thickness(16, 9, 16, 9);
            backButton.VerticalAlignment = VerticalAlignment.Center;
            backButton.Click += (_, _) => RequestClose?.Invoke(this, EventArgs.Empty);
            Grid.SetColumn(backButton, 3);
            header.Children.Add(backButton);
            root.Children.Add(header);

            var workspace = new Grid();
            workspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
            workspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var segmentPanel = new Border
            {
                Background = Brushes.White, CornerRadius = new CornerRadius(10),
                BorderBrush = Brush("#DDE3EC"), BorderThickness = new Thickness(1),
                Padding = new Thickness(16), Margin = new Thickness(0, 0, 14, 0)
            };
            var segmentStack = new StackPanel();
            segmentStack.Children.Add(new TextBlock
            {
                Text = "СОХРАНЕНИЕ СЕГМЕНТА", FontSize = 11, FontWeight = FontWeights.Bold,
                Foreground = Brush("#526176"), Margin = new Thickness(0, 0, 0, 16)
            });
            AddPanelLabel(segmentStack, "НАЧАЛО");
            ConfigureSegmentInput(_segmentStartBox, "00:00:00");
            segmentStack.Children.Add(_segmentStartBox);
            AddPanelLabel(segmentStack, "КОНЕЦ");
            ConfigureSegmentInput(_segmentEndBox, "00:00:00");
            segmentStack.Children.Add(_segmentEndBox);
            AddPanelLabel(segmentStack, "НАЗВАНИЕ КЛИПА");
            ConfigureSegmentInput(_segmentTitleBox, "Мой клип");
            segmentStack.Children.Add(_segmentTitleBox);
            var durationHint = new TextBlock
            {
                Text = "Выбери участок на таймлайне или введи время вручную.",
                FontSize = 11, Foreground = Brush("#7B8798"),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 14)
            };
            segmentStack.Children.Add(durationHint);
            var saveButton = MakeButton("Сохранить выбранный сегмент  →", "#3478D4", "#FFFFFF");
            saveButton.HorizontalContentAlignment = HorizontalAlignment.Center;
            saveButton.Padding = new Thickness(10, 12, 10, 12);
            saveButton.Click += async (_, _) => await SaveSelectedSegmentAsync();
            segmentStack.Children.Add(saveButton);
            segmentPanel.Child = segmentStack;
            Grid.SetColumn(segmentPanel, 0);
            workspace.Children.Add(segmentPanel);

            var previewColumn = new Grid();
            previewColumn.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            previewColumn.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var previewShell = new Border
            {
                Background = Brush("#101318"), CornerRadius = new CornerRadius(10),
                BorderBrush = Brush("#D4DAE4"), BorderThickness = new Thickness(1),
                Padding = new Thickness(1), ClipToBounds = true, Child = _videoView
            };
            _videoView.HorizontalAlignment = HorizontalAlignment.Stretch;
            _videoView.VerticalAlignment = VerticalAlignment.Stretch;
            previewColumn.Children.Add(previewShell);

            var transport = new Grid
            {
                Height = 58, Margin = new Thickness(0, 9, 0, 0),
                Background = Brushes.White
            };
            transport.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            transport.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            transport.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            transport.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var playButton = new Button
            {
                Width = 40, Height = 40, Margin = new Thickness(8, 0, 14, 0),
                Background = Brush("#3478D4"), Foreground = Brushes.White,
                BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
                Content = _playButtonText, FontSize = 17, FontWeight = FontWeights.Bold
            };
            playButton.Click += (_, _) => TogglePlayback();
            transport.Children.Add(playButton);

            _positionSlider.Minimum = 0;
            _positionSlider.Maximum = Math.Max(1, _durationSeconds);
            _positionSlider.VerticalAlignment = VerticalAlignment.Center;
            _positionSlider.Margin = new Thickness(0, 0, 14, 0);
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
            _timeText.FontSize = 12;
            _timeText.Foreground = Brush("#394557");
            _timeText.VerticalAlignment = VerticalAlignment.Center;
            _timeText.Margin = new Thickness(0, 0, 10, 0);
            Grid.SetColumn(_timeText, 2);
            transport.Children.Add(_timeText);

            var volumePanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            volumePanel.Children.Add(new TextBlock
            {
                Text = "Громкость", FontSize = 10, Foreground = Brush("#687386"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0)
            });
            var volumeSlider = new Slider
            {
                Minimum = 0, Maximum = 100, Value = 100, Width = 82,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Громкость предпросмотра"
            };
            volumeSlider.ValueChanged += (_, _) =>
            {
                if (_previewPlayer != null)
                    _previewPlayer.Volume = (int)volumeSlider.Value;
            };
            volumePanel.Children.Add(volumeSlider);
            Grid.SetColumn(volumePanel, 3);
            transport.Children.Add(volumePanel);
            Grid.SetRow(transport, 1);
            previewColumn.Children.Add(transport);
            Grid.SetColumn(previewColumn, 1);
            workspace.Children.Add(previewColumn);
            Grid.SetRow(workspace, 1);
            root.Children.Add(workspace);

            var timelineCard = new Border
            {
                Background = Brushes.White, CornerRadius = new CornerRadius(10),
                BorderBrush = Brush("#DDE3EC"), BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 11, 14, 8), Margin = new Thickness(0, 12, 0, 0)
            };
            var timelineGrid = new Grid();
            timelineGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            timelineGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            timelineGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            timelineCard.Child = timelineGrid;

            var timelineHeader = new Grid { Margin = new Thickness(1, 0, 1, 8) };
            timelineHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            timelineHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var labels = new StackPanel();
            labels.Children.Add(new TextBlock
            {
                Text = "ТАЙМЛАЙН", FontSize = 11, FontWeight = FontWeights.Bold,
                Foreground = Brush("#354256")
            });
            labels.Children.Add(new TextBlock
            {
                Text = "Категории Twitch и AI-хайлайты · прокрутка по всей записи",
                FontSize = 10, Foreground = Brush("#7B8798"), Margin = new Thickness(0, 2, 0, 0)
            });
            timelineHeader.Children.Add(labels);

            var zoomPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var zoomOut = MakeButton("−", "#F0F3F8", "#3E4B5D");
            zoomOut.Width = 30; zoomOut.Height = 28; zoomOut.Padding = new Thickness(0);
            zoomOut.Click += (_, _) => _zoomSlider.Value = Math.Max(_zoomSlider.Minimum, _zoomSlider.Value - 1);
            zoomPanel.Children.Add(zoomOut);
            _zoomSlider.Minimum = 1;
            _zoomSlider.Maximum = 12;
            _zoomSlider.Value = 1;
            _zoomSlider.Width = 125;
            _zoomSlider.Margin = new Thickness(8, 0, 8, 0);
            _zoomSlider.VerticalAlignment = VerticalAlignment.Center;
            _zoomSlider.ValueChanged += (_, _) => RenderTimeline();
            zoomPanel.Children.Add(_zoomSlider);
            var zoomIn = MakeButton("+", "#F0F3F8", "#3E4B5D");
            zoomIn.Width = 30; zoomIn.Height = 28; zoomIn.Padding = new Thickness(0);
            zoomIn.Click += (_, _) => _zoomSlider.Value = Math.Min(_zoomSlider.Maximum, _zoomSlider.Value + 1);
            zoomPanel.Children.Add(zoomIn);
            Grid.SetColumn(zoomPanel, 1);
            timelineHeader.Children.Add(zoomPanel);
            timelineGrid.Children.Add(timelineHeader);

            _timelineCanvas.Height = 184;
            _timelineCanvas.VerticalAlignment = VerticalAlignment.Top;
            _timelineCanvas.Background = Brush("#FAFBFD");
            _timelineCanvas.Cursor = Cursors.Hand;
            _timelineCanvas.MouseLeftButtonDown += TimelineCanvas_MouseLeftButtonDown;
            _timelineCanvas.MouseMove += TimelineCanvas_MouseMove;
            _timelineCanvas.MouseLeftButtonUp += TimelineCanvas_MouseLeftButtonUp;
            _timelineCanvas.LostMouseCapture += (_, _) => _isTimelineDragging = false;
            // Горизонтальная навигация должна оставаться доступной всегда:
            // при увеличении масштаба длинная запись шире viewport.
            _timelineScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Visible;
            _timelineScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _timelineScroll.CanContentScroll = false;
            _timelineScroll.HorizontalContentAlignment = HorizontalAlignment.Left;
            _timelineScroll.PanningMode = PanningMode.HorizontalOnly;
            _timelineScroll.Content = _timelineCanvas;

            // Колёсико над таймлайном прокручивает его по горизонтали.
            // Shift + колёсико даёт более мелкий шаг навигации.
            _timelineScroll.PreviewMouseWheel += (_, e) =>
            {
                if (_timelineScroll.ScrollableWidth <= 0)
                    return;

                double direction = e.Delta > 0 ? -1 : 1;
                double step = Keyboard.IsKeyDown(Key.LeftShift) ||
                              Keyboard.IsKeyDown(Key.RightShift)
                    ? 90
                    : 240;

                _timelineScroll.ScrollToHorizontalOffset(
                    Math.Max(0, Math.Min(_timelineScroll.ScrollableWidth,
                        _timelineScroll.HorizontalOffset + direction * step)));
                e.Handled = true;
            };

            _timelineScroll.SizeChanged += (_, _) => RenderTimeline();
            Grid.SetRow(_timelineScroll, 1);
            timelineGrid.Children.Add(_timelineScroll);

            _statusText.FontSize = 10;
            _statusText.Foreground = Brush("#748195");
            _statusText.Margin = new Thickness(1, 6, 0, 0);
            Grid.SetRow(_statusText, 2);
            timelineGrid.Children.Add(_statusText);
            UpdateStatus();
            Grid.SetRow(timelineCard, 2);
            root.Children.Add(timelineCard);
            Content = root;
        }

        private static void AddPanelLabel(Panel panel, string text)
        {
            panel.Children.Add(new TextBlock
            {
                Text = text, FontSize = 9, FontWeight = FontWeights.Bold,
                Foreground = Brush("#7B8798"), Margin = new Thickness(0, 10, 0, 5)
            });
        }

        private static void ConfigureSegmentInput(TextBox box, string placeholder)
        {
            box.Text = placeholder;
            box.Height = 36;
            box.Padding = new Thickness(9, 7, 9, 7);
            box.FontSize = 13;
            box.Foreground = Brush("#263244");
            box.Background = Brush("#FBFCFE");
            box.BorderBrush = Brush("#DCE2EB");
            box.BorderThickness = new Thickness(1);
            box.VerticalContentAlignment = VerticalAlignment.Center;
        }

        private void SelectSegment(RecordingTimelineSegment segment)
        {
            _selectedSegment = segment;
            _segmentStartBox.Text = FormatTime(segment.StartSeconds);
            _segmentEndBox.Text = FormatTime(segment.EndSeconds);
            _segmentTitleBox.Text = segment.CategoryName;
            RenderTimeline();
        }

        private bool IsSelectedSegment(double start, double end, string title)
        {
            if (_selectedSegment == null)
                return false;

            return Math.Abs(_selectedSegment.StartSeconds - start) < 0.15 &&
                   Math.Abs(_selectedSegment.EndSeconds - end) < 0.15 &&
                   string.Equals(_selectedSegment.CategoryName, title, StringComparison.Ordinal);
        }

        private static bool TryParseSegmentTime(string value, out double seconds)
        {
            seconds = 0;
            if (!TimeSpan.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var time) &&
                !TimeSpan.TryParse(value, out time))
                return false;
            seconds = Math.Max(0, time.TotalSeconds);
            return true;
        }

        private async Task SaveSelectedSegmentAsync()
        {
            if (!TryParseSegmentTime(_segmentStartBox.Text, out var start) ||
                !TryParseSegmentTime(_segmentEndBox.Text, out var end) ||
                end <= start)
            {
                MessageBox.Show("Проверь время начала и окончания. Используй формат ЧЧ:ММ:СС или ММ:СС.",
                    "Некорректный сегмент", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var segment = new RecordingTimelineSegment
            {
                CategoryName = string.IsNullOrWhiteSpace(_segmentTitleBox.Text) ? "Clip" : _segmentTitleBox.Text.Trim(),
                StartSeconds = start,
                EndSeconds = Math.Min(end, _durationSeconds > 0 ? _durationSeconds : end)
            };
            if (segment.EndSeconds <= segment.StartSeconds)
            {
                MessageBox.Show("Конец сегмента выходит за длительность записи.");
                return;
            }
            await SaveSegmentAsync(segment);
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

        private void OpenCensorshipWindow()
        {
            if (_isRecordingSource)
            {
                MessageBox.Show("Цензура доступна после завершения записи.",
                    "Цензура", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!TryParseSegmentTime(_segmentStartBox.Text, out var start) ||
                !TryParseSegmentTime(_segmentEndBox.Text, out var end) ||
                end <= start)
            {
                MessageBox.Show("Сначала выбери сегмент на таймлайне или укажи корректные начало и конец.",
                    "Цензура", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var window = new ProfanityCensorshipWindow(
                _videoPath, start, end, SeekToTime)
            {
                Owner = Window.GetWindow(this)
            };
            window.ShowDialog();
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
            if (_timelineScroll.ViewportWidth <= 0)
                return;

            var duration = Math.Max(1, _durationSeconds);
            var viewportWidth = Math.Max(800, _timelineScroll.ViewportWidth);
            var oldPixelsPerSecond = Math.Max(0.0001, _pixelsPerSecond);
            var oldOffsetSeconds = _timelineScroll.HorizontalOffset / oldPixelsPerSecond;

            // На первом уровне вся запись помещается в видимую ширину.
            // Каждый следующий уровень увеличивает детализацию и включает прокрутку.
            var fitPixelsPerSecond = viewportWidth / duration;
            _pixelsPerSecond = fitPixelsPerSecond * Math.Pow(1.7, _zoomSlider.Value - 1);
            var width = Math.Max(viewportWidth, duration * _pixelsPerSecond);
            _timelineCanvas.Width = width;
            _timelineCanvas.HorizontalAlignment = HorizontalAlignment.Left;
            _timelineCanvas.Children.Clear();

            var targetTickSeconds = 85 / _pixelsPerSecond;
            var magnitude = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(0.001, targetTickSeconds))));
            var normalized = targetTickSeconds / magnitude;
            var tickSeconds = (normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 5 ? 5 : 10) * magnitude;

            for (double t = 0; t <= duration; t += tickSeconds)
            {
                var x = t * _pixelsPerSecond;
                _timelineCanvas.Children.Add(new Line
                {
                    X1 = x, X2 = x, Y1 = 29, Y2 = 170,
                    Stroke = Brush("#E2E7EF"), StrokeThickness = 1
                });
                var tick = new TextBlock
                {
                    Text = FormatTime(t), FontSize = 10,
                    Foreground = Brush("#667386"), FontFamily = new FontFamily("Consolas")
                };
                Canvas.SetLeft(tick, Math.Min(x + 4, width - 48));
                Canvas.SetTop(tick, 5);
                _timelineCanvas.Children.Add(tick);
            }

            var track = new Border
            {
                Width = width, Height = 70, Background = Brush("#F0F3F8"),
                CornerRadius = new CornerRadius(7), BorderBrush = Brush("#DDE3EC"),
                BorderThickness = new Thickness(1), IsHitTestVisible = false
            };
            Canvas.SetLeft(track, 0); Canvas.SetTop(track, 46);
            _timelineCanvas.Children.Add(track);

            var aiTrack = new Border
            {
                Width = width, Height = 25, Background = Brush("#F3F0FA"),
                CornerRadius = new CornerRadius(6), BorderBrush = Brush("#E3DDF1"),
                BorderThickness = new Thickness(1), IsHitTestVisible = false
            };
            Canvas.SetLeft(aiTrack, 0); Canvas.SetTop(aiTrack, 122);
            _timelineCanvas.Children.Add(aiTrack);

            var aiLabel = new TextBlock
            {
                Text = "AI", FontSize = 9, FontWeight = FontWeights.Bold,
                Foreground = Brush("#7463A9"), IsHitTestVisible = false
            };
            Canvas.SetLeft(aiLabel, 7); Canvas.SetTop(aiLabel, 127);
            _timelineCanvas.Children.Add(aiLabel);

            foreach (var highlight in (_timeline.AIHighlights ?? new System.Collections.Generic.List<AIHighlightSegment>())
                .Where(h => h.EndSeconds > h.StartSeconds).OrderBy(h => h.StartSeconds))
            {
                var start = Math.Max(0, highlight.StartSeconds);
                var end = Math.Max(start, Math.Min(duration, highlight.EndSeconds));
                var left = start * _pixelsPerSecond;
                var markerWidth = Math.Max(5, (end - start) * _pixelsPerSecond);
                markerWidth = Math.Min(markerWidth, Math.Max(5, width - left));
                string aiColor = highlight.InterestScore >= 80 ? "#E85D75" :
                    highlight.InterestScore >= 60 ? "#E69A36" : "#8878CC";
                string aiTitle = string.IsNullOrWhiteSpace(highlight.ClipTitle) ? "AI_Highlight" : highlight.ClipTitle;
                bool aiSelected = IsSelectedSegment(highlight.StartSeconds, highlight.EndSeconds, aiTitle);
                var marker = new Border
                {
                    Width = markerWidth, Height = 17, Background = Brush(aiColor),
                    CornerRadius = new CornerRadius(4),
                    BorderBrush = aiSelected ? Brush("#172B4D") : Brush(Darken(aiColor)),
                    BorderThickness = aiSelected ? new Thickness(3) : new Thickness(1),
                    Cursor = Cursors.Hand,
                    ToolTip = $"{highlight.ClipTitle}\n{highlight.EventType} • {highlight.Emotion}\nИнтересность: {highlight.InterestScore}/100\n{FormatTime(start)} — {FormatTime(end)}\n{highlight.Transcript}"
                };
                marker.MouseLeftButtonDown += (_, e) =>
                {
                    SelectSegment(new RecordingTimelineSegment
                    {
                        CategoryName = aiTitle,
                        StartSeconds = highlight.StartSeconds, EndSeconds = highlight.EndSeconds
                    });
                    SeekToTime(start);
                    e.Handled = true;
                };
                var menu = new ContextMenu();
                var saveHighlight = new MenuItem { Header = "Сохранить AI-фрагмент на ПК" };
                saveHighlight.Click += async (_, _) => await SaveSegmentAsync(new RecordingTimelineSegment
                {
                    CategoryName = string.IsNullOrWhiteSpace(highlight.ClipTitle) ? "AI_Highlight" : highlight.ClipTitle,
                    StartSeconds = highlight.StartSeconds, EndSeconds = highlight.EndSeconds
                });
                menu.Items.Add(saveHighlight);
                marker.ContextMenu = menu;
                Canvas.SetLeft(marker, left); Canvas.SetTop(marker, 126);
                _timelineCanvas.Children.Add(marker);
            }

            foreach (var segment in _timeline.Segments.OrderBy(s => s.StartSeconds))
            {
                var start = Math.Max(0, segment.StartSeconds);
                var end = Math.Max(start, Math.Min(duration, segment.EndSeconds));
                var left = start * _pixelsPerSecond;
                var segmentWidth = Math.Max(3, (end - start) * _pixelsPerSecond);
                segmentWidth = Math.Min(segmentWidth, Math.Max(3, width - left));
                var color = IsHexColor(segment.ColorHex) ? segment.ColorHex! : "#7567D8";
                bool isSelected = IsSelectedSegment(segment.StartSeconds, segment.EndSeconds, segment.CategoryName);
                var block = new Border
                {
                    Width = segmentWidth, Height = 54, Background = Brush(color),
                    CornerRadius = new CornerRadius(6),
                    BorderBrush = isSelected ? Brush("#14243D") : Brush(Darken(color)),
                    BorderThickness = isSelected ? new Thickness(3) : new Thickness(1),
                    Padding = new Thickness(9, 0, 7, 0),
                    Cursor = Cursors.Hand,
                    Child = new TextBlock
                    {
                        Text = segment.CategoryName, FontSize = 11,
                        FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                    ToolTip = $"{segment.CategoryName}\n{FormatTime(start)} — {FormatTime(end)}\nНажмите, чтобы выбрать сегмент"
                };
                block.MouseLeftButtonDown += (_, e) =>
                {
                    SelectSegment(segment);
                    SeekToTime(start);
                    e.Handled = true;
                };
                var contextMenu = new ContextMenu();
                var saveItem = new MenuItem { Header = "Сохранить фрагмент на ПК" };
                saveItem.Click += async (_, _) => await SaveSegmentAsync(segment);
                contextMenu.Items.Add(saveItem);
                block.ContextMenu = contextMenu;
                Canvas.SetLeft(block, left + 1); Canvas.SetTop(block, 54);
                _timelineCanvas.Children.Add(block);
            }

            RenderPlayhead();

            // Восстанавливаем тот же временной участок после изменения масштаба
            // и ждём пересчёта extent/viewport самим ScrollViewer.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                double targetOffset = oldOffsetSeconds * _pixelsPerSecond;
                double maxOffset = Math.Max(0, _timelineScroll.ScrollableWidth);
                _timelineScroll.ScrollToHorizontalOffset(
                    Math.Max(0, Math.Min(maxOffset, targetOffset)));
            }));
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
