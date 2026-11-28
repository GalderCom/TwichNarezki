
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TwichNarezki.Services;

public sealed class RecordingTimelineService
{
    private readonly object _sync = new();
    private readonly Stopwatch _stopwatch = new();
    private readonly List<TimelineEvent> _events = new();

    private string _channel = "";
    private DateTime _startedAt;
    private bool _isRecording;

    public bool IsRecording
    {
        get
        {
            lock (_sync)
                return _isRecording;
        }
    }

    public void StartRecording(string channel)
    {
        if (string.IsNullOrWhiteSpace(channel))
            throw new ArgumentException(
                "Не указан канал записи.",
                nameof(channel));

        lock (_sync)
        {
            _stopwatch.Reset();
            _events.Clear();

            _channel = channel.Trim();
            _startedAt = DateTime.UtcNow;

            _isRecording = true;
            _stopwatch.Start();
        }
    }

    public void AddChannelUpdate(
        TwitchChannelUpdateEventArgs update)
    {
        ArgumentNullException.ThrowIfNull(update);

        lock (_sync)
        {
            if (!_isRecording)
                return;

            _events.Add(new TimelineEvent
            {
                TimeSeconds = Math.Round(
                    _stopwatch.Elapsed.TotalSeconds, 3),

                ReceivedAt = update.ReceivedAt,

                ChannelLogin = update.ChannelLogin,
                ChannelName = update.ChannelName,

                Title = update.Title,

                CategoryId = update.CategoryId,
                CategoryName = update.CategoryName,

                EventType = "channel.update"
            });
        }
    }

    public async Task<string?> SaveAsync(
        string mp4FilePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mp4FilePath))
            throw new ArgumentException(
                "Не указан путь к MP4.",
                nameof(mp4FilePath));

        RecordingTimelineDocument document;

        lock (_sync)
        {
            if (!_isRecording)
                return null;

            _stopwatch.Stop();
            _isRecording = false;

            document = new RecordingTimelineDocument
            {
                Version = 1,
                Channel = _channel,
                StartedAtUtc = _startedAt,
                FinishedAtUtc = DateTime.UtcNow,
                DurationSeconds = Math.Round(
                    _stopwatch.Elapsed.TotalSeconds, 3),
                Events = _events.ToList()
            };
        }

        string fullMp4Path = Path.GetFullPath(mp4FilePath);

        if (!File.Exists(fullMp4Path))
        {
            throw new FileNotFoundException(
                "MP4-файл записи не найден.",
                fullMp4Path);
        }

        string jsonPath = Path.ChangeExtension(
            fullMp4Path,
            ".json");

        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition =
                JsonIgnoreCondition.WhenWritingNull
        };

        await using FileStream stream = new(
            jsonPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None);

        await JsonSerializer.SerializeAsync(
            stream,
            document,
            options,
            cancellationToken);

        return jsonPath;
    }

    public void CancelRecording()
    {
        lock (_sync)
        {
            _stopwatch.Stop();
            _stopwatch.Reset();

            _events.Clear();
            _channel = "";

            _isRecording = false;
        }
    }
}

public sealed class RecordingTimelineDocument
{
    public int Version { get; set; } = 1;

    public string Channel { get; set; } = "";

    public DateTime StartedAtUtc { get; set; }

    public DateTime FinishedAtUtc { get; set; }

    public double DurationSeconds { get; set; }

    public List<TimelineEvent> Events { get; set; } = new();
}

public sealed class TimelineEvent
{
    public double TimeSeconds { get; set; }

    public DateTime ReceivedAt { get; set; }

    public string ChannelLogin { get; set; } = "";

    public string ChannelName { get; set; } = "";

    public string Title { get; set; } = "";

    public string CategoryId { get; set; } = "";

    public string CategoryName { get; set; } = "";

    public string EventType { get; set; } = "";
}
