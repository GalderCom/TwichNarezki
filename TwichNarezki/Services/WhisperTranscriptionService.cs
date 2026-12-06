
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TwichNarezki.Services
{
    public sealed class WhisperTranscriptionService
    {
        private const string PythonPath =
            @"D:\TwichNarezki\.venv\Scripts\python.exe";

        private const string ScriptPath =
            @"D:\TwichNarezki\AI\Worker\whisper_service.py";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        public async Task<WhisperTranscriptionResult> TranscribeAsync(
            string audioPath,
            CancellationToken cancellationToken = default)
        {
            if (!File.Exists(PythonPath))
                throw new FileNotFoundException(
                    "Не найден Python из виртуального окружения.",
                    PythonPath);

            if (!File.Exists(ScriptPath))
                throw new FileNotFoundException(
                    "Не найден скрипт Whisper.",
                    ScriptPath);

            if (!File.Exists(audioPath))
                throw new FileNotFoundException(
                    "Аудиофайл не найден.",
                    audioPath);

            string outputPath = Path.ChangeExtension(
                audioPath, ".transcript.json");

            var startInfo = new ProcessStartInfo
            {
                FileName = PythonPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            startInfo.ArgumentList.Add(ScriptPath);
            startInfo.ArgumentList.Add(audioPath);
            startInfo.ArgumentList.Add(outputPath);

            using var process = new Process
            {
                StartInfo = startInfo
            };

            if (!process.Start())
                throw new InvalidOperationException(
                    "Не удалось запустить Whisper.");

            Task<string> stdoutTask =
                process.StandardOutput.ReadToEndAsync();

            Task<string> stderrTask =
                process.StandardError.ReadToEndAsync();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Процесс мог уже завершиться.
                }

                throw;
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    "Ошибка распознавания Whisper:\n" + stderr +
                    "\n" + stdout);
            }

            if (!File.Exists(outputPath))
            {
                throw new FileNotFoundException(
                    "Whisper завершился, но JSON не создан.",
                    outputPath);
            }

            string json = await File.ReadAllTextAsync(
                outputPath, cancellationToken);

            var result =
                JsonSerializer.Deserialize<WhisperTranscriptionResult>(
                    json, JsonOptions);

            if (result == null)
                throw new InvalidOperationException(
                    "Не удалось прочитать результат Whisper.");

            return result;
        }
    }

    public sealed class WhisperTranscriptionResult
    {
        public string Language { get; set; } = "";

        public double Duration { get; set; }

        public List<WhisperTranscriptSegment> Segments { get; set; } = new();
    }

    public sealed class WhisperTranscriptSegment
    {
        public double Start { get; set; }

        public double End { get; set; }

        public string Text { get; set; } = "";

        public List<WhisperWordTimestamp> Words { get; set; } = new();
    }

    public sealed class WhisperWordTimestamp
    {
        public double Start { get; set; }

        public double End { get; set; }

        public string Word { get; set; } = "";

        public double Probability { get; set; }
    }
}
