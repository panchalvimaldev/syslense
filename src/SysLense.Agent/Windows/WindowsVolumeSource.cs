using SysLense.Agent.Collectors;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Windows;

/// <summary>Fixed, ready drives with a drive letter.</summary>
internal sealed class WindowsVolumeSource : IVolumeSource
{
    public IReadOnlyList<VolumeSpace> Read(out IReadOnlyList<string> errors)
    {
        var volumes = new List<VolumeSpace>();
        var errs = new List<string>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady)
                {
                    continue;
                }

                volumes.Add(new VolumeSpace(d.Name, d.VolumeLabel, d.DriveFormat, d.TotalSize, d.AvailableFreeSpace));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errs.Add($"{d.Name}: {ex.Message}");
            }
        }

        errors = errs;
        return volumes;
    }
}
