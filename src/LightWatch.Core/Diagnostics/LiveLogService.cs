// File: Project-LightWatch-App/src/LightWatch.Core/Diagnostics/LiveLogService.cs
// Purpose: Thread-safe bounded ring-buffer log engine powering Phase 2.3 Advanced Log Mode
//          (Phase 1 PowerShell-style live feed with timestamps, categories, Direct/Relayed
//          match verification, PTR hostnames, and friend/party events).

using System.Text;

namespace LightWatch.Core.Diagnostics;

public sealed record LiveLogEntry(
    DateTime TimestampUtc,
    string Category,
    string Message)
{
    public string TimeLocal => TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
    public string FormattedLine => $"[{TimeLocal}][{Category}] {Message}";
}

public sealed class LiveLogService
{
    public const int DefaultCapacity = 2000;

    private readonly object _lock = new();
    private readonly Queue<LiveLogEntry> _entries;
    private readonly int _capacity;

    public event Action<LiveLogEntry>? EntryAdded;

    public LiveLogService(int capacity = DefaultCapacity)
    {
        _capacity = Math.Clamp(capacity, 100, 10000);
        _entries = new Queue<LiveLogEntry>(_capacity);
    }

    public int Count
    {
        get { lock (_lock) { return _entries.Count; } }
    }

    public void Log(string category, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        var entry = new LiveLogEntry(
            DateTime.UtcNow,
            string.IsNullOrWhiteSpace(category) ? "Runtime" : category.Trim(),
            message.Trim());

        lock (_lock)
        {
            if (_entries.Count >= _capacity)
            {
                _entries.Dequeue();
            }
            _entries.Enqueue(entry);
        }

        EntryAdded?.Invoke(entry);
    }

    public LiveLogEntry[] GetSnapshot(string? categoryFilter = null)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(categoryFilter) ||
                categoryFilter.Equals("All", StringComparison.OrdinalIgnoreCase))
            {
                return _entries.ToArray();
            }

            return _entries
                .Where(e => e.Category.Equals(categoryFilter, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
        }
    }

    public string ExportPlainText(string? categoryFilter = null)
    {
        LiveLogEntry[] lines = GetSnapshot(categoryFilter);
        var sb = new StringBuilder(lines.Length * 72);
        foreach (LiveLogEntry e in lines)
        {
            sb.AppendLine(e.FormattedLine);
        }
        return sb.ToString();
    }
}