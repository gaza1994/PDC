namespace Pdc.Core.Terminal;

/// <summary>
/// Spots the login shell ending: bash prints "logout" as its very last output. Only counts if nothing
/// follows it (a prompt after "logout" means an inner shell such as su ended, not the session).
/// </summary>
public sealed class LogoutWatch
{
    public enum Step { None, Nudge, GiveUp }
    public static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(400), Grace = TimeSpan.FromSeconds(2);

    private static readonly byte[] Marker = "logout\r\n"u8.ToArray();
    private readonly byte[] _tail = new byte[Marker.Length];
    private int _tailLen;
    private readonly Func<DateTime> _now;
    private DateTime _lastOutput;
    private bool _endsWithLogout, _nudged;
    private readonly object _lock = new();

    public LogoutWatch(Func<DateTime>? now = null) { _now = now ?? (() => DateTime.UtcNow); _lastOutput = _now(); }

    public void Saw(ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            _lastOutput = _now();
            _nudged = false;
            // Keep only the last few bytes, across chunk boundaries.
            if (data.Length >= _tail.Length) { data[^_tail.Length..].CopyTo(_tail); _tailLen = _tail.Length; }
            else
            {
                var keep = Math.Min(_tailLen, _tail.Length - data.Length);
                Array.Copy(_tail, _tailLen - keep, _tail, 0, keep);
                data.CopyTo(_tail.AsSpan(keep));
                _tailLen = keep + data.Length;
            }
            _endsWithLogout = _tail.AsSpan(0, _tailLen).EndsWith(Marker);
        }
    }

    public Step Check()
    {
        lock (_lock)
        {
            if (!_endsWithLogout) return Step.None;
            var quiet = _now() - _lastOutput;
            if (!_nudged && quiet >= Quiet) { _nudged = true; return Step.Nudge; }
            if (_nudged && quiet >= Quiet + Grace) return Step.GiveUp;
            return Step.None;
        }
    }
}
