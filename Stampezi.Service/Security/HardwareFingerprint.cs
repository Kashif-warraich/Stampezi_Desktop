using System.Management;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Stampezi.Service;

public static class HardwareFingerprint
{
    // WMI takes hundreds of milliseconds and the answer cannot change while we run.
    private static readonly Lazy<string> Cached = new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string Compute() => Cached.Value;

    /// <summary>
    /// SHA256 over CPU ID + boot-disk serial. Note that Win32_Processor.ProcessorId is
    /// CPUID feature bits, identical across identical CPUs — the disk serial carries the
    /// uniqueness. Replacing or cloning the boot disk changes the fingerprint and needs an
    /// admin reset-binding.
    /// </summary>
    private static string Build()
    {
        var cpuId = QueryFirst("SELECT ProcessorId FROM Win32_Processor", "ProcessorId");
        var diskSerial = QueryFirst(
            "SELECT SerialNumber FROM Win32_DiskDrive WHERE Index = 0",
            "SerialNumber");

        // Both blank (locked-down WMI, some VMs) would hash to the same constant on every
        // machine, and every shop would collide on one binding. Fall back to MachineGuid.
        var identity = $"{cpuId}|{diskSerial}";
        if (string.IsNullOrWhiteSpace(cpuId) && string.IsNullOrWhiteSpace(diskSerial))
            identity = $"machine-guid|{MachineGuid()}|{Environment.MachineName}";

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    private static string QueryFirst(string query, string property)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(query);
            foreach (var item in searcher.Get())
            {
                using (item)
                {
                    var value = item[property]?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(value)) return value;
                }
            }
        }
        catch (ManagementException)
        {
            // WMI unavailable or the class is not exposed; fall through to "".
        }

        return "";
    }

    private static string MachineGuid() =>
        Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography",
            "MachineGuid",
            null) as string ?? "unknown";
}
