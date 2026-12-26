using System.ComponentModel;
using System.IO;
using System.Text.Json;
using PTerm.Shared;

namespace TerminalMonitor;

public sealed class SessionGroup(string name) : INotifyPropertyChanged
{
    public const string DefaultName = "Ungrouped";
    public string Name { get; } = name;
    public bool IsNamed => Name != DefaultName;
    private bool _isExpanded = true;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

// Groups belong to the monitor. The daemon can keep its sessions running across GUI updates.
internal sealed class SessionGroups(string path)
{
    public SessionGroup Ungrouped { get; } = new(SessionGroup.DefaultName);
    private Dictionary<string, SessionGroup> _memberships = new();

    private static string Key(SessionSummary session) => $"{session.Id}:{session.CreatedAt}";
    public SessionGroup For(SessionSummary session) => _memberships.GetValueOrDefault(Key(session), Ungrouped);

    public void Load()
    {
        if (!File.Exists(path)) return;
        var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
        if (saved == null) return;

        // Share a group object so its expansion state survives sorting and regrouping.
        var groups = new Dictionary<string, SessionGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, name) in saved)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Equals(SessionGroup.DefaultName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!groups.TryGetValue(name, out var group))
                groups[name] = group = new SessionGroup(name);
            _memberships[key] = group;
        }
    }

    public void Move(IEnumerable<SessionSummary> sessions, SessionGroup destination)
    {
        var next = new Dictionary<string, SessionGroup>(_memberships);
        foreach (var session in sessions)
        {
            if (destination.IsNamed) next[Key(session)] = destination;
            else next.Remove(Key(session));
        }
        Save(next);
    }

    public void Prune(IEnumerable<SessionSummary> sessions)
    {
        if (_memberships.Count == 0) return;
        var keys = sessions.Select(Key).ToHashSet();
        if (_memberships.Keys.All(keys.Contains)) return;
        Save(_memberships.Where(pair => keys.Contains(pair.Key)).ToDictionary());
    }

    private void Save(Dictionary<string, SessionGroup> next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var names = next.ToDictionary(pair => pair.Key, pair => pair.Value.Name);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(names));
        File.Move(path + ".tmp", path, overwrite: true);
        _memberships = next;
    }
}
