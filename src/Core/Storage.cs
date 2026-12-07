using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkflowLogVerifier.Core.Llm;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.Core;

/// <summary>Lưu cấu hình LLM (API key được mã hoá DPAPI theo user Windows) và file project.</summary>
public static class Storage
{
    public static string AppDataDir
    {
        get
        {
            var d = Environment.GetEnvironmentVariable("WFV_DATA_DIR")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkflowLogVerifier");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static string SettingsPath => Path.Combine(AppDataDir, "settings.json");
    public static string DefaultProjectPath => Path.Combine(AppDataDir, "default.wfv.json");

    sealed class SettingsDto
    {
        public string Endpoint { get; set; } = "";
        public string Model { get; set; } = "";
        public string ApiKeyProtected { get; set; } = "";
        public AuthMode Auth { get; set; } = AuthMode.Both;
        public string ApiVersion { get; set; } = "2024-10-21";
        public int TimeoutSeconds { get; set; } = 180;
        public int MaxToolSteps { get; set; } = 30;
        public int MaxOutputTokens { get; set; }
        public double? Temperature { get; set; }
        public string OutputLanguage { get; set; } = "Tiếng Việt";
        public string? LastProjectPath { get; set; }
    }

    public static (LlmSettings settings, string? lastProject) LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var d = JsonSerializer.Deserialize<SettingsDto>(File.ReadAllText(SettingsPath), JsonUtil.StoreOptions);
                if (d != null)
                    return (new LlmSettings
                    {
                        Endpoint = d.Endpoint,
                        Model = d.Model,
                        ApiKey = Unprotect(d.ApiKeyProtected),
                        Auth = d.Auth,
                        ApiVersion = d.ApiVersion,
                        TimeoutSeconds = d.TimeoutSeconds,
                        MaxToolSteps = d.MaxToolSteps,
                        MaxOutputTokens = d.MaxOutputTokens,
                        Temperature = d.Temperature,
                        OutputLanguage = d.OutputLanguage
                    }, d.LastProjectPath);
            }
        }
        catch { /* file hỏng → dùng mặc định */ }
        return (new LlmSettings(), null);
    }

    public static void SaveSettings(LlmSettings s, string? lastProject)
    {
        var d = new SettingsDto
        {
            Endpoint = s.Endpoint, Model = s.Model, ApiKeyProtected = Protect(s.ApiKey), Auth = s.Auth,
            ApiVersion = s.ApiVersion, TimeoutSeconds = s.TimeoutSeconds, MaxToolSteps = s.MaxToolSteps,
            MaxOutputTokens = s.MaxOutputTokens, Temperature = s.Temperature, OutputLanguage = s.OutputLanguage,
            LastProjectPath = lastProject
        };
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(d, JsonUtil.StoreOptions));
    }

    static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            if (OperatingSystem.IsWindows())
                return "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
        }
        catch { }
        return "plain:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plain));
    }

    static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try
        {
            if (stored.StartsWith("dpapi:") && OperatingSystem.IsWindows())
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[6..]), null, DataProtectionScope.CurrentUser));
            if (stored.StartsWith("plain:"))
                return Encoding.UTF8.GetString(Convert.FromBase64String(stored[6..]));
        }
        catch { }
        return "";
    }

    public static ProjectData LoadProject(string path)
    {
        var p = JsonSerializer.Deserialize<ProjectData>(File.ReadAllText(path), JsonUtil.StoreOptions)
                ?? new ProjectData();
        p.Workflow.Renumber();
        return p;
    }

    public static void SaveProject(ProjectData p, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(p, JsonUtil.StoreOptions));
        File.Move(tmp, path, overwrite: true);
    }

    public static void SaveWorkflow(WorkflowDefinition wf, string path)
        => File.WriteAllText(path, JsonSerializer.Serialize(wf, JsonUtil.StoreOptions));

    public static WorkflowDefinition LoadWorkflow(string path)
    {
        var wf = JsonSerializer.Deserialize<WorkflowDefinition>(File.ReadAllText(path), JsonUtil.StoreOptions)
                 ?? new WorkflowDefinition();
        wf.Renumber();
        return wf;
    }
}
