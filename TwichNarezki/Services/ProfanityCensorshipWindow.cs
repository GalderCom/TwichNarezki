using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TwichNarezki.Services;

namespace TwichNarezki
{
    public sealed class ProfanityCensorshipWindow : Window
    {
        private const string FfmpegPath = @"C:\Program Files\ffmpeg\bin\ffmpeg.exe";
        private readonly string _videoPath;
        private readonly double _clipStart;
        private readonly double _clipEnd;
        private readonly Action<double>? _seek;
        private readonly StackPanel _wordsPanel = new();
        private readonly TextBlock _status = new();
        private readonly Button _applyButton = new();
        private readonly List<ProfanityWord> _detected = new();

        private static readonly string[] ProfanityRoots =
        {
            "бля", "бляд", "еб", "еба", "ебл", "ху", "пизд",
            "залуп", "гандон", "сука", "сук", "шлюх", "дроч",
            "манда", "нах", "пох", "охуе", "заеб", "выеб",
            "уеб", "долбо", "муд", "чмо"
        };

        public ProfanityCensorshipWindow(
            string videoPath,
            double clipStart,
            double clipEnd,
            Action<double>? seek = null)
        {
            _videoPath = videoPath;
            _clipStart = Math.Max(0, clipStart);
            _clipEnd = Math.Max(_clipStart, clipEnd);
            _seek = seek;

            Title = "Цензура речи";
            Width = 560;
            Height = 650;
            MinWidth = 460;
            MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = Brushes.White;

            BuildInterface();
            Loaded += async (_, _) => await DetectWordsAsync();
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
                Text = $"Проверяется выбранный фрагмент: {Format(_clipStart)} — {Format(_clipEnd)}. Снимите отметку с ошибочно распознанных слов.",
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
            var close = new Button { Content = "Закрыть", Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0) };
            close.Click += (_, _) => Close();
            buttons.Children.Add(close);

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

        private async Task DetectWordsAsync()
        {
            try
            {
                _applyButton.IsEnabled = false;
                _status.Text = "Извлекаю звук и распознаю речь на GPU...";
                var audioService = new AudioExtractionService();
                string wavPath = await audioService.ExtractAudioAsync(_videoPath);
                WhisperTranscriptionResult transcription;
                try
                {
                    transcription = await new WhisperTranscriptionService().TranscribeAsync(wavPath);
                }
                finally
                {
                    try { if (File.Exists(wavPath)) File.Delete(wavPath); } catch { }
                    try
                    {
                        string jsonPath = Path.ChangeExtension(wavPath, ".transcript.json");
                        if (File.Exists(jsonPath)) File.Delete(jsonPath);
                    }
                    catch { }
                }

                _detected.Clear();
                foreach (var word in transcription.Segments
                    .SelectMany(s => s.Words ?? new List<WhisperWordTimestamp>())
                    .Where(w => w.End > w.Start && w.Start < _clipEnd && w.End > _clipStart))
                {
                    string normalized = Normalize(word.Word);
                    if (ProfanityRoots.Any(root => normalized.Contains(root, StringComparison.Ordinal)))
                    {
                        _detected.Add(new ProfanityWord
                        {
                            Start = Math.Max(_clipStart, word.Start),
                            End = Math.Min(_clipEnd, word.End),
                            Text = word.Word.Trim(),
                            Probability = word.Probability
                        });
                    }
                }

                RenderDetectedWords();
                _status.Text = _detected.Count == 0
                    ? "Нецензурные слова в выбранном фрагменте не найдены."
                    : $"Найдено совпадений: {_detected.Count}. Проверьте список перед экспортом.";
                _applyButton.IsEnabled = _detected.Count > 0;
            }
            catch (Exception ex)
            {
                _status.Text = "Ошибка распознавания: " + ex.Message;
                MessageBox.Show(this, ex.Message, "Ошибка цензуры", MessageBoxButton.OK, MessageBoxImage.Error);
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
                    Tag = word
                };
                listen.Click += (_, _) => _seek?.Invoke(word.Start);
                Grid.SetColumn(listen, 1);
                row.Children.Add(listen);
                _wordsPanel.Children.Add(row);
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
                MessageBox.Show(this, "Не выбрано ни одного слова для цензуры.");
                return;
            }
            if (!File.Exists(FfmpegPath))
            {
                MessageBox.Show(this, "FFmpeg не найден: " + FfmpegPath);
                return;
            }

            var dialog = new SaveFileDialog
            {
                Title = "Сохранить цензурированный фрагмент",
                Filter = "Видео MP4 (*.mp4)|*.mp4",
                FileName = "censored_clip.mp4"
            };
            if (dialog.ShowDialog(this) != true)
                return;

            try
            {
                _applyButton.IsEnabled = false;
                _status.Text = "Создаю цензурированную копию...";
                string expression = string.Join("+", selected.Select(w =>
                {
                    double start = Math.Max(0, w.Start - _clipStart - 0.06);
                    double end = Math.Max(start + 0.08, w.End - _clipStart + 0.08);
                    return $"between(t\\,{start.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)}\\,{end.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)})";
                }));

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
                Add(_clipStart.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Add("-i");
                Add(_videoPath);
                Add("-t");
                Add((_clipEnd - _clipStart).ToString(System.Globalization.CultureInfo.InvariantCulture));
                Add("-filter_complex");
                Add($"[0:a]volume=0:enable='{expression}'[clean];sine=frequency=1000:sample_rate=48000:duration={(_clipEnd - _clipStart).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)},volume=0.22:enable='{expression}'[beep];[clean][beep]amix=inputs=2:duration=first:dropout_transition=0[aout]");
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
                MessageBox.Show(this, $"Готово:\n{dialog.FileName}", "Цензура", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                _status.Text = "Ошибка экспорта.";
                MessageBox.Show(this, ex.Message, "Ошибка экспорта", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _applyButton.IsEnabled = true;
            }
        }

        private static string Normalize(string value)
        {
            string normalized = value.ToLowerInvariant().Replace('ё', 'е');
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
