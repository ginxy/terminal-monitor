using System.Text.Json.Serialization;

namespace PTerm.Shared;

public sealed class SessionSummary
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("shell")]
    public string Shell { get; set; } = "git-bash";

    [JsonPropertyName("cwd")]
    public string Cwd { get; set; } = string.Empty;

    [JsonPropertyName("pid")]
    public int Pid { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "running";

    [JsonPropertyName("exitCode")]
    public int? ExitCode { get; set; }

    [JsonPropertyName("createdAt")]
    public long CreatedAt { get; set; }

    [JsonPropertyName("exitedAt")]
    public long? ExitedAt { get; set; }

    [JsonPropertyName("lastActivityAt")]
    public long LastActivityAt { get; set; }

    [JsonPropertyName("attachedCount")]
    public int AttachedCount { get; set; }

    [JsonPropertyName("cols")]
    public int Cols { get; set; } = 120;

    [JsonPropertyName("rows")]
    public int Rows { get; set; } = 32;

    [JsonPropertyName("windowTitle")]
    public string WindowTitle { get; set; } = string.Empty;

    public bool IsRunning => string.Equals(Status, "running", StringComparison.OrdinalIgnoreCase);

    public string ShellDisplayName => Shell.ToLowerInvariant() switch
    {
        "git-bash" => "Git Bash",
        "powershell" => "PowerShell",
        "wsl" => "WSL Bash",
        _ => Shell
    };

    public TimeSpan GetUptime()
    {
        if (CreatedAt <= 0) return TimeSpan.Zero;
        long endMs = (!IsRunning && ExitedAt.HasValue)
            ? ExitedAt.Value
            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long diff = Math.Max(0, endMs - CreatedAt);
        return TimeSpan.FromMilliseconds(diff);
    }

    public static string FormatUptime(TimeSpan span)
    {
        if (span.TotalDays >= 1)
            return $"{(int)span.TotalDays}d {span.Hours:D2}h {span.Minutes:D2}m";
        if (span.TotalHours >= 1)
            return $"{(int)span.TotalHours:D2}h {span.Minutes:D2}m {span.Seconds:D2}s";
        return $"{span.Minutes:D2}m {span.Seconds:D2}s";
    }
}

public class SimpleResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class PingResponse : SimpleResponse
{
    [JsonPropertyName("pid")]
    public int Pid { get; set; }

    [JsonPropertyName("sessions")]
    public int Sessions { get; set; }

    [JsonPropertyName("wslAvailable")]
    public bool WslAvailable { get; set; }
}

public sealed class DaemonListResponse : SimpleResponse
{
    [JsonPropertyName("daemonPid")]
    public int DaemonPid { get; set; }

    [JsonPropertyName("sessions")]
    public List<SessionSummary> Sessions { get; set; } = new();
}

public sealed class SessionActionResponse : SimpleResponse
{
    [JsonPropertyName("session")]
    public SessionSummary? Session { get; set; }
}

public sealed class ClearExitedResponse : SimpleResponse
{
    [JsonPropertyName("removed")]
    public int Removed { get; set; }
}

public sealed class PeekResponse : SimpleResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("isAlternate")]
    public bool IsAlternate { get; set; }

    [JsonPropertyName("lines")]
    public List<string> Lines { get; set; } = new();
}

public sealed class ProcessTreeMetrics
{
    public int TotalProcessCount { get; set; }
    public bool HasActiveWorkload { get; set; }
    public string ActiveWorkloadSummary { get; set; } = "Idle";
    public long TotalWorkingSetBytes { get; set; }
    public double CpuPercent { get; set; }
    public List<string> DescendantNames { get; set; } = new();

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 MiB";
        if (bytes >= 1024L * 1024L * 1024L)
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GiB";
        return $"{bytes / (1024.0 * 1024.0):F0} MiB";
    }
}
