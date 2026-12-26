using System.Text;

namespace PTermCli;

// Prompt hooks (notably Git Bash after cd) send OSC 0/2 and replace both the
// chosen label and the ID used to focus the viewer. Keep the daemon's titles.
internal sealed class WindowTitleFilter(string sessionId)
{
    private readonly byte[] _marker = Encoding.UTF8.GetBytes($" ({sessionId})");
    private byte[] _pending = [];

    public ReadOnlyMemory<byte> Filter(byte[] frame)
    {
        if (_pending.Length > 0)
        {
            frame = [.. _pending, .. frame];
            _pending = [];
        }

        int written = 0;
        var rest = frame.AsSpan();
        while (!rest.IsEmpty)
        {
            int escape = rest.IndexOf("\x1b]"u8);
            if (escape < 0) escape = rest.Length - (rest[^1] == 0x1b ? 1 : 0);
            if (written != frame.Length - rest.Length)
                rest[..escape].CopyTo(frame.AsSpan(written));
            written += escape;
            rest = rest[escape..];
            if (rest.IsEmpty) break;

            int skip = ShellTitleLength(rest);
            if (skip < 0)
            {
                _pending = rest.ToArray();
                break;
            }
            if (skip == 0)
            {
                frame[written++] = rest[0];
                skip = 1;
            }
            rest = rest[skip..];
        }
        return frame.AsMemory(0, written);
    }

    // Return -1 for an incomplete OSC, 0 to pass through, or the number of bytes to omit.
    private int ShellTitleLength(ReadOnlySpan<byte> osc)
    {
        if (osc.Length < 4)
            return "\x1b]0;"u8.StartsWith(osc) || "\x1b]2;"u8.StartsWith(osc) ? -1 : 0;
        if (!osc.StartsWith("\x1b]0;"u8) && !osc.StartsWith("\x1b]2;"u8)) return 0;

        var body = osc[4..];
        int end = body.IndexOfAny((byte)7, (byte)0x1b);
        if (end < 0 || (end == body.Length - 1 && body[end] == 0x1b))
            return body.Length <= 8192 ? -1 : 0; // Bound buffering of malformed sequences.

        var title = body[..end];
        if (title.StartsWith("[PTerm] "u8) && title.EndsWith(_marker)) return 0;
        if (body[end] == 7) return 4 + end + 1;
        return body[end..].StartsWith("\x1b\\"u8) ? 4 + end + 2 : 0;
    }
}
