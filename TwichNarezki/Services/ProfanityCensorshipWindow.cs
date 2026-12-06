using Microsoft.Win32;
using LibVLCSharp.Shared;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TwichNarezki.Services;

namespace TwichNarezki
{
    public sealed class ProfanityCensorshipView : UserControl
    {
        private const string FfmpegPath = @"C:\Program Files\ffmpeg\bin\ffmpeg.exe";
        private readonly string _videoPath;
        private readonly double _clipStart;
        private double _clipEnd;
        private readonly Action<double>? _seek;
        private LibVLC? _previewVlc;
        private LibVLCSharp.Shared.MediaPlayer? _previewPlayer;
        private Media? _previewMedia;
        private double? _pendingPreviewSeek;
        private readonly StackPanel _wordsPanel = new();
        private readonly TextBlock _status = new();
        private readonly Button _applyButton = new();
        private readonly Button _retryButton = new();
        private readonly List<ProfanityWord> _detected = new();

        private static readonly JsonSerializerOptions TranscriptJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        // Корни русской ненормативной лексики, ругательств и оскорблений.
        // Сопоставление идёт по началу отдельного распознанного слова.
        // Короткие корни оставлены только там, где они характерны для мата;
        // они всё равно могут требовать ручной проверки из-за ошибок Whisper.
        private static readonly string[] ProfanityRoots =
        {
            // «Бля…»
            "бля", "бляд", "блять", "блят",

            // «Е…» и производные
            "еб", "еба", "ебл", "ебан", "ебат", "ебаш", "ебош", "ебуч",
            "ебись", "ебет", "ебёт", "еблан", "ёб", "ёба", "ёбл", "ёбан",

            // «Х…»
            "хуй", "хуя", "хуе", "хуё", "хуйн", "хуев", "хуяр", "хуес",
            "хуяч", "хуле", "хер", "херн",

            // «П…»
            "пизд", "пизж", "пиздю", "пиздоб", "пидор", "пидар", "пидр",
            "педик", "педр",

            // Сексуальные оскорбления и грубые обозначения
            "залуп", "гандон", "шлюх", "простит", "манда", "мудил",
            "мудозвон", "долбо", "дроч", "елд",

            // Оскорбления и ругательства
            "сука", "суки", "суч", "ссук", "сучар", "мудак", "мраз",
            "чмо", "гнид", "урод", "твар", "ублюд", "пид",

            // Грубые слова о физиологии
            "говн", "дерьм", "сран", "перд", "жоп", "засран",

            // Устойчивые формы и приставочные производные
            "нахуй", "нахер", "похуй", "охуе", "оху", "заеб", "выеб",
            "уеб", "наеб", "отъеб", "доеб", "разъеб", "проеб", "въеб"
        };

        public ProfanityCensorshipView(
            string videoPath,
            double clipStart = 0,
            double clipEnd = double.MaxValue,
            Action<double>? seek = null)
        {
            _videoPath = videoPath;
            _clipStart = Math.Max(0, clipStart);
            _clipEnd = Math.Max(_clipStart, clipEnd);
            _seek = seek;

            Background = Brushes.White;

            BuildInterface();
            Loaded += async (_, _) => await DetectWordsAsync();
            Unloaded += (_, _) => StopPreview();
        }

        private void BuildInterface()
        {
            var root = new Grid { Margin = new Thickness(18) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            root.Children.Add(new TextBlock
            {
                Text = "НАЙДЕННЫЕ НЕЦЕНЗУРНЫЕ СЛОВА",
                FontSize = 14, FontWeight = FontWeights.Bold,
                Foreground = Brush("#253247"), Margin = new Thickness(0, 0, 0, 7)
            });

            var hint = new TextBlock
            {
                Text = $"Запись: {Path.GetFileName(_videoPath)}. Проверяемый фрагмент: {Format(_clipStart)} — {( _clipEnd == double.MaxValue ? "вся запись" : Format(_clipEnd))}. Снимите отметку с ошибочно распознанных слов.",
                TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Foreground = Brush("#718096"), Margin = new Thickness(0, 0, 0, 12)
            };
            Grid.SetRow(hint, 1);
            root.Children.Add(hint);

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _wordsPanel,
                BorderBrush = Brush("#DCE3EC"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10)
            };
            Grid.SetRow(scroll, 2);
            root.Children.Add(scroll);

            var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            _status.Text = "Подготовка распознавания...";
            _status.Foreground = Brush("#65748A");
            _status.FontSize = 11;
            _status.Margin = new Thickness(0, 0, 0, 9);
            footer.Children.Add(_status);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            _retryButton.Content = "Перераспознать";
            _retryButton.Padding = new Thickness(12, 8, 12, 8);
            _retryButton.Margin = new Thickness(0, 0, 8, 0);
            _retryButton.Click += async (_, _) => await DetectWordsAsync(forceRetranscribe: true);
            buttons.Children.Add(_retryButton);

            _applyButton.Content = "Создать MP4 с бипами";
            _applyButton.Padding = new Thickness(16, 8, 16, 8);
            _applyButton.Background = Brush("#3478D4");
            _applyButton.Foreground = Brushes.White;
            _applyButton.BorderThickness = new Thickness(0);
            _applyButton.IsEnabled = false;
            _applyButton.Click += async (_, _) => await ExportCensoredClipAsync();
            buttons.Children.Add(_applyButton);
            footer.Children.Add(buttons);

            Grid.SetRow(footer, 3);
            root.Children.Add(footer);
            Content = root;
        }

        private async Task DetectWordsAsync(bool forceRetranscribe = false)
        {
            try
            {
                _applyButton.IsEnabled = false;
                _retryButton.IsEnabled = false;
                _status.Text = forceRetranscribe
                    ? "Принудительно запускаю новое распознавание..."
                    : "Проверяю кэш распознавания...";
                using IDisposable aiLease =
                    await BackgroundWorkCoordinator.EnterAiAsync();

                WhisperTranscriptionResult transcription =
                    await LoadOrCreateTranscriptionAsync(forceRetranscribe);

                if (_clipEnd == double.MaxValue || double.IsPositiveInfinity(_clipEnd))
                    _clipEnd = Math.Max(0.1, transcription.Duration);

                _detected.Clear();

                int inspectedWords = 0;
                foreach (var segment in transcription.Segments
                    .Where(s => s.End > _clipStart && s.Start < _clipEnd))
                {
                    var timedWords = segment.Words ?? new List<WhisperWordTimestamp>();

                    if (timedWords.Count > 0)
                    {
                        foreach (var word in timedWords)
                        {
                            if (word.End <= word.Start ||
                                word.Start >= _clipEnd ||
                                word.End <= _clipStart)
                                continue;

                            inspectedWords++;
                            AddIfProfane(
                                word.Word,
                                word.Start,
                                word.End,
                                word.Probability);
                        }
                    }
                    else
                    {
                        // Совместимость с JSON без word_timestamps:
                        // делим временной интервал сегмента между его словами.
                        var tokens = Regex.Matches(segment.Text ?? "", @"\S+")
                            .Cast<Match>()
                            .Select(m => m.Value)
                            .ToList();

                        if (tokens.Count == 0)
                            continue;

                        double tokenDuration = (segment.End - segment.Start) / tokens.Count;
                        for (int i = 0; i < tokens.Count; i++)
                        {
                            double tokenStart = segment.Start + i * tokenDuration;
                            double tokenEnd = tokenStart + tokenDuration;
                            if (tokenEnd <= _clipStart || tokenStart >= _clipEnd)
                                continue;

                            inspectedWords++;
                            AddIfProfane(tokens[i], tokenStart, tokenEnd, 0);
                        }
                    }
                }

                // Важно: не добавляем повторно приблизительные отметки для сегментов,
                // где Whisper уже вернул точные временные метки отдельных слов.
                // Иначе один и тот же мат может получить вторую, раннюю отметку.
                // Сегменты без word_timestamps уже обработаны в первом цикле.

                _detected.Sort((a, b) => a.Start.CompareTo(b.Start));
                RenderDetectedWords();
                _status.Text = _detected.Count == 0
                    ? $"Проверено слов: {inspectedWords}. Совпадений нет. Если мат произнесён, но не распознан Whisper, его можно добавить вручную в следующем обновлении."
                    : $"Проверено слов: {inspectedWords}. Найдено совпадений: {_detected.Count}. Проверьте список перед экспортом.";
                _applyButton.IsEnabled = _detected.Count > 0;
                _retryButton.IsEnabled = true;
            }
            catch (Exception ex)
            {
                _retryButton.IsEnabled = true;
                _status.Text = "Ошибка распознавания: " + ex.Message;
                MessageBox.Show( ex.Message, "Ошибка цензуры", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RenderDetectedWords()
        {
            _wordsPanel.Children.Clear();
            if (_detected.Count == 0)
            {
                _wordsPanel.Children.Add(new TextBlock
                {
                    Text = "Совпадений нет.",
                    Foreground = Brush("#718096"),
                    Margin = new Thickness(4, 8, 4, 8)
                });
                return;
            }

            foreach (var word in _detected)
            {
                var row = new Grid { Margin = new Thickness(2, 4, 2, 4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var check = new CheckBox
                {
                    IsChecked = true,
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = $"{word.Text}   [{Format(word.Start)} — {Format(word.End)}]",
                    Foreground = Brush("#263244"),
                    FontSize = 13,
                    Tag = word
                };
                row.Children.Add(check);
                var listen = new Button
                {
                    Content = "Прослушать",
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(8, 0, 0, 0),
                    Tag = word,
                    IsEnabled = true,
                    ToolTip = "Прослушать запись с момента найденного слова"
                };
                listen.Click += (_, _) => PlayWord(word.Start);
                Grid.SetColumn(listen, 1);
                row.Children.Add(listen);
                _wordsPanel.Children.Add(row);
            }
        }

        private void PlayWord(double seconds)
        {
            try
            {
                if (_seek != null)
                {
                    _seek(seconds);
                    return;
                }

                if (_previewVlc == null || _previewPlayer == null || _previewMedia == null)
                {
                    Core.Initialize();
                    _previewVlc = new LibVLC("--no-video-title-show", "--quiet");
                    _previewPlayer = new LibVLCSharp.Shared.MediaPlayer(_previewVlc)
                    {
                        Volume = 100,
                        EnableHardwareDecoding = true
                    };

                    _previewPlayer.Playing += (_, _) =>
                    {
                        if (_pendingPreviewSeek is double pending)
                        {
                            _pendingPreviewSeek = null;
                            _previewPlayer.Time = (long)(pending * 1000);
                        }
                    };

                    _previewPlayer.EncounteredError += (_, _) =>
                        Dispatcher.BeginInvoke(new Action(() =>
                            _status.Text = "Не удалось воспроизвести запись через VLC."));

                    _previewMedia = new Media(_previewVlc, new Uri(_videoPath));
                }

                if (_previewPlayer.IsPlaying)
                {
                    _previewPlayer.Time = (long)(seconds * 1000);
                }
                else
                {
                    _pendingPreviewSeek = seconds;
                    if (!_previewPlayer.Play(_previewMedia))
                        throw new InvalidOperationException("VLC не смог запустить воспроизведение.");
                }

                _status.Text = $"Воспроизведение с {Format(seconds)}";
            }
            catch (Exception ex)
            {
                _status.Text = "Ошибка воспроизведения: " + ex.Message;
                MessageBox.Show(ex.Message, "Прослушивание", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void StopPreview()
        {
            try
            {
                _previewPlayer?.Stop();
                _previewMedia?.Dispose();
                _previewMedia = null;
                _previewPlayer?.Dispose();
                _previewPlayer = null;
                _previewVlc?.Dispose();
                _previewVlc = null;
                _pendingPreviewSeek = null;
            }
            catch
            {
                // VLC может завершать декодирование в момент закрытия страницы.
            }
        }

        private async Task ExportCensoredClipAsync()
        {
            var selected = _wordsPanel.Children
                .OfType<Grid>()
                .SelectMany(g => g.Children.OfType<CheckBox>())
                .Where(c => c.IsChecked == true)
                .Select(c => (ProfanityWord)c.Tag)
                .OrderBy(w => w.Start)
                .ToList();

            if (selected.Count == 0)
            {
                MessageBox.Show( "Не выбрано ни одного слова для цензуры.");
                return;
            }
            if (!File.Exists(FfmpegPath))
            {
                MessageBox.Show( "FFmpeg не найден: " + FfmpegPath);
                return;
            }

            var dialog = new SaveFileDialog
            {
                Title = "Сохранить цензурированный фрагмент",
                Filter = "Видео MP4 (*.mp4)|*.mp4",
                FileName = "censored_clip.mp4"
            };
            if (dialog.ShowDialog(Application.Current?.MainWindow) != true)
                return;

            try
            {
                _applyButton.IsEnabled = false;
                _status.Text = "Создаю цензурированную копию...";
                // Keep the correction small: large negative offsets make the beep
                // audible before the actual word. A short envelope avoids hard clicks.
                var wordIntervals = selected.Select(w =>
                {
                    double start = Math.Max(0, w.Start - _clipStart - 0.035);
                    double end = Math.Max(start + 0.08, w.End - _clipStart + 0.035);
                    string s = start.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
                    string e = end.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
                    return (Start: s, End: e);
                }).ToList();

                string muteExpression = string.Join("+", wordIntervals.Select(interval =>
                    $"between(t\\,{interval.Start}\\,{interval.End})"));

                // 25 ms fade-in and 45 ms fade-out on each beep interval.
                // Lower frequency and amplitude make the tone less piercing.
                string beepExpression = string.Join("+", wordIntervals.Select(interval =>
                    $"if(between(t\\,{interval.Start}\\,{interval.End})\\," +
                    $"0.075*min(1\\,min((t-{interval.Start})/0.025\\,({interval.End}-t)/0.045))\\,0)"));

                var info = new ProcessStartInfo
                {
                    FileName = FfmpegPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };
                void Add(string value) => info.ArgumentList.Add(value);

                Add("-y");
                Add("-ss");
                Add(_clipStart.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
                Add("-i");
                Add(_videoPath);
                Add("-t");
                Add((_clipEnd - _clipStart).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
                Add("-filter_complex");

                string duration = (_clipEnd - _clipStart).ToString(
                    "0.000", System.Globalization.CultureInfo.InvariantCulture);

                // Explicit per-frame expressions are used instead of enable=.
                // This guarantees silence outside marked words and a smooth beep envelope.
                Add($"[0:a]asetpts=PTS-STARTPTS,volume=volume='if(gt({muteExpression},0),0,1)':eval=frame[clean];" +
                    $"sine=frequency=620:sample_rate=48000:duration={duration},lowpass=f=1100," +
                    $"volume=volume='{beepExpression}':eval=frame[beep];" +
                    "[clean][beep]amix=inputs=2:duration=first:dropout_transition=0[aout]");
                Add("-map"); Add("0:v:0");
                Add("-map"); Add("[aout]");
                Add("-c:v"); Add("libx264");
                Add("-preset"); Add("veryfast");
                Add("-crf"); Add("20");
                Add("-c:a"); Add("aac");
                Add("-movflags"); Add("+faststart");
                Add(dialog.FileName);

                using var process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить FFmpeg.");
                string error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(error);

                _status.Text = "Цензурированная копия сохранена.";
                MessageBox.Show( $"Готово:\n{dialog.FileName}", "Цензура", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                _status.Text = "Ошибка экспорта.";
                MessageBox.Show( ex.Message, "Ошибка экспорта", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _applyButton.IsEnabled = true;
            }
        }


        private async Task<WhisperTranscriptionResult> LoadOrCreateTranscriptionAsync(
            bool forceRetranscribe)
        {
            string cachePath = Path.ChangeExtension(_videoPath, ".transcript.json");
            var videoInfo = new FileInfo(_videoPath);

            if (!forceRetranscribe && File.Exists(cachePath))
            {
                var cacheInfo = new FileInfo(cachePath);
                if (cacheInfo.LastWriteTimeUtc >= videoInfo.LastWriteTimeUtc)
                {
                    try
                    {
                        string cachedJson = await File.ReadAllTextAsync(cachePath);
                        var cached = JsonSerializer.Deserialize<WhisperTranscriptionResult>(
                            cachedJson, TranscriptJsonOptions);

                        if (cached != null && cached.Duration > 0 &&
                            cached.Segments != null)
                        {
                            _status.Text = "Использую готовую транскрипцию записи...";
                            return cached;
                        }
                    }
                    catch (JsonException)
                    {
                        // Повреждённый или старый кэш будет создан заново.
                    }
                }
            }

            _status.Text = "Извлекаю звук и распознаю речь на GPU...";
            string wavPath = await new AudioExtractionService().ExtractAudioAsync(_videoPath);

            try
            {
                var transcription = await new WhisperTranscriptionService()
                    .TranscribeAsync(wavPath);

                string json = JsonSerializer.Serialize(
                    transcription, TranscriptJsonOptions);
                string tempPath = cachePath + ".tmp";
                await File.WriteAllTextAsync(tempPath, json);

                if (File.Exists(cachePath))
                    File.Move(tempPath, cachePath, true);
                else
                    File.Move(tempPath, cachePath);

                return transcription;
            }
            finally
            {
                try
                {
                    if (File.Exists(wavPath))
                        File.Delete(wavPath);
                }
                catch { }

                try
                {
                    string wavJsonPath = Path.ChangeExtension(wavPath, ".transcript.json");
                    if (File.Exists(wavJsonPath))
                        File.Delete(wavJsonPath);
                }
                catch { }
            }
        }

        private void AddSegmentTextFallback(string? text, double segmentStart, double segmentEnd)
        {
            var tokens = Regex.Matches(text ?? "", @"[\p{L}\p{M}]+")
                .Cast<Match>()
                .ToList();

            if (tokens.Count == 0 || segmentEnd <= segmentStart)
                return;

            // Если word timestamps неполные, приблизительно восстанавливаем
            // время токена внутри сегмента Whisper. Точные метки сохраняются,
            // если это слово уже пришло от Whisper.
            double duration = segmentEnd - segmentStart;
            for (int i = 0; i < tokens.Count; i++)
            {
                double start = segmentStart + duration * i / tokens.Count;
                double end = segmentStart + duration * (i + 1) / tokens.Count;
                AddIfProfane(tokens[i].Value, start, end, 0);
            }
        }

        private void AddIfProfane(
            string rawWord,
            double start,
            double end,
            double probability)
        {
            string normalized = Normalize(rawWord);
            if (normalized.Length < 2)
                return;

            bool match = ProfanityRoots.Any(root =>
                normalized.StartsWith(root, StringComparison.Ordinal));

            if (!match)
                return;

            double clippedStart = Math.Max(_clipStart, start);
            double clippedEnd = Math.Min(_clipEnd, end);
            if (clippedEnd <= clippedStart)
                return;

            // Убираем повтор, если слово уже найдено по word timestamps.
            // Сравниваем также нормализованный текст и пересечение интервалов:
            // fallback может иметь менее точные временные границы.
            if (_detected.Any(existing =>
            {
                string existingNormalized = Normalize(existing.Text);
                bool sameWord = existingNormalized == normalized;
                bool overlaps = existing.End >= clippedStart - 0.25 &&
                                existing.Start <= clippedEnd + 0.25;
                bool samePosition = Math.Abs(existing.Start - clippedStart) < 0.08 &&
                                    Math.Abs(existing.End - clippedEnd) < 0.12;
                return samePosition || (sameWord && overlaps);
            }))
                return;

            _detected.Add(new ProfanityWord
            {
                Start = clippedStart,
                End = clippedEnd,
                Text = rawWord.Trim(),
                Probability = probability
            });
        }

        private static string Normalize(string value)
        {
            // NFKC сводит совместимые Unicode-формы к обычным символам.
            // Ё и е считаются одинаковыми; удаляется пунктуация и мусор ASR.
            string normalized = (value ?? "")
                .Normalize(System.Text.NormalizationForm.FormKC)
                .ToLowerInvariant()
                .Replace('ё', 'е')
                .Replace('ъ', 'ь');

            // Whisper иногда смешивает кириллицу с визуально похожими
            // латинскими буквами. Приводим наиболее частые омоглифы.
            normalized = normalized
                .Replace('a', 'а').Replace('e', 'е')
                .Replace('o', 'о').Replace('p', 'р')
                .Replace('c', 'с').Replace('x', 'х')
                .Replace('y', 'у').Replace('k', 'к')
                .Replace('m', 'м').Replace('t', 'т')
                .Replace('b', 'в').Replace('h', 'н');

            return Regex.Replace(normalized, @"[^а-я]", "");
        }

        private static string Format(double seconds) =>
            TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"hh\:mm\:ss");

        private static SolidColorBrush Brush(string color) =>
            new((Color)ColorConverter.ConvertFromString(color));

        private sealed class ProfanityWord
        {
            public double Start { get; set; }
            public double End { get; set; }
            public string Text { get; set; } = "";
            public double Probability { get; set; }
        }
    }
}
