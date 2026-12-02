using System.Runtime.InteropServices;

namespace Madelene.Storage;

/// <summary>
/// Asks the OS to read many small ranges of memory-mapped files in one go, ahead of use. Rescoring reads one 768-byte
/// int8 vector per candidate from files that are larger than RAM at scale (77 GB at 100M rows), so a cold query pays a
/// page fault per candidate, one at a time per thread; a single batched request lets the OS issue the reads
/// concurrently. It is a hint only: failures are ignored, and the data is the same either way.
/// Windows only (PrefetchVirtualMemory, kernel32); elsewhere it does nothing.
/// </summary>
internal static unsafe class MemoryPrefetch
{
    private const long PageSize = 4096;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryRangeEntry
    {
        public nint VirtualAddress;
        public nuint NumberOfBytes;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int PrefetchVirtualMemory(nint process, nuint numberOfEntries, MemoryRangeEntry* entries, uint flags);

    /// <summary>
    /// Prefetches the given (address, bytes) ranges. Pass them in ascending address order (per mapping) so neighbouring
    /// ranges merge into one page-aligned entry.
    /// </summary>
    public static void Prefetch(ReadOnlySpan<(nint Address, int Bytes)> ranges)
    {
        if (!OperatingSystem.IsWindows() || ranges.Length == 0)
            return;
        var entries = new MemoryRangeEntry[ranges.Length];
        var count = 0;
        long start = -1, end = -1;
        foreach (var (address, bytes) in ranges)
        {
            var s = (long)address & ~(PageSize - 1);
            var e = ((long)address + bytes + PageSize - 1) & ~(PageSize - 1);
            if (start >= 0 && s >= start && s <= end)
            {
                end = System.Math.Max(end, e);
                continue;
            }

            if (start >= 0)
                entries[count++] = new MemoryRangeEntry { VirtualAddress = (nint)start, NumberOfBytes = (nuint)(end - start) };
            start = s;
            end = e;
        }

        entries[count++] = new MemoryRangeEntry { VirtualAddress = (nint)start, NumberOfBytes = (nuint)(end - start) };
        try
        {
            fixed (MemoryRangeEntry* p = entries)
                PrefetchVirtualMemory(-1 /* current process */, (nuint)count, p, 0);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            // Older Windows without the API: rescoring just faults pages in as it goes.
        }
    }
}
