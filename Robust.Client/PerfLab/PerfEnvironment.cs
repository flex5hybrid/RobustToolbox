using System;
using System.Collections.Generic;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Robust.Client.Graphics;

namespace Robust.Client.PerfLab;

/// <summary>
/// Collects hardware / OS / driver metadata on a background thread (WMI queries can take hundreds of ms).
/// Values that cannot be determined reliably are left null (reported as N/A), never guessed.
/// </summary>
internal static class PerfEnvironment
{
    public static Task<Dictionary<string, object?>> CollectAsync(Dictionary<string, string>? backend, IClydeInternal clyde)
    {
        // Main-thread values first.
        var screen = clyde.ScreenSize;
        var info = new Dictionary<string, object?>
        {
            ["os"] = RuntimeInformation.OSDescription,
            ["os_arch"] = RuntimeInformation.OSArchitecture.ToString(),
            ["process_arch"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["dotnet"] = RuntimeInformation.FrameworkDescription,
            ["logical_cores"] = Environment.ProcessorCount,
            ["gc_server"] = GCSettings.IsServerGC,
            ["gc_latency_mode"] = GCSettings.LatencyMode.ToString(),
            ["framebuffer_width"] = screen.X,
            ["framebuffer_height"] = screen.Y,
            ["graphics_backend"] = backend,
        };

        return Task.Run(() =>
        {
            info["ram_bytes"] = TotalPhysicalMemory();
            info["cpu"] = CpuName();
            if (OperatingSystem.IsWindows())
                CollectWindows(info);
            return info;
        });
    }

    private static long? TotalPhysicalMemory()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint) Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status))
                return (long) status.ullTotalPhys;
        }

        var gc = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return gc > 0 ? gc : null;
    }

    private static string? CpuName()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                return (key?.GetValue("ProcessorNameString") as string)?.Trim();
            }

            if (OperatingSystem.IsLinux())
            {
                foreach (var line in System.IO.File.ReadLines("/proc/cpuinfo"))
                {
                    if (line.StartsWith("model name", StringComparison.Ordinal))
                        return line[(line.IndexOf(':') + 1)..].Trim();
                }
            }
        }
        catch (Exception)
        {
            // N/A
        }

        return null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CollectWindows(Dictionary<string, object?> info)
    {
        // Registry instead of WMI: no extra dependency, fast, and exposes the 64-bit VRAM size.
        try
        {
            var gpus = new List<Dictionary<string, object?>>();
            using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls != null)
            {
                foreach (var sub in cls.GetSubKeyNames())
                {
                    if (sub.Length != 4 || !char.IsDigit(sub[0]))
                        continue;
                    using var k = cls.OpenSubKey(sub);
                    if (k?.GetValue("DriverDesc") is not string desc)
                        continue;
                    var mem = k.GetValue("HardwareInformation.qwMemorySize");
                    gpus.Add(new Dictionary<string, object?>
                    {
                        ["name"] = desc,
                        ["driver_version"] = k.GetValue("DriverVersion") as string,
                        ["driver_date"] = k.GetValue("DriverDate") as string,
                        ["provider"] = k.GetValue("ProviderName") as string,
                        ["dedicated_vram_bytes"] = mem switch
                        {
                            long l => l,
                            byte[] { Length: 8 } b => BitConverter.ToInt64(b),
                            _ => null,
                        },
                    });
                }
            }

            info["gpus"] = gpus;
        }
        catch (Exception e)
        {
            info["gpus_error"] = e.Message;
        }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            info["os_caption"] = key?.GetValue("ProductName") as string;
            info["os_display_version"] = key?.GetValue("DisplayVersion") as string;
            info["os_build"] = $"{key?.GetValue("CurrentBuild")}.{key?.GetValue("UBR")}";
        }
        catch (Exception)
        {
            // N/A
        }

        try
        {
            // Active power scheme affects CPU clocks; recorded so mismatches can be flagged.
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes");
            info["power_scheme"] = key?.GetValue("ActivePowerScheme")?.ToString();
        }
        catch (Exception)
        {
            // N/A
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
