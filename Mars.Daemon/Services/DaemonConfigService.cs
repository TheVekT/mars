namespace Mars.Daemon.Services;

public class DaemonConfigService
{
    private readonly string _basePath;

    private const string ServerSection = "[Server.Params]";
    private const string DaemonSection = "[Daemon.Config]";

    public DaemonConfigService()
    {
        _basePath = AppDomain.CurrentDomain.BaseDirectory;
    }

    public string ServerDirectory => Path.Combine(_basePath, "mars-server");

    public string ModulesDirectory => Path.Combine(ServerDirectory, "modules");

    public string LogPath => Path.Combine(ServerDirectory, "server.log");

    public string ConfigPath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MarsApp");
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            return Path.Combine(dir, "server.conf");
        }
    }

    public void EnsureConfigExists()
    {
        var path = ConfigPath;
        if (File.Exists(path)) return;

        try
        {
            var defaults = $@"{ServerSection}
# Python server startup parameters
--host 0.0.0.0 --port 8000

{DaemonSection}
# MARS Daemon service configuration
autostart = false
# Automatically disable modules that are incompatible with the current OS
disable_incompatible_modules = true
                ";
            File.WriteAllText(path, defaults);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Config] Error creating config file: {ex.Message}");
        }
    }

    public string GetPythonArgs()
    {
        EnsureConfigExists();
        try
        {
            var lines = File.ReadAllLines(ConfigPath);
            bool inSection = false;
            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (trimmed.Equals(ServerSection, StringComparison.OrdinalIgnoreCase))
                {
                    inSection = true;
                    continue;
                }
                if (trimmed.StartsWith("[") && inSection) break;
                if (inSection && !string.IsNullOrWhiteSpace(trimmed) && !trimmed.StartsWith("#"))
                {
                    return trimmed;
                }
            }
        }
        catch { }
        return string.Empty;
    }

    public string GetPythonArg(string key, string defaultValue)
    {
        return ReadPythonArg(GetPythonArgs(), key, defaultValue);
    }

    internal static string ReadPythonArg(string arguments, string key, string defaultValue)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                var values = new List<string>();
                for (int j = i + 1; j < args.Length; j++)
                {
                    if (args[j].StartsWith("--")) break;
                    values.Add(args[j]);
                }
                return values.Count > 0 ? string.Join(" ", values) : string.Empty;
            }
        }
        return defaultValue;
    }

    public bool SetPythonArg(string key, string value)
    {
        EnsureConfigExists();
        try
        {
            var rawArgs = GetPythonArgs();
            var args = rawArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

            for (int i = 0; i < args.Count; i++)
            {
                if (args[i].Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    args.RemoveAt(i);
                    while (i < args.Count && !args[i].StartsWith("--"))
                        args.RemoveAt(i);
                    break;
                }
            }

            args.Add(key);
            if (!string.IsNullOrWhiteSpace(value))
            {
                var valueParts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                args.AddRange(valueParts);
            }

            UpdateSection(ServerSection, string.Join(" ", args));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Config] Failed to set python arg {key}: {ex.Message}");
            return false;
        }
    }

    public bool RemovePythonArg(string key)
    {
        EnsureConfigExists();
        try
        {
            var rawArgs = GetPythonArgs();
            var args = rawArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

            bool found = false;
            for (int i = 0; i < args.Count; i++)
            {
                if (args[i].Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    args.RemoveAt(i);
                    while (i < args.Count && !args[i].StartsWith("--"))
                        args.RemoveAt(i);
                    found = true;
                    break;
                }
            }

            if (found)
                UpdateSection(ServerSection, string.Join(" ", args));
            
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Config] Failed to remove python arg {key}: {ex.Message}");
            return false;
        }
    }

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
            else if (sectionIndex != -1 && lines[i].Trim().StartsWith("["))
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
