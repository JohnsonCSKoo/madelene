using System.Diagnostics;

namespace Madelene.Storage;

/// <summary>
/// Test hook for crash and fault testing (tools/Madelene.CrashTest). Off unless the environment variable
/// <c>MADELENE_FAULT</c> is set when the process starts, as <c>point:n:action</c>: on the n-th time the write path
/// reaches <c>point</c>, <c>crash</c> terminates the process at once (no finally blocks, no flushes, like a kill)
/// and <c>diskfull</c> throws the IOException Windows raises when the disk is full. When the variable is not set,
/// <see cref="Hit"/> is a read of one static field.
/// </summary>
internal static class FaultInjection
{
    private static readonly Config? s_config = Parse(Environment.GetEnvironmentVariable("MADELENE_FAULT"));
    private static int s_hits;

    private sealed record Config(string Point, int N, string Action);

    /// <summary>The fault points, in write-path order. The crash test picks from these.</summary>
    public static readonly string[] Points =
    [
        "file.write",             // creating any durable file (segment files, tombstones)
        "segment.before-publish", // segment files complete, before the directory is renamed into place
        "seal.before-publish",    // a seal's segments built, before they join the index state
        "tombstones.write",       // writing a tombstone generation
        "manifest.before-save",   // tombstones written, manifest not yet replaced
        "manifest.after-save",    // manifest replaced, obsolete tombstone files not yet deleted
        "compaction.before-swap", // merged segment built, before it replaces its inputs
        "compaction.after-swap",  // inputs replaced and manifest saved, input directories not yet deleted
    ];

    /// <summary>Unit tests: called at every point (may throw). Scope it to the test's own threads or index.</summary>
    internal static Action<string>? TestOverride;

    public static void Hit(string point)
    {
        TestOverride?.Invoke(point);
        var config = s_config;
        if (config == null || config.Point != point || Interlocked.Increment(ref s_hits) != config.N)
            return;
        if (config.Action == "crash")
        {
            Console.Error.WriteLine($"MADELENE_FAULT: crash at {point} (hit {config.N})");
            Process.GetCurrentProcess().Kill();
            Thread.Sleep(Timeout.Infinite);
        }

        throw new IOException($"There is not enough space on the disk. (MADELENE_FAULT at {point})", unchecked((int)0x80070070));
    }

    private static Config? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var parts = value.Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[1], out var n) || n < 1 || parts[2] is not ("crash" or "diskfull"))
            throw new ArgumentException($"MADELENE_FAULT must be point:n:crash|diskfull, got '{value}'.");
        return new Config(parts[0], n, parts[2]);
    }
}
