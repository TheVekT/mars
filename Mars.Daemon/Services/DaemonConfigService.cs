using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mars.Daemon.Services;

public class DaemonConfigService
{
    private readonly string _basePath;

    private const string ServerSection = "[Server.Params]";
    private const string DaemonSection = "[Daemon.Config]";

    public DaemonConfigService() : this(AppContext.BaseDirectory, Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MarsApp", "server.conf")) { }

    internal DaemonConfigService(string basePath, string configPath)
    {
        _basePath = basePath;
        ConfigPath = configPath;
    }

    public string ServerDirectory => Path.Combine(_basePath, "mars-server");

    public string ModulesDirectory => Path.Combine(ServerDirectory, "modules");

    public string LogPath => Path.Combine(ServerDirectory, "server.log");

    public string ConfigPath { get; }

    public void EnsureConfigExists()
    {
        var path = ConfigPath;
        if (File.Exists(path)) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var defaults = $"""
                {ServerSection}
                ["--host=0.0.0.0", "--port=8000"]

                {DaemonSection}
                autostart = false
                # Automatically disable modules that are incompatible with the current OS
                disable_incompatible_modules = true
                """;
            File.WriteAllText(path, defaults);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Config] Error creating config file: {ex.Message}");
        }
    }

    internal List<string> GetPythonArgs()
    {
        EnsureConfigExists();
        bool inSection = false;
        foreach (var line in File.ReadLines(ConfigPath))
        {
            var value = line.Trim();
            if (value.Equals(ServerSection, StringComparison.OrdinalIgnoreCase))
            {
                inSection = true;
                continue;
            }
            if (!inSection || value.Length == 0 || value.StartsWith('#')) continue;
            if (IsSectionHeader(value)) break;
            if (value.StartsWith('[')) return JsonSerializer.Deserialize<List<string>>(value) ?? [];

            // Older configurations stored one command line, including unquoted passwords.
            var args = Regex.Matches(value, "(?:[^\\s\"]|\"[^\"]*\")+")
                .Select(match => match.Value.Replace("\"", "")).ToList();
            var (start, count) = FindPythonArg(args, "--password");
            if (start >= 0 && args[start].Equals("--password", StringComparison.OrdinalIgnoreCase))
            {
                args[start] = "--password=" + string.Join(" ", args.GetRange(start + 1, count - 1));
                args.RemoveRange(start + 1, count - 1);
            }
            return args;
        }
        return [];
    }

    public string GetPythonArg(string key, string defaultValue) => ReadPythonArg(GetPythonArgs(), key, defaultValue);

    internal static string ReadPythonArg(List<string> args, string key, string defaultValue) =>
        ReadPythonArgValues(args, key) is { } values ? string.Join(" ", values) : defaultValue;

    internal static IReadOnlyList<string>? ReadPythonArgValues(List<string> args, string key)
    {
        var (start, count) = FindPythonArg(args, key);
        if (start < 0) return null;
        return args[start].Length > key.Length ? [args[start][(key.Length + 1)..]] : args.GetRange(start + 1, count - 1);
    }

    private static (int Start, int Count) FindPythonArg(List<string> args, string key)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i].StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)) return (i, 1);
            if (!args[i].Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            int end = i + 1;
            while (end < args.Count && !args[end].StartsWith("--", StringComparison.Ordinal)) end++;
            return (i, end - i);
        }
        return (-1, 0);
    }

    public bool SetPythonArg(string key, string value) =>
        !value.Contains('\0') && UpdatePythonArgs(key, [$"{key}={value}"]);

    internal bool SetDisabledModules(IReadOnlyCollection<string> modules) =>
        UpdatePythonArgs("--disabled-modules", modules.Count == 0 ? [] : ["--disabled-modules", .. modules]);

    public bool RemovePythonArg(string key) => UpdatePythonArgs(key, []);

    private bool UpdatePythonArgs(string key, IReadOnlyList<string> replacement)
    {
        try
        {
            var args = GetPythonArgs();
            var (start, count) = FindPythonArg(args, key);
            while (start >= 0)
            {
                args.RemoveRange(start, count);
                (start, count) = FindPythonArg(args, key);
            }
            args.AddRange(replacement);
            UpdateSection(ServerSection, JsonSerializer.Serialize(args));
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Config] Failed to update Python argument {key}: {ex.GetType().Name}");
            return false;
        }
    }

    private static bool IsSectionHeader(string line) =>
        line.StartsWith('[') && line.EndsWith(']') && line.Length > 2 && char.IsLetter(line[1]);

    public string GetDaemonSetting(string key, string defaultValue)
    {
        EnsureConfigExists();
        try
        {
            var lines = File.ReadAllLines(ConfigPath);
            bool inSection = false;
            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (trimmed.Equals(DaemonSection, StringComparison.OrdinalIgnoreCase)) { inSection = true; continue; }
                if (trimmed.StartsWith("[") && inSection) break;
                if (inSection && trimmed.Contains('='))
                {
                    var parts = trimmed.Split('=', 2);
                    if (parts[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                        return parts[1].Trim();
                }
            }
        }
        catch { }
        return defaultValue;
    }

    public bool SetDaemonSetting(string key, string value)
    {
        EnsureConfigExists();
        try
        {
            var lines = File.ReadAllLines(ConfigPath).ToList();
            int sectionIndex = -1;
            int nextSectionIndex = -1;

            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].Trim().Equals(DaemonSection, StringComparison.OrdinalIgnoreCase))
                    sectionIndex = i;
                else if (sectionIndex != -1 && lines[i].Trim().StartsWith("["))
                {
                    nextSectionIndex = i;
                    break;
                }
            }

            if (sectionIndex == -1)
            {
                lines.Add("");
                lines.Add(DaemonSection);
                lines.Add($"{key} = {value}");
            }
            else
            {
                int end = nextSectionIndex == -1 ? lines.Count : nextSectionIndex;
                bool found = false;
                for (int i = sectionIndex + 1; i < end; i++)
                {
                    if (lines[i].Trim().StartsWith($"{key}=", StringComparison.OrdinalIgnoreCase) ||
                        lines[i].Trim().StartsWith($"{key} =", StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = $"{key} = {value}";
                        found = true;
                        break;
                    }
                }
                if (!found)
                    lines.Insert(end, $"{key} = {value}");
            }

            File.WriteAllLines(ConfigPath, lines);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Config] Failed to set daemon setting {key}: {ex.Message}");
            return false;
        }
    }

    private void UpdateSection(string sectionName, string newContent)
    {
        var lines = File.ReadAllLines(ConfigPath).ToList();
        int sectionIndex = -1;
        int nextSectionIndex = -1;

        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Trim().Equals(sectionName, StringComparison.OrdinalIgnoreCase))
                sectionIndex = i;
            else if (sectionIndex != -1 && IsSectionHeader(lines[i].Trim()))
            {
                nextSectionIndex = i;
                break;
            }
        }

        if (sectionIndex == -1)
        {
            lines.Add("");
            lines.Add(sectionName);
            lines.Add(newContent);
        }
        else
        {
            int end = nextSectionIndex == -1 ? lines.Count : nextSectionIndex;
            int removeStart = sectionIndex + 1;
            
            bool replaced = false;
            for (int i = removeStart; i < end; i++)
            {
                var trimmed = lines[i].Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && !trimmed.StartsWith("#"))
                {
                    lines[i] = newContent;
                    replaced = true;
                    for (int j = i + 1; j < end; j++)
                    {
                        if (!string.IsNullOrWhiteSpace(lines[j].Trim()) && !lines[j].Trim().StartsWith("#"))
                        {
                            lines.RemoveAt(j);
                            end--;
                            j--;
                        }
                    }
                    break;
                }
            }
            if (!replaced)
                lines.Insert(removeStart, newContent);
        }

        File.WriteAllLines(ConfigPath, lines);
    }

    public bool GetAutostart() =>
        GetDaemonSetting("autostart", "true").Equals("true", StringComparison.OrdinalIgnoreCase);

    public bool SetAutostart(bool enabled) =>
        SetDaemonSetting("autostart", enabled ? "true" : "false");

    public bool GetDisableIncompatibleModules() =>
        GetDaemonSetting("disable_incompatible_modules", "true").Equals("true", StringComparison.OrdinalIgnoreCase);

    public bool SetDisableIncompatibleModules(bool enabled) =>
        SetDaemonSetting("disable_incompatible_modules", enabled ? "true" : "false");
}
