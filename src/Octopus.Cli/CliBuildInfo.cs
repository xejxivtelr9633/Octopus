using System.Reflection;
using System.Runtime.InteropServices;
using Octopus.Core.Updates;

namespace Octopus.Cli;

/// <summary>Version and target-triple helpers for the CLI binary.</summary>
internal static class CliBuildInfo
{
    public static string VersionString
    {
        get
        {
            var info = typeof(CliBuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plus = info.IndexOf('+');
                return plus >= 0 ? info[..plus] : info;
            }
            return typeof(CliBuildInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }
    }

    public static AppVersion CurrentVersion =>
        AppVersion.TryParse(VersionString, out var parsed) && parsed is not null
            ? parsed
            : new AppVersion(0, 0, 0);

    public static string OsName =>
        OperatingSystem.IsMacOS() ? "osx"
        : OperatingSystem.IsWindows() ? "win"
        : "linux";

    public static string ArchName =>
        RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            _ => "x64",
        };

    public static string UpdateTarget => $"cli-{OsName}-{ArchName}";
}
