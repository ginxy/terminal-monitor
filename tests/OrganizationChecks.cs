using System.Text;
using PTerm.Shared;
using PTermCli;
using TerminalMonitor;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

string path = Path.Combine(Path.GetTempPath(), $"groups-{Guid.NewGuid()}.json");
try
{
    var first = new SessionSummary { Id = "a", CreatedAt = 1, Name = "Shell" };
    var second = new SessionSummary { Id = "b", CreatedAt = 2, Name = "Shell" };
    var groups = new SessionGroups(path);
    groups.Move([first, second], new SessionGroup("Work"));
    first.Name = "Server";
    groups = new SessionGroups(path);
    groups.Load();
    Check(groups.For(first).Name == "Work" && groups.For(first) == groups.For(second),
        "Renaming a session or reopening the monitor lost its group");
    groups.Move([first], new SessionGroup("Other"));
    Check(groups.For(second).Name == "Work", "Regrouping changed a different session");
    groups.Move([second], groups.For(first));
    groups.Move([first, second], new SessionGroup("Renamed"));
    groups.Move([first], groups.Ungrouped);
    groups = new SessionGroups(path);
    groups.Load();
    Check(groups.For(first) == groups.Ungrouped && groups.For(second).Name == "Renamed",
        "Rename or ungroup did not persist");
    Check(groups.For(new SessionSummary { Id = "b", CreatedAt = 3 }) == groups.Ungrouped,
        "A reused session ID inherited a group");
    groups.Prune([first]);
    Check(groups.For(second) == groups.Ungrouped, "Removed session retained its group");
}
finally
{
    File.Delete(path);
    File.Delete(path + ".tmp");
}

// Exercise every possible frame boundary, including inside a UTF-8 character and ESC \.
const string title = "\u001b]0;[PTerm] Zürich (abcd)\a";
const string prompt = "\u001b[32m$ \u001b[0m\u001b]8;;https://example.org\a";
var input = Encoding.UTF8.GetBytes(title + "\u001b]0;bash\a" + prompt + "\u001b]2;cwd\u001b\\done");
for (int i = 0; i <= input.Length; i++)
{
    var filter = new WindowTitleFilter("abcd");
    var output = filter.Filter(input[..i]).ToArray().Concat(filter.Filter(input[i..]).ToArray());
    Check(Encoding.UTF8.GetString(output.ToArray()) == title + prompt + "done", $"Bad output at split {i}");
}
Console.WriteLine("PASS session grouping and viewer titles");

if (args.Contains("--windows"))
    await WindowFocusChecks.RunAsync();
