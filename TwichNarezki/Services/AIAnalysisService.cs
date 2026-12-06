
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
              "isHighlight": false,
              "eventType": "тип события",
              "emotion": "эмоция стримера",
              "interestScore": 0,
              "description": "почему этот момент интересен или почему это обычная речь",
              "clipTitle": "название клипа"
            }

            Правила:
            - Ставь isHighlight=true ТОЛЬКО если в тексте есть конкретный, понятный зрителю момент: победа/поражение, неожиданная развязка, сильная реакция на событие, смешная реплика или ситуация, конфликт, важное признание, яркий игровой результат.
            - Обычный разговор, приветствия, чтение чата, междометия, отдельные эмоции без понятной причины, дыхание, кашель, чихание, шумы и случайные короткие фразы НЕ являются хайлайтами.
            - Не считай мат, громкость или эмоциональное слово сами по себе признаком хайлайта.
            - Если событие нельзя объяснить конкретно по тексту, isHighlight=false и interestScore не выше 40.
            - Для true требуется понятный контекст и законченная мысль/событие; сомневаешься — false.
            - interestScore — целое число от 0 до 100. Для сильного клипа обычно 78–100.
            - Не придумывай события, которых нет в тексте.
            - Если контекста недостаточно, укажи "Неизвестно".
            - Название клипа должно быть коротким и отражать само событие.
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
        public bool IsHighlight { get; set; }

        public string EventType { get; set; } = "Неизвестно";

        public string Emotion { get; set; } = "Неизвестно";

        public int InterestScore { get; set; }

        public string Description { get; set; } = "";

        public string ClipTitle { get; set; } = "";
    }
}
