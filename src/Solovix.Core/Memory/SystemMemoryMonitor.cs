using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Solovix.Core.Models;

namespace Solovix.Core.Memory;

public interface IMemoryMonitor
{
    MemorySnapshot GetSnapshot(bool forceFresh = false);

    SafeParkDecision EvaluateSafeParking(
        MemorySnapshot snapshot,
        IReadOnlyList<LoadedModelInfo> currentlyLoaded,
        long? incomingModelBytes,
        AppSettings settings,
        string targetKey);
}

public sealed class SystemMemoryMonitor : IMemoryMonitor
{
    private readonly object _cacheGate = new();
    private MemorySnapshot? _cached;

    private readonly string _gpuQueryFile;
    private readonly string _gpuQueryArgs;
    private readonly TimeSpan _gpuQueryTimeout;

    public SystemMemoryMonitor()
        : this("nvidia-smi",
               "--query-gpu=name,memory.total,memory.free,memory.used --format=csv,noheader,nounits",
               TimeSpan.FromSeconds(2))
    {
    }

    /// <summary>The GPU query command is injectable so a hung query can be tested.</summary>
    public SystemMemoryMonitor(string gpuQueryFile, string gpuQueryArgs, TimeSpan gpuQueryTimeout)
    {
        _gpuQueryFile = gpuQueryFile;
        _gpuQueryArgs = gpuQueryArgs;
        _gpuQueryTimeout = gpuQueryTimeout;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    public MemorySnapshot GetSnapshot(bool forceFresh = false)
    {
        lock (_cacheGate)
        {
            if (!forceFresh && _cached is not null && (DateTimeOffset.UtcNow - _cached.SampledAt).TotalMilliseconds < 1000)
            {
                return _cached;
            }
        }

        var (totalRam, availRam) = ReadSystemRam();
        var (hasGpu, gpuName, totalVram, freeVram, usedVram) = ReadNvidiaGpu(_gpuQueryFile, _gpuQueryArgs, _gpuQueryTimeout);

        var snap = new MemorySnapshot(
            TotalRamBytes: totalRam,
            AvailableRamBytes: availRam,
            TotalVramBytes: totalVram,
            AvailableVramBytes: freeVram,
            UsedVramBytes: usedVram,
            GpuName: gpuName,
            HasGpu: hasGpu,
            SampledAt: DateTimeOffset.UtcNow);

        lock (_cacheGate)
        {
            _cached = snap;
        }
        return snap;
    }

    public SafeParkDecision EvaluateSafeParking(
        MemorySnapshot snapshot,
        IReadOnlyList<LoadedModelInfo> currentlyLoaded,
        long? incomingModelBytes,
        AppSettings settings,
        string targetKey)
    {
        var marginBytes = Math.Max(0, settings.MemorySafetyMarginMb) * 1024L * 1024L;
        var rawAvailableTotal = Math.Max(0, snapshot.AvailableRamBytes) + Math.Max(0, snapshot.AvailableVramBytes);
        var usableAvailable = Math.Max(0, rawAvailableTotal - marginBytes);

        // Is target model already resident in VRAM or RAM?
        var alreadyLoaded = currentlyLoaded.Any(m => string.Equals(m.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase));

        long loadedOtherBytes = 0;
        foreach (var m in currentlyLoaded)
        {
            if (string.Equals(m.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var mSize = m.SizeBytes ?? m.VramBytes ?? (settings.DefaultModelSizeEstimateMb * 1024L * 1024L);
            loadedOtherBytes += Math.Max(0, mSize);
        }

        if (alreadyLoaded)
        {
            return new SafeParkDecision(
                Allowed: true,
                LoadedTotalBytes: loadedOtherBytes,
                IncomingBytes: 0,
                RequiredTotalBytes: 0,
                AvailableTotalBytes: usableAvailable,
                SafetyMarginBytes: marginBytes,
                AvailableRamBytes: snapshot.AvailableRamBytes,
                AvailableVramBytes: snapshot.AvailableVramBytes,
                Reason: "Target model is already loaded in memory.");
        }

        long incomingBytes;
        if (incomingModelBytes is > 0)
        {
            incomingBytes = incomingModelBytes.Value;
        }
        else if (settings.UnknownSizePolicy == UnknownModelSizePolicy.BlockConservatively)
        {
            return new SafeParkDecision(
                Allowed: false,
                LoadedTotalBytes: loadedOtherBytes,
                IncomingBytes: 0,
                RequiredTotalBytes: loadedOtherBytes,
                AvailableTotalBytes: usableAvailable,
                SafetyMarginBytes: marginBytes,
                AvailableRamBytes: snapshot.AvailableRamBytes,
                AvailableVramBytes: snapshot.AvailableVramBytes,
                Reason: $"Blocked by Safe Parking: incoming model '{targetKey}' size is unknown and policy is BlockConservatively.");
        }
        else
        {
            incomingBytes = Math.Max(128, settings.DefaultModelSizeEstimateMb) * 1024L * 1024L;
        }

        // In ParkToRam mode, existing models stay resident (parked in RAM or VRAM) alongside the incoming model.
        // In FullUnload mode, conflicting VRAM models will be evicted before loading, so only non-evictable or RAM-parked ones remain;
        // still, if SafeParking is active, we evaluate loaded models that stay resident + incoming model against available RAM + VRAM.
        var keptBytes = settings.EvictionPolicy == MemoryEvictionPolicy.ParkToRam
            ? loadedOtherBytes
            : currentlyLoaded
                .Where(m => m.Residency == ModelResidency.RamParked && !string.Equals(m.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
                .Sum(m => Math.Max(0, m.SizeBytes ?? m.VramBytes ?? (settings.DefaultModelSizeEstimateMb * 1024L * 1024L)));

        // In FullUnload mode the other VRAM-resident models are unloaded before the load, so the
        // memory they hold now becomes free. Only known sizes count, so an unknown size never
        // makes the guard more permissive.
        if (settings.EvictionPolicy == MemoryEvictionPolicy.FullUnload)
        {
            var freedByEviction = currentlyLoaded
                .Where(m => m.Residency == ModelResidency.Vram && !string.Equals(m.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
                .Sum(m => Math.Max(0, m.VramBytes ?? m.SizeBytes ?? 0));
            usableAvailable += freedByEviction;
        }

        var requiredTotal = keptBytes + incomingBytes;
        var allowed = requiredTotal <= usableAvailable;

        var reason = allowed
            ? $"Memory OK: required {FormatGb(requiredTotal)} <= available {FormatGb(usableAvailable)} (RAM {FormatGb(snapshot.AvailableRamBytes)} + VRAM {FormatGb(snapshot.AvailableVramBytes)} - margin {FormatGb(marginBytes)})."
            : $"Blocked by Safe Parking: loaded ({FormatGb(keptBytes)}) + incoming ({FormatGb(incomingBytes)}) = {FormatGb(requiredTotal)} exceeds available RAM+VRAM ({FormatGb(usableAvailable)} after {FormatGb(marginBytes)} margin).";

        return new SafeParkDecision(
            Allowed: allowed,
            LoadedTotalBytes: keptBytes,
            IncomingBytes: incomingBytes,
            RequiredTotalBytes: requiredTotal,
            AvailableTotalBytes: usableAvailable,
            SafetyMarginBytes: marginBytes,
            AvailableRamBytes: snapshot.AvailableRamBytes,
            AvailableVramBytes: snapshot.AvailableVramBytes,
            Reason: reason);
    }

    private static string FormatGb(long bytes)
        => $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";

    private static (long TotalRam, long AvailRam) ReadSystemRam()
    {
        try
        {
            var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref status))
            {
                return ((long)status.ullTotalPhys, (long)status.ullAvailPhys);
            }
        }
        catch
        {
            // Fallback below
        }

        var gcInfo = GC.GetGCMemoryInfo();
        var total = gcInfo.TotalAvailableMemoryBytes;
        return (total, total / 2);
    }

    private static (bool HasGpu, string Name, long TotalVram, long FreeVram, long UsedVram) ReadNvidiaGpu(
        string file, string args, TimeSpan timeout)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = file,
                    Arguments = args,
                    RedirectStandardOutput = true,
                    // Not read, so not redirected: a full stderr pipe would stall the child.
                    RedirectStandardError = false,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            if (!proc.Start())
            {
                return (false, string.Empty, 0, 0, 0);
            }

            // Read asynchronously so the timeout holds even when the query never answers
            // (a hung driver would otherwise block the request path forever).
            var readTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(timeout) || !readTask.Wait(timeout) || proc.ExitCode != 0)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, string.Empty, 0, 0, 0);
            }
            var output = readTask.Result;

            var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
            {
                return (false, string.Empty, 0, 0, 0);
            }

            long totalMb = 0;
            long freeMb = 0;
            long usedMb = 0;
            var names = new List<string>();

            foreach (var line in lines)
            {
                var parts = line.Split(',');
                if (parts.Length < 4) continue;
                names.Add(parts[0].Trim());
                if (long.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t)) totalMb += t;
                if (long.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var f)) freeMb += f;
                if (long.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var u)) usedMb += u;
            }

            if (totalMb <= 0)
            {
                return (false, string.Empty, 0, 0, 0);
            }

            var combinedName = string.Join(" + ", names);
            return (true, combinedName, totalMb * 1024L * 1024L, freeMb * 1024L * 1024L, usedMb * 1024L * 1024L);
        }
        catch
        {
            return (false, string.Empty, 0, 0, 0);
        }
    }
}
