
using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TwichNarezki.Services
{
    public sealed class AIModelManager
    {
        private readonly HttpClient _httpClient;

        public string ModelName { get; }

        public AIModelManager(
            string modelName = "qwen3:8b",
            string baseUrl = "http://localhost:11434")
        {
            ModelName = modelName;

            _httpClient = new HttpClient
            {
                BaseAddress = new Uri(baseUrl),
                Timeout = TimeSpan.FromMinutes(5)
            };
        }

        public async Task<bool> IsAvailableAsync(
            CancellationToken cancellationToken = default)
        {
            try
            {
                using var response = await _httpClient.GetAsync(
                    "/api/tags",
                    cancellationToken);

                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public async Task<string> GenerateAsync(
            string prompt,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(prompt))
                throw new ArgumentException(
                    "Запрос к AI не может быть пустым.",
                    nameof(prompt));

            var request = new
            {
                model = ModelName,
                prompt,
                stream = false,
                options = new
                {
                    temperature = 0.3,
                    num_ctx = 4096
                }
            };

            using var response = await _httpClient.PostAsJsonAsync(
                "/api/generate",
                request,
                cancellationToken);

            response.EnsureSuccessStatusCode();

            var result = await response.Content.ReadFromJsonAsync<OllamaResponse>(
                cancellationToken: cancellationToken);

            if (result == null || string.IsNullOrWhiteSpace(result.Response))
                throw new InvalidOperationException(
                    "Ollama вернула пустой ответ.");

            return result.Response.Trim();
        }

        private sealed class OllamaResponse
        {
            public string? Response { get; set; }
        }
    }
}
