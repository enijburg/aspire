using System.Diagnostics;
using System.Runtime.Versioning;

namespace Aspire.Hosting.Ssms;

[SupportedOSPlatform("windows")]
internal static class SsmsProcessLauncher
{
    internal static Process Start(string ssmsPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var psi = CreateStartInfo(ssmsPath);
        cancellationToken.ThrowIfCancellationRequested();
        return Process.Start(psi)
            ?? throw new SsmsUiAutomationException("Could not start SQL Server Management Studio.");
    }

    internal static ProcessStartInfo CreateStartInfo(string ssmsPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ssmsPath,
            WorkingDirectory = Path.GetDirectoryName(ssmsPath) ?? throw new SsmsUiAutomationException("The SSMS installation directory is unavailable."),
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-nosplash");
        // Restrict inherited environment to standard Windows/session variables.
        var inheritedEnvironment = new[]
        {
            "SystemRoot", "windir", "SystemDrive", "ProgramFiles", "ProgramFiles(x86)",
            "ProgramW6432", "ProgramData", "LOCALAPPDATA", "APPDATA", "USERPROFILE",
            "USERNAME", "USERDOMAIN", "HOMEDRIVE", "HOMEPATH", "TEMP", "TMP",
            "COMSPEC", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "OS"
        };
        var environment = inheritedEnvironment
            .Select(name => (Name: name, Value: Environment.GetEnvironmentVariable(name)))
            .Where(entry => entry.Value is not null)
            .ToArray();
        psi.Environment.Clear();
        foreach (var entry in environment)
            psi.Environment[entry.Name] = entry.Value;

        // Provide only the system search path, not developer/apphost-specific PATH entries.
        if (Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
            psi.Environment["PATH"] = $"{Path.Combine(systemRoot, "System32")};{systemRoot}";

        return psi;
    }
}
