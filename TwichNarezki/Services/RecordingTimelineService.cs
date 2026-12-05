
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TwichNarezki.Services;

public sealed class RecordingTimelineSegment
{
    public string CategoryName { get; set; } = "";
    public string CategoryId { get; set; } = "";
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public string ColorHex { get; set; } = "#808080";

    public TimeSpan Start => TimeSpan.FromSeconds(StartSeconds);
    public TimeSpan End => TimeSpan.FromSeconds(EndSeconds);
}

public sealed class AIHighlightSegment
{
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public string Transcript { get; set; } = "";
    public string EventType { get; set; } = "Неизвестно";
    public string Emotion { get; set; } = "Неизвестно";
    public int InterestScore { get; set; }
    public string Description { get; set; } = "";
    public string ClipTitle { get; set; } = "";
}

public sealed class RecordingTimelineDocument
{
    public string ChannelLogin { get; set; } = "";
    public string VideoPath { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public double DurationSeconds { get; set; }

    public List<RecordingTimelineSegment> Segments { get; set; } = new();
    public List<AIHighlightSegment> AIHighlights { get; set; } = new();
}

public sealed class RecordingTimelineService
{
    private readonly object _sync = new();

    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private RecordingTimelineDocument? _current;
    private System.Diagnostics.Stopwatch? _stopwatch;

    private string? _activeTimelinePath;
    private CancellationTokenSource? _autosaveCts;
    private Task? _autosaveTask;

    private static readonly string[] Palette =
    {
        "#4CAF50",
        "#2196F3",
        "#FF9800",
        "#9C27B0",
        "#E91E63",
        "#00BCD4",
        "#FFC107",
        "#795548",
        "#607D8B",
        "#8BC34A"
    };

    public static string GetTimelinePath(string videoPath)
    {
        string directory = Path.GetDirectoryName(videoPath)
            ?? throw new ArgumentException("Некорректный путь к видео.");

        string name = Path.GetFileNameWithoutExtension(videoPath);

        return Path.Combine(directory, name + ".timeline.json");
    }

    public void StartRecording(string channelLogin, string initialCategory)
    {
        CancelRecording();

        lock (_sync)
        {
            _stopwatch = System.Diagnostics.Stopwatch.StartNew();

            _current = new RecordingTimelineDocument
            {
                ChannelLogin = channelLogin,
                StartedAt = DateTime.Now,
                DurationSeconds = 0
            };

            if (!string.IsNullOrWhiteSpace(initialCategory))
            {
                _current.Segments.Add(new RecordingTimelineSegment
                {
                    CategoryName = initialCategory,
                    CategoryId = "",
                    StartSeconds = 0,
                    EndSeconds = 0,
                    ColorHex = GetCategoryColor(initialCategory)
                });
            }
        }
    }

    public void AddChannelUpdate(TwitchChannelUpdateEventArgs update)
    {
        if (update == null)
            return;

        lock (_sync)
        {
            if (_current == null || _stopwatch == null)
                return;

            if (!string.Equals(
                _current.ChannelLogin,
                update.ChannelLogin,
                StringComparison.OrdinalIgnoreCase))
                return;

            string category = NormalizeCategory(update.CategoryName);

            if (string.IsNullOrWhiteSpace(category))
                return;

            double elapsed = _stopwatch.Elapsed.TotalSeconds;

            double eventTime = elapsed;

            if (update.ReceivedAt != default)
            {
                double receivedElapsed =
                    (update.ReceivedAt - _current.StartedAt).TotalSeconds;

                if (receivedElapsed >= 0)
                    eventTime = Math.Min(receivedElapsed, elapsed);
            }

            var last = _current.Segments.LastOrDefault();

            if (last != null)
            {
                eventTime = Math.Max(eventTime, last.StartSeconds);

                if (string.Equals(
                    last.CategoryName,
                    category,
                    StringComparison.OrdinalIgnoreCase))
                {
                    last.CategoryId = update.CategoryId;
                    return;
                }

                last.EndSeconds = eventTime;
            }

            _current.Segments.Add(new RecordingTimelineSegment
            {
                CategoryName = category,
                CategoryId = update.CategoryId,
                StartSeconds = eventTime,
                EndSeconds = eventTime,
                ColorHex = GetCategoryColor(category)
            });

            _current.DurationSeconds = elapsed;
        }
    }

    public void StartAutosave(string videoPath, int intervalSeconds = 15)
    {
        if (intervalSeconds < 3)
            intervalSeconds = 3;

        StopAutosave();

        lock (_sync)
        {
            if (_current == null)
                throw new InvalidOperationException("Запись таймлайна не запущена.");

            _activeTimelinePath = GetTimelinePath(videoPath);
        }

        _autosaveCts = new CancellationTokenSource();

        _autosaveTask = AutosaveLoopAsync(
            intervalSeconds,
            _autosaveCts.Token);
    }

    private async Task AutosaveLoopAsync(
        int intervalSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(intervalSeconds),
                    cancellationToken);

                await SaveProgressAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Обычная остановка автосохранения.
        }
    }

    public async Task SaveProgressAsync(
        CancellationToken cancellationToken = default)
    {
        RecordingTimelineDocument? snapshot;
        string? path;

        lock (_sync)
        {
            if (_current == null || _stopwatch == null)
                return;

            path = _activeTimelinePath;

            if (string.IsNullOrWhiteSpace(path))
                return;

            double elapsed = _stopwatch.Elapsed.TotalSeconds;

            _current.DurationSeconds = elapsed;

            var last = _current.Segments.LastOrDefault();

            if (last != null)
                last.EndSeconds = elapsed;

            snapshot = CloneDocument(_current);
        }

        await WriteAtomicAsync(path, snapshot, cancellationToken);
    }

    public async Task SaveAsync(
        string videoPath,
        TimeSpan recordedDuration)
    {
        StopAutosave();

        RecordingTimelineDocument? snapshot;
        string path = GetTimelinePath(videoPath);

        lock (_sync)
        {
            if (_current == null)
                return;

            _stopwatch?.Stop();

            double duration = Math.Max(
                0,
                recordedDuration.TotalSeconds);

            _current.VideoPath = videoPath;
            _current.DurationSeconds = duration;

            var last = _current.Segments.LastOrDefault();

            if (last != null)
                last.EndSeconds = Math.Max(
                    last.StartSeconds,
                    duration);

            snapshot = CloneDocument(_current);

            _current = null;
            _stopwatch = null;
            _activeTimelinePath = null;
        }

        await WriteAtomicAsync(path, snapshot);
    }

    public async Task SaveAIHighlightsAsync(
        string videoPath,
        IEnumerable<AIHighlightSegment> highlights,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            throw new ArgumentException("Не указан путь к видео.", nameof(videoPath));

        ArgumentNullException.ThrowIfNull(highlights);

        var document = Load(videoPath);
        document.VideoPath = videoPath;
        document.AIHighlights = highlights
            .Where(x => x.EndSeconds > x.StartSeconds)
            .OrderBy(x => x.StartSeconds)
            .Select(x => new AIHighlightSegment
            {
                StartSeconds = Math.Max(0, x.StartSeconds),
                EndSeconds = Math.Max(0, x.EndSeconds),
                Transcript = x.Transcript ?? "",
                EventType = x.EventType ?? "Неизвестно",
                Emotion = x.Emotion ?? "Неизвестно",
                InterestScore = Math.Clamp(x.InterestScore, 0, 100),
                Description = x.Description ?? "",
                ClipTitle = x.ClipTitle ?? ""
            })
            .ToList();

        await WriteAtomicAsync(
            GetTimelinePath(videoPath),
            document,
            cancellationToken);
    }

    private async Task WriteAtomicAsync(
        string path,
        RecordingTimelineDocument document,
        CancellationToken cancellationToken = default)
    {
        string? directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        string temporaryPath = path + ".tmp";

        string json = JsonSerializer.Serialize(
            document,
            _jsonOptions);

        await File.WriteAllTextAsync(
            temporaryPath,
            json,
            cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();

        if (File.Exists(path))
        {
            File.Move(temporaryPath, path, true);
        }
        else
        {
            File.Move(temporaryPath, path);
        }
    }

    public RecordingTimelineDocument Load(string videoPath)
    {
        string path = GetTimelinePath(videoPath);

        if (!File.Exists(path))
        {
            return new RecordingTimelineDocument
            {
                VideoPath = videoPath
            };
        }

        try
        {
            string json = File.ReadAllText(path);

            var document =
                JsonSerializer.Deserialize<RecordingTimelineDocument>(
                    json,
                    _jsonOptions);

            if (document == null)
                return new RecordingTimelineDocument
                {
                    VideoPath = videoPath
                };

            document.VideoPath = videoPath;
            document.Segments ??= new List<RecordingTimelineSegment>();
            document.AIHighlights ??= new List<AIHighlightSegment>();

            document.DurationSeconds = Math.Max(
                document.DurationSeconds,
                document.Segments.Count == 0
                    ? 0
                    : document.Segments.Max(x => x.EndSeconds));

            return document;
        }
        catch
        {
            return new RecordingTimelineDocument
            {
                VideoPath = videoPath
            };
        }
    }

    public void CancelRecording()
    {
        StopAutosave();

        lock (_sync)
        {
            _stopwatch?.Stop();
            _stopwatch = null;
            _current = null;
            _activeTimelinePath = null;
        }
    }

    private void StopAutosave()
    {
        var cts = _autosaveCts;
        var task = _autosaveTask;

        _autosaveCts = null;
        _autosaveTask = null;

        if (cts == null)
            return;

        cts.Cancel();

        // Не блокируем UI-поток ожиданием задачи.
        _ = task?.ContinueWith(
            _ => cts.Dispose(),
            TaskScheduler.Default);
    }

    private static RecordingTimelineDocument CloneDocument(
        RecordingTimelineDocument source)
    {
        return new RecordingTimelineDocument
        {
            ChannelLogin = source.ChannelLogin,
            VideoPath = source.VideoPath,
            StartedAt = source.StartedAt,
            DurationSeconds = source.DurationSeconds,
            AIHighlights = (source.AIHighlights ?? new List<AIHighlightSegment>())
                .Select(x => new AIHighlightSegment
                {
                    StartSeconds = x.StartSeconds,
                    EndSeconds = x.EndSeconds,
                    Transcript = x.Transcript,
                    EventType = x.EventType,
                    Emotion = x.Emotion,
                    InterestScore = x.InterestScore,
                    Description = x.Description,
                    ClipTitle = x.ClipTitle
                }).ToList(),
            Segments = source.Segments.Select(x =>
                new RecordingTimelineSegment
                {
                    CategoryName = x.CategoryName,
                    CategoryId = x.CategoryId,
                    StartSeconds = x.StartSeconds,
                    EndSeconds = x.EndSeconds,
                    ColorHex = x.ColorHex
                }).ToList()
        };
    }

    private static string NormalizeCategory(string? category)
    {
        return string.IsNullOrWhiteSpace(category)
            ? ""
            : category.Trim();
    }

    public bool TryGetCurrentSnapshot(out RecordingTimelineDocument snapshot)
    {
        lock (_sync)
        {
            if (_current == null || _stopwatch == null)
            {
                snapshot = new RecordingTimelineDocument();
                return false;
            }

            double elapsed = _stopwatch.Elapsed.TotalSeconds;

            _current.DurationSeconds = elapsed;

            var last = _current.Segments.LastOrDefault();

            if (last != null)
                last.EndSeconds = Math.Max(last.StartSeconds, elapsed);

            snapshot = CloneDocument(_current);
            return true;
        }
    }

    private static string GetCategoryColor(string category)
    {
        uint hash = 2166136261;

        foreach (char c in category.ToLowerInvariant())
        {
            hash ^= c;
            hash *= 16777619;
        }

        return Palette[hash % (uint)Palette.Length];
    }
}
