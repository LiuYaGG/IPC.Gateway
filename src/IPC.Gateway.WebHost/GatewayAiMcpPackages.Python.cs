using System.Runtime.Versioning;
using System.Security;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Win32;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiMcpPackages
{
    private static readonly string[] PythonVersions = ["3.14", "3.13", "3.12", "3.11"];

    private static IEnumerable<string> PythonCandidates()
    {
        if (OperatingSystem.IsWindows())
        {
            // A service can run as LocalSystem. Auto-discovery uses machine registrations
            // and Program Files instead of inheriting an interactive user's tooling.
            if (WindowsServiceHelpers.IsWindowsService()) return MachinePythonCandidates();
            return PathPythonCandidates(["python.exe", "python3.exe"]).Concat(MachinePythonCandidates());
        }

        return PathPythonCandidates([.. PythonVersions.Select(version => "python" + version), "python3", "python"]);
    }

    private static IEnumerable<string> PathPythonCandidates(string[] names)
    {
        foreach (string raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string directory = raw.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory) || directory.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (string name in names) yield return Path.Combine(directory, name);
        }
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> MachinePythonCandidates()
    {
        // PEP 514 uses PythonCore for the official CPython installer.
        if (Environment.Is64BitOperatingSystem)
            foreach (string path in RegisteredPythonCandidates(RegistryView.Registry64)) yield return path;
        foreach (string path in RegisteredPythonCandidates(RegistryView.Registry32)) yield return path;

        foreach (string version in PythonVersions)
        {
            foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                string directory = Environment.GetFolderPath(folder);
                if (directory.Length == 0) continue;
                yield return Path.Combine(directory, "Python " + version, "python.exe");
                yield return Path.Combine(directory, "Python" + version.Replace(".", ""), "python.exe");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static List<string> RegisteredPythonCandidates(RegistryView view)
    {
        var candidates = new List<string>();
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var pythonCore = machine.OpenSubKey(@"SOFTWARE\Python\PythonCore");
            if (pythonCore == null) return candidates;
            foreach (string version in PythonVersions)
            {
                foreach (string tag in pythonCore.GetSubKeyNames().Where(tag => tag.Equals(version, StringComparison.OrdinalIgnoreCase) ||
                         tag.StartsWith(version + "-", StringComparison.OrdinalIgnoreCase)))
                {
                    using var install = pythonCore.OpenSubKey(tag + @"\InstallPath");
                    if (install?.GetValue("ExecutablePath") is string executable && Path.IsPathFullyQualified(executable))
                        candidates.Add(executable);
                    if (install?.GetValue(null) is string directory && Path.IsPathFullyQualified(directory))
                        candidates.Add(Path.Combine(directory, "python.exe"));
                }
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or SecurityException or IOException)
        {
            // A service account can be denied registry access. Continue with Program Files.
        }
        return candidates;
    }
}
