
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

        // Один блок текста на одну минуту записи.
        private const double AnalysisWindowSeconds = 60;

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
                throw new ArgumentException(
                    "Не указан путь к видеозаписи.",
                    nameof(videoPath));

            if (!File.Exists(videoPath))
                throw new FileNotFoundException(
                    "Видеозапись не найдена.",
                    videoPath);

            string audioPath = await _audioService.ExtractAudioAsync(
                videoPath,
                cancellationToken);

            WhisperTranscriptionResult transcription;

            try
            {
                transcription = await _whisperService.TranscribeAsync(
                    audioPath,
                    cancellationToken);
            }
            finally
            {
                // WAV большой, поэтому удаляем его после Whisper.
                try
                {
                    if (File.Exists(audioPath))
                        File.Delete(audioPath);
                }
                catch
                {
                    // Если файл занят, оставляем его на диске.
                }
            }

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
                    videoPath,
                    Array.Empty<AIHighlightSegment>(),
                    cancellationToken);
                return result;
            }

            var windows = validSegments
                .GroupBy(s => (long)Math.Floor(
                    s.Start / AnalysisWindowSeconds))
                .OrderBy(g => g.Key);

            foreach (var window in windows)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var segments = window.ToList();

                string transcript = string.Join(
                    " ",
                    segments.Select(s => s.Text.Trim()));

                if (string.IsNullOrWhiteSpace(transcript))
                    continue;

                var analysis = await _analysisService.AnalyzeSpeechAsync(
                    transcript,
                    cancellationToken);

                // Не превращаем каждую минуту речи в клип:
                // сохраняем только подтверждённые моделью содержательные события.
                if (!analysis.IsHighlight || analysis.InterestScore < 78)
                    continue;

                double windowStart = window.Key * AnalysisWindowSeconds;
                double windowEnd = Math.Min(transcription.Duration, windowStart + AnalysisWindowSeconds);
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
