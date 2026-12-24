using System.Diagnostics;
using System.Text.Json;

namespace RecordingReports.UI;

/// <summary>
/// Opens a report in a new VS Code window on its output folder, with Claude Code signed in to the configured profile and,
/// when one is chosen, in the configured VS Code profile.
/// </summary>
static class ReportOpener
{
    /// <summary>Opens <paramref name="report"/>; returns an error message when it couldn't.</summary>
    public static string? Open(string report, string claudeProfile, string? vsCodeProfile)
    {
        if (!File.Exists(report))
            return $"The report doesn't exist any more:\n{report}";
        try
        {
            if (FindVsCode() is { } code)
            {
                // VS Code creates an empty profile for a name it doesn't know, so a deleted or renamed one is left out.
                string? known = FindVsCodeProfiles().Find(p => p.Equals(vsCodeProfile, StringComparison.OrdinalIgnoreCase));
                Process.Start(VsCodeCommand(code, report, claudeProfile, known));
                return null;
            }
            Process.Start(new ProcessStartInfo(report) { UseShellExecute = true });
            return null;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return $"The report couldn't be opened ({ex.Message}). Install VS Code, or choose an app for .md files in Windows.\n{report}";
        }
    }

    /// <summary>
    /// <c>code --new-window &lt;folder&gt; &lt;report&gt;</c>. VS Code gives a window opened from its command line the
    /// command's environment, so the Claude Code extension in that window uses CLAUDE_CONFIG_DIR.
    /// <c>--profile</c> also ties the folder to that VS Code profile; without it VS Code picks one, whose own terminal
    /// settings can name another Claude account.
    /// </summary>
    internal static ProcessStartInfo VsCodeCommand(string code, string report, string claudeProfile, string? vsCodeProfile = null)
    {
        var info = new ProcessStartInfo(code) { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add("--new-window");
        info.ArgumentList.Add(Path.GetDirectoryName(Path.GetFullPath(report))!);
        info.ArgumentList.Add(report);
        if (!string.IsNullOrEmpty(vsCodeProfile))
        {
            info.ArgumentList.Add("--profile");
            info.ArgumentList.Add(vsCodeProfile);
        }
        info.Environment["CLAUDE_CONFIG_DIR"] = claudeProfile;
        return info;
    }

    /// <summary>
    /// The names of VS Code's profiles, from its own storage.json; empty when it can't be read. The Default profile isn't
    /// listed there.
    /// </summary>
    internal static List<string> FindVsCodeProfiles(string? storage = null)
    {
        storage ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Code\User\globalStorage\storage.json");
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(storage));
            return json.RootElement.GetProperty("userDataProfiles").EnumerateArray()
                .Select(p => p.GetProperty("name").GetString() ?? "")
                .Where(n => n.Length > 0)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or KeyNotFoundException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>VS Code's <c>code.cmd</c>: on the PATH, else in its default install folders.</summary>
    internal static string? FindVsCode()
    {
        var dirs = new List<string>();
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            dirs.AddRange((Environment.GetEnvironmentVariable("PATH", target) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Microsoft VS Code\bin"));
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft VS Code\bin"));
        foreach (string dir in dirs)
        {
            try
            {
                string path = Path.Combine(Environment.ExpandEnvironmentVariables(dir.Trim('"')), "code.cmd");
                if (File.Exists(path))
                    return path;
            }
            catch (ArgumentException)
            {
            }
        }
        return null;
    }
}
