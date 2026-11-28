
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace TwichNarezki.Services
{
    public class RecorderService
    {
        private Process? _process;

        private const string BaseSaveFolder =
            @"D:\TwichNarezki\Recordings";

        private const string StreamlinkPath =
            @"C:\Program Files\Streamlink\bin\streamlink.exe";

        private const string FfmpegPath =
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe";

        /*  private static readonly HashSet<string> AllowedChannels =
              new(StringComparer.OrdinalIgnoreCase)
              {
                  "t2x2",
                  "dangar",
                  "sasvot"
              };*/

        private static readonly string StreamersJsonPath =
    Path.Combine(
        AppContext.BaseDirectory,
        "Resources",
        "streamers.json");

        private static HashSet<string> GetAllowedChannels()
        {
            if (!File.Exists(StreamersJsonPath))
                throw new FileNotFoundException(
                    "Файл streamers.json не найден.",
                    StreamersJsonPath);

            string json = File.ReadAllText(StreamersJsonPath);

            using JsonDocument document = JsonDocument.Parse(json);

            var channels = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            if (!document.RootElement.TryGetProperty(
                "streamers", out JsonElement streamers))
            {
                throw new InvalidOperationException(
                    "В streamers.json отсутствует массив streamers.");
            }

            foreach (JsonElement streamer in streamers.EnumerateArray())
            {
                if (streamer.TryGetProperty(
                    "login", out JsonElement login))
                {
                    string? channel = login.GetString();

                    if (!string.IsNullOrWhiteSpace(channel))
                        channels.Add(channel.Trim());
                }
            }

            return channels;
        }

        public bool IsRecording =>
            _process != null && !_process.HasExited;

        public string? CurrentFile { get; private set; }

        public string RecordingsFolder => BaseSaveFolder;

        private string GetChannelFolder(string channel)
        {
            if (!GetAllowedChannels().Contains(channel))
                throw new InvalidOperationException(
                    "Этот канал отсутствует в списке разрешённых.");

            return Path.Combine(BaseSaveFolder, channel);
        }

        // ==========================================
        // START RECORDING
        // ==========================================

        public void StartRecording(string channel)
        {
            if (IsRecording)
                throw new InvalidOperationException(
                    "Запись уже запущена.");

            if (!File.Exists(StreamlinkPath))
                throw new FileNotFoundException(
                    "Streamlink не найден.", StreamlinkPath);

            string saveFolder = GetChannelFolder(channel);

            Directory.CreateDirectory(saveFolder);

            string fileName =
                $"{channel}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.ts";

            CurrentFile = Path.Combine(saveFolder, fileName);

            var startInfo = new ProcessStartInfo
            {
                FileName = StreamlinkPath,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            startInfo.ArgumentList.Add(
                $"https://www.twitch.tv/{channel}");

            startInfo.ArgumentList.Add("best");
            startInfo.ArgumentList.Add("-o");
            startInfo.ArgumentList.Add(CurrentFile);

            try
            {
                _process = Process.Start(startInfo);

                if (_process == null)
                    throw new InvalidOperationException(
                        "Не удалось запустить Streamlink.");
            }
            catch
            {
                _process?.Dispose();
                _process = null;
                CurrentFile = null;
                throw;
            }
        }

        // ==========================================
        // STOP RECORDING
        // ==========================================

        public async Task<string?> StopRecordingAsync()
        {
            if (_process == null)
                return null;

            Process process = _process;
            _process = null;

            try
            {
                if (!process.HasExited)
                {
                    try
                    {
                        await process.WaitForExitAsync()
                            .WaitAsync(TimeSpan.FromSeconds(3));
                    }
                    catch (TimeoutException)
                    {
                        process.Kill(true);
                        await process.WaitForExitAsync();
                    }
                }
            }
            finally
            {
                process.Dispose();
            }

            string? recordingFile = CurrentFile;
            CurrentFile = null;

            if (string.IsNullOrWhiteSpace(recordingFile) ||
                !File.Exists(recordingFile))
                return null;

            if (!File.Exists(FfmpegPath))
                throw new FileNotFoundException(
                    "FFmpeg не найден.", FfmpegPath);

            string mp4File =
                Path.ChangeExtension(recordingFile, ".mp4");

            var ffmpeg = new ProcessStartInfo
            {
                FileName = FfmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            ffmpeg.ArgumentList.Add("-y");
            ffmpeg.ArgumentList.Add("-i");
            ffmpeg.ArgumentList.Add(recordingFile);
            ffmpeg.ArgumentList.Add("-c");
            ffmpeg.ArgumentList.Add("copy");
            ffmpeg.ArgumentList.Add("-movflags");
            ffmpeg.ArgumentList.Add("+faststart");
            ffmpeg.ArgumentList.Add(mp4File);

            using var conversion = Process.Start(ffmpeg);

            if (conversion == null)
                throw new InvalidOperationException(
                    "Не удалось запустить FFmpeg.");

            await conversion.WaitForExitAsync();

            if (conversion.ExitCode != 0 || !File.Exists(mp4File))
            {
                throw new InvalidOperationException(
                    "Ошибка создания MP4.");
            }

            // Удаляем исходный TS после успешной конвертации.
            try
            {
                File.Delete(recordingFile);
            }
            catch (IOException)
            {
                // Если удалить не удалось, MP4 всё равно сохранён.
            }

            return mp4File;

            return mp4File;
        }

        // ==========================================
        // GET RECORDINGS
        // ==========================================

        public List<RecordingItem> GetRecordings()
        {
            Directory.CreateDirectory(BaseSaveFolder);

            foreach (string channel in GetAllowedChannels())
            {
                Directory.CreateDirectory(
                    Path.Combine(BaseSaveFolder, channel));
            }

            return Directory.GetFiles(
                    BaseSaveFolder,
                    "*.mp4",
                    SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTime)
                .Select(file => new RecordingItem
                {
                    FileName = file.Name,
                    FilePath = file.FullName,
                    CreatedAt = file.LastWriteTime,
                    SizeBytes = file.Length
                })
                .ToList();
        }

        // ==========================================
        // OPEN RECORDING
        // ==========================================

        public void OpenRecording(string filePath)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException(
                    "Видео не найдено.", filePath);

            Process.Start(new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true
            });
        }

        // ==========================================
        // DELETE RECORDING
        // ==========================================

        public void DeleteRecording(string filePath)
        {
            string fullPath = Path.GetFullPath(filePath);
            string baseFolder = Path.GetFullPath(BaseSaveFolder);

            string? directory = Path.GetDirectoryName(fullPath);

            if (directory == null ||
                !string.Equals(
                    Path.GetDirectoryName(directory),
                    baseFolder,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Нельзя удалить файл за пределами папок записей.");
            }

            string channel = Path.GetFileName(directory);

            if (!GetAllowedChannels().Contains(channel))
                throw new InvalidOperationException(
                    "Неизвестная папка канала.");

            if (!string.Equals(
                Path.GetExtension(fullPath),
                ".mp4",
                StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Можно удалять только MP4-файлы.");
            }

            if (!File.Exists(fullPath))
                throw new FileNotFoundException(
                    "Видео не найдено.", fullPath);

            File.Delete(fullPath);
        }
    }

    public class RecordingItem
    {
        public string FileName { get; set; } = "";

        public string FilePath { get; set; } = "";

        public DateTime CreatedAt { get; set; }

        public long SizeBytes { get; set; }

        public string DisplayDate =>
            CreatedAt.ToString("dd.MM.yyyy HH:mm");

        public string DisplaySize =>
            $"{SizeBytes / 1024d / 1024d:F1} МБ";
    }
}
