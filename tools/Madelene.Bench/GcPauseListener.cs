using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace Madelene.Bench;

/// <summary>
/// Records every runtime suspension (GC pause) in this process from the runtime's own GC events, with the
/// collections that ran inside it, so a slow query can be matched to the pause that held it. A pause runs from
/// GCSuspendEEBegin (9) to GCRestartEEEnd (3); GCStart (1) carries the collection's generation, reason and type.
/// </summary>
internal sealed class GcPauseListener : EventListener
{
    private const string RuntimeSource = "Microsoft-Windows-DotNETRuntime";
    private const EventKeywords GcKeyword = (EventKeywords)0x1;

    private readonly object _lock = new();
    private readonly ConcurrentQueue<Pause> _pauses = new();
    private DateTime? _suspendAt;
    private List<string> _gcs = new();

    public sealed record Pause(DateTime StartUtc, double Ms, string Collections);

    public IReadOnlyCollection<Pause> Pauses => _pauses;

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == RuntimeSource)
            EnableEvents(source, EventLevel.Informational, GcKeyword);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        lock (_lock)
        {
            switch (e.EventId)
            {
                case 9: // GCSuspendEEBegin
                    _suspendAt = e.TimeStamp.ToUniversalTime();
                    _gcs = new List<string>();
                    break;
                case 1: // GCStart
                    _gcs.Add($"gen{Get(e, "Depth")} {Reason(Get(e, "Reason"))} {Type(Get(e, "Type"))} #{Get(e, "Count")}");
                    break;
                case 3: // GCRestartEEEnd
                    if (_suspendAt is { } at)
                    {
                        var end = e.TimeStamp.ToUniversalTime();
                        _pauses.Enqueue(new Pause(at, (end - at).TotalMilliseconds, string.Join("; ", _gcs)));
                    }

                    _suspendAt = null;
                    break;
            }
        }
    }

    private static string Get(EventWrittenEventArgs e, string name)
    {
        var i = e.PayloadNames?.IndexOf(name) ?? -1;
        return i >= 0 && e.Payload != null ? Convert.ToString(e.Payload[i]) ?? "?" : "?";
    }

    private static string Reason(string r) => r switch
    {
        "0" => "alloc-small", "1" => "induced", "2" => "low-memory", "3" => "empty", "4" => "alloc-large",
        "5" => "oos-soh", "6" => "oos-loh", "7" => "induced-not-forced", "8" => "internal", "9" => "induced-low-memory",
        _ => "reason" + r,
    };

    private static string Type(string t) => t switch { "0" => "blocking", "1" => "background", "2" => "foreground", _ => "type" + t };
}
