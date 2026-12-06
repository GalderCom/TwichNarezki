using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TwichNarezki.Services
{
    public sealed class AIAnalysisPipelineService
    {
        private readonly AudioExtractionService _audioService;
        private readonly WhisperTranscriptionService _whisperService;
        private readonly AIAnalysisService _analysisService;
        private readonly RecordingTimelineService _timelineService;

        private const double AnalysisWindowSeconds = 60;

        private static readonly JsonSerializerOptions CacheJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        public AIAnalysisPipelineService(
            RecordingTimelineService? timelineService = null)
        {
            _audioService = new AudioExtractionService();
            _whisperService = new WhisperTranscriptionService();
            _analysisService = new AIAnalysisService();
            _timelineService = timelineService ?? new RecordingTimelineService();
        }

        public async Task<AIAnalysisPipelineResult> AnalyzeRecordingAsync(
            string videoPath,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(videoPath))
                throw new ArgumentException("Не указан путь к видеозаписи.", nameof(videoPath));

            if (!File.Exists(videoPath))
                throw new FileNotFoundException("Видеозапись не найдена.", videoPath);

            // Единственный тяжёлый AI-проход за раз. Запись не использует этот шлюз.
            using IDisposable aiLease = await BackgroundWorkCoordinator.EnterAiAsync(cancellationToken);

            WhisperTranscriptionResult transcription =
                await LoadOrCreateTranscriptionAsync(videoPath, cancellationToken);

            var result = new AIAnalysisPipelineResult
            {
                VideoPath = videoPath,
                Language = transcription.Language,
                DurationSeconds = transcription.Duration
            };

            var validSegments = transcription.Segments
                .Where(s => !string.IsNullOrWhiteSpace(s.Text))
                .Where(s => s.End > s.Start)
                .OrderBy(s => s.Start)
                .ToList();

            if (validSegments.Count == 0)
            {
                await _timelineService.SaveAIHighlightsAsync(
                    videoPath, Array.Empty<AIHighlightSegment>(), cancellationToken);
                return result;
            }

            var windows = validSegments
                .GroupBy(s => (long)Math.Floor(s.Start / AnalysisWindowSeconds))
                .OrderBy(g => g.Key);

            foreach (var window in windows)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var segments = window.ToList();
                string transcript = string.Join(" ", segments.Select(s => s.Text.Trim()));

                if (string.IsNullOrWhiteSpace(transcript))
                    continue;

                var analysis = await _analysisService.AnalyzeSpeechAsync(
                    transcript, cancellationToken);

                if (!analysis.IsHighlight || analysis.InterestScore < 78)
                    continue;

                double windowStart = window.Key * AnalysisWindowSeconds;
                double windowEnd = Math.Min(
                    transcription.Duration, windowStart + AnalysisWindowSeconds);
                double clipStart = Math.Max(windowStart, segments.First().Start - 8);
                double clipEnd = Math.Min(windowEnd, segments.Last().End + 8);

                if (clipEnd - clipStart < 3)
                    continue;

                result.Candidates.Add(new AIClipCandidate
                {
                    StartSeconds = clipStart,
                    EndSeconds = clipEnd,
                    Transcript = transcript,
                    Analysis = analysis
                });
            }

            await _timelineService.SaveAIHighlightsAsync(
                videoPath,
                result.Candidates.Select(candidate => new AIHighlightSegment
                {
                    StartSeconds = candidate.StartSeconds,
                    EndSeconds = candidate.EndSeconds,
                    Transcript = candidate.Transcript,
                    EventType = candidate.Analysis.EventType,
                    Emotion = candidate.Analysis.Emotion,
                    InterestScore = candidate.Analysis.InterestScore,
                    Description = candidate.Analysis.Description,
                    ClipTitle = candidate.Analysis.ClipTitle
                }),
                cancellationToken);

            return result;
        }

        private async Task<WhisperTranscriptionResult> LoadOrCreateTranscriptionAsync(
            string videoPath,
            CancellationToken cancellationToken)
        {
            string cachePath = Path.ChangeExtension(videoPath, ".transcript.json");
            var videoInfo = new FileInfo(videoPath);

            // WhisperTranscriptionService уже сохраняет JSON рядом с WAV.
            // Имя совпадает с именем исходного видео, поэтому повторное распознавание не нужно.
            if (File.Exists(cachePath))
            {
                var cacheInfo = new FileInfo(cachePath);
                if (cacheInfo.LastWriteTimeUtc >= videoInfo.LastWriteTimeUtc)
                {
                    try
                    {
                        string cachedJson = await File.ReadAllTextAsync(
                            cachePath, cancellationToken);
                        var cached = JsonSerializer.Deserialize<WhisperTranscriptionResult>(
                            cachedJson, CacheJsonOptions);

                        if (cached != null && cached.Duration > 0 &&
                            cached.Segments != null)
                            return cached;
                    }
                    catch (JsonException)
                    {
                        // Повреждённый кэш будет создан заново.
                    }
                }
            }

            string audioPath = await _audioService.ExtractAudioAsync(
                videoPath, cancellationToken);

            try
            {
                WhisperTranscriptionResult transcription =
                    await _whisperService.TranscribeAsync(
                        audioPath, cancellationToken);

                // Сохраняем единый кэш рядом с исходной записью.
                // Его повторно используют анализ хайлайтов и цензура.
                string json = JsonSerializer.Serialize(
                    transcription, CacheJsonOptions);
                string temporaryPath = cachePath + ".tmp";

                await File.WriteAllTextAsync(
                    temporaryPath, json, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();

                if (File.Exists(cachePath))
                    File.Move(temporaryPath, cachePath, true);
                else
                    File.Move(temporaryPath, cachePath);

                return transcription;
            }
            finally
            {
                try
                {
                    if (File.Exists(audioPath))
                        File.Delete(audioPath);
                }
                catch
                {
                    // Если WAV занят, оставляем его для последующей очистки.
                }

                try
                {
                    string temporaryTranscriptPath =
                        Path.ChangeExtension(audioPath, ".transcript.json");
                    if (File.Exists(temporaryTranscriptPath))
                        File.Delete(temporaryTranscriptPath);
                }
                catch
                {
                    // Общий кэш уже сохранён; временный JSON можно удалить позже.
                }
            }
        }
    }

    public sealed class AIAnalysisPipelineResult
    {
        public string VideoPath { get; set; } = "";
        public string Language { get; set; } = "";
        public double DurationSeconds { get; set; }
        public List<AIClipCandidate> Candidates { get; set; } = new();
    }

    public sealed class AIClipCandidate
    {
        public double StartSeconds { get; set; }
        public double EndSeconds { get; set; }
        public string Transcript { get; set; } = "";
        public AIAnalysisResult Analysis { get; set; } = new();
    }
}
