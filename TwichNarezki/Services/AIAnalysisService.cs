
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TwichNarezki.Services
{
    public sealed class AIAnalysisService
    {
        private readonly AIModelManager _modelManager;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        public AIAnalysisService(AIModelManager? modelManager = null)
        {
            _modelManager = modelManager ?? new AIModelManager();
        }

        public async Task<AIAnalysisResult> AnalyzeSpeechAsync(
            string transcript,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(transcript))
                throw new ArgumentException(
                    "Текст для анализа не может быть пустым.",
                    nameof(transcript));

            string prompt = $$"""
            Ты анализируешь речь Twitch-стримера и ищешь интересные моменты для клипов.

            Проанализируй текст:
            "{{transcript}}"

            Верни только JSON без Markdown и пояснений следующего формата:
            {
              "eventType": "тип события",
              "emotion": "эмоция стримера",
              "interestScore": 0,
              "description": "краткое описание момента",
              "clipTitle": "название клипа"
            }

            Правила:
            - interestScore — целое число от 0 до 100.
            - Не придумывай события, которых нет в тексте.
            - Если контекста недостаточно, укажи "Неизвестно".
            - Название клипа должно быть коротким и интересным.
            """;

            string response = await _modelManager.GenerateAsync(
                prompt,
                cancellationToken);

            string json = ExtractJson(response);

            AIAnalysisResult? result;

            try
            {
                result = JsonSerializer.Deserialize<AIAnalysisResult>(
                    json,
                    JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    "Не удалось разобрать JSON от AI: " + response,
                    ex);
            }

            if (result == null)
                throw new InvalidOperationException(
                    "AI не вернула результат анализа.");

            result.InterestScore = Math.Clamp(
                result.InterestScore, 0, 100);

            return result;
        }

        private static string ExtractJson(string response)
        {
            int start = response.IndexOf('{');
            int end = response.LastIndexOf('}');

            if (start < 0 || end <= start)
                throw new InvalidOperationException(
                    "AI не вернула JSON: " + response);

            return response.Substring(start, end - start + 1);
        }
    }

    public sealed class AIAnalysisResult
    {
        public string EventType { get; set; } = "Неизвестно";

        public string Emotion { get; set; } = "Неизвестно";

        public int InterestScore { get; set; }

        public string Description { get; set; } = "";

        public string ClipTitle { get; set; } = "";
    }
}
