
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace TwichNarezki.Services;

public sealed class SegmentedRecordingService : IAsyncDisposable
{
    private const int SegmentSeconds = 10;

    private readonly string _streamlinkPath =
        @"C:\Program Files\Streamlink\bin\streamlink.exe";

    private readonly string _ffmpegPath =
        @"C:\Program Files\ffmpeg\bin\ffmpeg.exe";

    private readonly string _recordingsFolder =
        @"D:\TwichNarezki\Recordings";

    private readonly SemaphoreSlim _clipLock = new(1, 1);

    private Process? _streamlink;
    private Process? _ffmpeg;
    private Task? _pumpTask;
    private Task? _monitorTask;
    private string? _sessionFolder;
    private string? _channel;
    private string? _segmentPattern;
    private string? _segmentList;
    private DateTime _startedAt;
    private bool _stopping;

    public bool IsRecording =>
        _streamlink is { HasExited: false } &&
        _ffmpeg is { HasExited: false };

    public string? CurrentFolder => _sessionFolder;

    public DateTime StartedAt => _startedAt;

    public async Task StartAsync(string channel)
    {
        if (IsRecording)
            throw new InvalidOperationException("Запись уже выполняется.");

        if (!File.Exists(_streamlinkPath))
            throw new FileNotFoundException("Не найден Streamlink.", _streamlinkPath);

        if (!File.Exists(_ffmpegPath))
            throw new FileNotFoundException("Не найден FFmpeg.", _ffmpegPath);

        if (string.IsNullOrWhiteSpace(channel))
            throw new ArgumentException("Не указан канал Twitch.", nameof(channel));

        _channel = channel.Trim().ToLowerInvariant();

        string channelFolder = Path.Combine(_recordingsFolder, _channel);
        Directory.CreateDirectory(channelFolder);

        string sessionName = $"{_channel}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}";
        _sessionFolder = Path.Combine(channelFolder, sessionName);
        Directory.CreateDirectory(_sessionFolder);

        _segmentPattern = Path.Combine(_sessionFolder, "segment_%06d.ts");
        _segmentList = Path.Combine(_sessionFolder, "segments.csv");

        _startedAt = DateTime.Now;
        _stopping = false;

        var ffmpegInfo = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        ffmpegInfo.ArgumentList.Add("-hide_banner");
        ffmpegInfo.ArgumentList.Add("-loglevel");
        ffmpegInfo.ArgumentList.Add("warning");
        ffmpegInfo.ArgumentList.Add("-i");
        ffmpegInfo.ArgumentList.Add("pipe:0");
        ffmpegInfo.ArgumentList.Add("-map");
        ffmpegInfo.ArgumentList.Add("0");
        ffmpegInfo.ArgumentList.Add("-c");
        ffmpegInfo.ArgumentList.Add("copy");
        ffmpegInfo.ArgumentList.Add("-f");
        ffmpegInfo.ArgumentList.Add("segment");
        ffmpegInfo.ArgumentList.Add("-segment_time");
        ffmpegInfo.ArgumentList.Add(SegmentSeconds.ToString(CultureInfo.InvariantCulture));
        ffmpegInfo.ArgumentList.Add("-segment_format");
        ffmpegInfo.ArgumentList.Add("mpegts");
        ffmpegInfo.ArgumentList.Add("-reset_timestamps");
        ffmpegInfo.ArgumentList.Add("1");
        ffmpegInfo.ArgumentList.Add("-segment_list");
        ffmpegInfo.ArgumentList.Add(_segmentList);
        ffmpegInfo.ArgumentList.Add("-segment_list_type");
        ffmpegInfo.ArgumentList.Add("csv");
        ffmpegInfo.ArgumentList.Add(_segmentPattern);

        _ffmpeg = new Process { StartInfo = ffmpegInfo, EnableRaisingEvents = true };

        var streamlinkInfo = new ProcessStartInfo
        {
            FileName = _streamlinkPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        streamlinkInfo.ArgumentList.Add("--stdout");
        streamlinkInfo.ArgumentList.Add($"https://www.twitch.tv/{_channel}");
        streamlinkInfo.ArgumentList.Add("best");

        _streamlink = new Process { StartInfo = streamlinkInfo, EnableRaisingEvents = true };

        try
        {
            if (!_ffmpeg.Start())
                throw new InvalidOperationException("Не удалось запустить FFmpeg.");

            if (!_streamlink.Start())
                throw new InvalidOperationException("Не удалось запустить Streamlink.");

            _pumpTask = PumpStreamAsync(
                _streamlink.StandardOutput.BaseStream,
                _ffmpeg.StandardInput.BaseStream);

            _monitorTask = MonitorErrorsAsync(
                _streamlink.StandardError,
                _ffmpeg.StandardError);
        }
        catch
        {
            await StopProcessesAsync();
            throw;
        }
    }

    private static async Task PumpStreamAsync(Stream source, Stream destination)
    {
        try
        {
            await source.CopyToAsync(destination);
        }
        finally
        {
            try
            {
                await destination.FlushAsync();
                destination.Close();
            }
            catch
            {
                // Процесс FFmpeg мог уже завершиться.
            }
        }
    }

    private static async Task MonitorErrorsAsync(
        StreamReader streamlinkErrors,
        StreamReader ffmpegErrors)
    {
        Task streamlinkTask = DrainAsync(streamlinkErrors);
        Task ffmpegTask = DrainAsync(ffmpegErrors);

        await Task.WhenAll(streamlinkTask, ffmpegTask);
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync() is not null)
        {
            // Читаем stderr, чтобы процессы не блокировались на заполненном буфере.
        }
    }

    public async Task<string> StopAsync()
    {
        if (_sessionFolder is null)
            throw new InvalidOperationException("Запись не запущена.");

        _stopping = true;

        await StopProcessesAsync();

        string outputFile = Path.Combine(
            Path.GetDirectoryName(_sessionFolder)!,
            Path.GetFileName(_sessionFolder) + ".mp4");

        await MergeSegmentsAsync(outputFile);

        return outputFile;
    }

    private async Task StopProcessesAsync()
    {
        TryKill(_streamlink);

        if (_pumpTask is not null)
        {
            try
            {
                await _pumpTask.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch
            {
                // Продолжаем завершение FFmpeg.
            }
        }

        TryKill(_ffmpeg);

        if (_streamlink is not null)
        {
            try { await _streamlink.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
        }

        if (_ffmpeg is not null)
        {
            try { await _ffmpeg.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { }
        }

        if (_monitorTask is not null)
        {
            try { await _monitorTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
        }

        _streamlink?.Dispose();
        _ffmpeg?.Dispose();

        _streamlink = null;
        _ffmpeg = null;
        _pumpTask = null;
        _monitorTask = null;
    }

    private async Task MergeSegmentsAsync(string outputFile)
    {
        if (_sessionFolder is null)
            throw new InvalidOperationException("Папка записи не найдена.");

        string[] segments = Directory.GetFiles(_sessionFolder, "segment_*.ts")
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (segments.Length == 0)
            throw new InvalidOperationException("FFmpeg не создал сегменты записи.");

        string listFile = Path.Combine(_sessionFolder, "merge_list.txt");

        var lines = segments.Select(path =>
        {
            string fullPath = Path.GetFullPath(path).Replace('\\', '/');
            fullPath = fullPath.Replace("'", "'\\''");
            return $"file '{fullPath}'";
        });

        await File.WriteAllLinesAsync(
            listFile,
            lines,
            new UTF8Encoding(false));

        var info = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };

        info.ArgumentList.Add("-y");
        info.ArgumentList.Add("-hide_banner");
        info.ArgumentList.Add("-f");
        info.ArgumentList.Add("concat");
        info.ArgumentList.Add("-safe");
        info.ArgumentList.Add("0");
        info.ArgumentList.Add("-i");
        info.ArgumentList.Add(listFile);
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("copy");
        info.ArgumentList.Add("-movflags");
        info.ArgumentList.Add("+faststart");
        info.ArgumentList.Add(outputFile);

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("Не удалось запустить FFmpeg для объединения.");

        string errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0 || !File.Exists(outputFile))
            throw new InvalidOperationException($"Ошибка объединения сегментов: {errors}");

        if (new FileInfo(outputFile).Length == 0)
            throw new InvalidOperationException("Создан пустой MP4-файл.");
    }

    public async Task<string> ExportClipAsync(
        TimeSpan start,
        TimeSpan end,
        string destinationPath)
    {
        if (_sessionFolder is null)
            throw new InvalidOperationException("Запись ещё не запускалась.");

        if (start < TimeSpan.Zero || end <= start)
            throw new ArgumentException("Некорректный диапазон клипа.");

        await _clipLock.WaitAsync();

        try
        {
            string? snapshot = _sessionFolder;
            if (snapshot is null)
                throw new InvalidOperationException("Папка записи не найдена.");

            // Экспортируем только полностью закрытые сегменты.
            string[] segments = Directory.GetFiles(snapshot, "segment_*.ts")
                .Where(IsSegmentClosed)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (segments.Length == 0)
                throw new InvalidOperationException(
                    "Пока нет завершённых сегментов. Попробуй через несколько секунд.");

            string tempFolder = Path.Combine(snapshot, "clip_temp");
            Directory.CreateDirectory(tempFolder);

            string listFile = Path.Combine(tempFolder, "clip_list.txt");
            var lines = segments.Select(path =>
            {
                string fullPath = Path.GetFullPath(path).Replace('\\', '/');
                fullPath = fullPath.Replace("'", "'\\''");
                return $"file '{fullPath}'";
            });

            await File.WriteAllLinesAsync(listFile, lines, new UTF8Encoding(false));

            string tempOutput = Path.Combine(
                tempFolder,
                Guid.NewGuid().ToString("N") + ".mp4");

            var info = new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };

            info.ArgumentList.Add("-y");
            info.ArgumentList.Add("-hide_banner");
            info.ArgumentList.Add("-ss");
            info.ArgumentList.Add(start.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            info.ArgumentList.Add("-i");
            info.ArgumentList.Add(listFile);
            info.ArgumentList.Add("-t");
            info.ArgumentList.Add((end - start).TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("copy");
            info.ArgumentList.Add("-avoid_negative_ts");
            info.ArgumentList.Add("make_zero");
            info.ArgumentList.Add(tempOutput);

            using var process = Process.Start(info)
                ?? throw new InvalidOperationException("Не удалось запустить FFmpeg.");

            // Экспорт во время стрима не должен конкурировать с записью за CPU.
            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch
            {
                // Если Windows запрещает смену приоритета, экспорт всё равно продолжается.
            }

            string errors = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            if (process.ExitCode != 0 || !File.Exists(tempOutput))
                throw new InvalidOperationException($"Не удалось создать клип: {errors}");

            string? directory = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            File.Copy(tempOutput, destinationPath, true);
            File.Delete(tempOutput);

            return destinationPath;
        }
        finally
        {
            _clipLock.Release();
        }
    }

    private static bool IsSegmentClosed(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None);

            return stream.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryKill(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
                process.Kill(true);
        }
        catch
        {
            // Процесс мог завершиться между проверкой и вызовом.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_streamlink is not null || _ffmpeg is not null)
            await StopProcessesAsync();

        _clipLock.Dispose();
    }
}
