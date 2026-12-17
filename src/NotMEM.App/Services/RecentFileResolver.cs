using System;
using System.IO;
using NotMEM.Core.Storage;

namespace NotMEM.App.Services;

public static class RecentFileResolver
{
    public static string? ResolveFilePath(string? tabOrFileName, HistoryStore store)
    {
        if (string.IsNullOrWhiteSpace(tabOrFileName))
            return null;

        var cleaned = tabOrFileName.Trim().TrimStart('*').Trim(' ', '\t', '\u00A0', '\u200E', '\u200F');
        if (string.IsNullOrWhiteSpace(cleaned))
            return null;

        // 1. Check HistoryStore registry first
        var tracked = store.FindTrackedFileByTitleName(cleaned);
        if (tracked is not null && File.Exists(tracked.FullPath))
            return tracked.FullPath;

        // 2. Check Windows Recent Items (.lnk) via Shell.Application COM (handles OneDrive & Unicode paths cleanly)
        try
        {
            var recentDir = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            if (!Directory.Exists(recentDir))
                return null;

            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null)
                return null;

            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null)
                return null;

            dynamic? folder = shell.NameSpace(recentDir);
            if (folder is null)
                return null;

            var stem = Path.GetFileNameWithoutExtension(cleaned);
            string[] candidateLnkNames =
            [
                $"{stem}.lnk",
                $"{cleaned}.lnk",
                $"{stem}.txt.lnk"
            ];

            foreach (var lnkName in candidateLnkNames)
            {
                dynamic? item = folder.ParseName(lnkName);
                if (item is null || !(bool)item.IsLink)
                    continue;

                dynamic? link = item.GetLink;
                string? targetPath = link?.Path as string;
                if (!string.IsNullOrWhiteSpace(targetPath) &&
                    File.Exists(targetPath) &&
                    MatchesTitleName(targetPath, cleaned, stem))
                {
                    return Path.GetFullPath(targetPath);
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static bool MatchesTitleName(string filePath, string cleaned, string stem)
    {
        var name = Path.GetFileName(filePath);
        var targetStem = Path.GetFileNameWithoutExtension(filePath);
        return string.Equals(name, cleaned, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(targetStem, cleaned, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(targetStem, stem, StringComparison.OrdinalIgnoreCase);
    }
}
