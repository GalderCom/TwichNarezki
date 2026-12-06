using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TwichNarezki.Services
{
    public sealed class AudioExtractionService
    {
        private const string FfmpegPath =
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe";

        public async Task<string> ExtractAudioAsync(
            string videoPath,
            CancellationToken cancellationToken = default)
        {
            if (!File.Exists(FfmpegPath))
                throw new FileNotFoundException("Не найден FFmpeg.", FfmpegPath);

            if (!File.Exists(videoPath))
                throw new FileNotFoundException("Видеозапись не найдена.", videoPath);

            using IDisposable mediaLease =
                await BackgroundWorkCoordinator.EnterMediaAsync(cancellationToken);

            string outputPath = Path.ChangeExtension(videoPath, ".wav");

            var startInfo = new ProcessStartInfo
            {
                FileName = FfmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            startInfo.ArgumentList.Add("-y");
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(videoPath);
            startInfo.ArgumentList.Add("-vn");
            startInfo.ArgumentList.Add("-ac");
            startInfo.ArgumentList.Add("1");
            startInfo.ArgumentList.Add("-ar");
            startInfo.ArgumentList.Add("16000");
            startInfo.ArgumentList.Add("-c:a");
            startInfo.ArgumentList.Add("pcm_s16le");
            startInfo.ArgumentList.Add(outputPath);

            using var process = new Process { StartInfo = startInfo };

            if (!process.Start())
                throw new InvalidOperationException("Не удалось запустить FFmpeg.");

            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch
            {
                // На некоторых системах изменение приоритета запрещено.
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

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
                    // Процесс уже мог завершиться.
                }

                throw;
            }

            string stderr = await stderrTask;
            await stdoutTask;

            if (process.ExitCode != 0)
                throw new InvalidOperationException("Ошибка извлечения аудио:\n" + stderr);

            if (!File.Exists(outputPath))
                throw new FileNotFoundException("FFmpeg не создал WAV-файл.", outputPath);

            return outputPath;
        }
    }
}
