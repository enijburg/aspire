using System.Diagnostics;
using System.Runtime.Versioning;

namespace Aspire.Hosting.Ssms;

[SupportedOSPlatform("windows")]
internal static class SsmsInstallation
{
    internal static string Resolve(string? configuredPath)
    {
        try
        {
            return ResolveCore(configuredPath);
        }
        catch (SsmsUiAutomationException ex)
        {
            throw ex.AtStage(SsmsFailureCode.Installation);
        }
        catch (Exception)
        {
            throw new SsmsUiAutomationException("Could not locate a supported local SSMS installation.", SsmsFailureCode.Installation);
        }
    }

    private static string ResolveCore(string? configuredPath)
    {
        if (configuredPath is not null)
        {
            if (!Path.IsPathFullyQualified(configuredPath) || !IsSsmsInstallation(configuredPath))
                throw new SsmsUiAutomationException("The configured SSMS path must identify an installed SSMS 22 executable.");

            return Path.GetFullPath(configuredPath);
        }

        // Restrict discovery to Program Files; never resolve Ssms.exe via PATH.
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrEmpty(programFiles) || !Directory.Exists(programFiles))
            throw new SsmsUiAutomationException("The Windows Program Files directory is unavailable.");

        const string prefix = "Microsoft SQL Server Management Studio ";
        var candidates = Directory.EnumerateDirectories(programFiles, prefix + "*")
            .Select(directory => Path.Combine(directory, "Release", "Common7", "IDE", "SSMS.exe"))
            .Where(IsSsmsInstallation)
            .Select(path => (Path: path, Version: FileVersionInfo.GetVersionInfo(path)))
            .OrderByDescending(candidate => candidate.Version.ProductMajorPart)
            .ThenByDescending(candidate => candidate.Version.ProductMinorPart)
            .ThenByDescending(candidate => candidate.Version.ProductBuildPart)
            .ThenByDescending(candidate => candidate.Version.ProductPrivatePart);

        return candidates.Select(candidate => candidate.Path).FirstOrDefault()
            ?? throw new SsmsUiAutomationException("SSMS 22 was not found. Install SSMS or configure its absolute executable path.");
    }

    internal static bool IsSupportedMajorVersion(int majorVersion) => majorVersion == 22;

    private static bool IsSsmsInstallation(string path)
    {
        if (!File.Exists(path) || !Path.GetFileName(path).Equals("Ssms.exe", StringComparison.OrdinalIgnoreCase))
            return false;

        var version = FileVersionInfo.GetVersionInfo(path);
        return IsSupportedMajorVersion(version.ProductMajorPart)
            && version.ProductName?.Contains("SQL Server Management Studio", StringComparison.OrdinalIgnoreCase) == true;
    }
}
