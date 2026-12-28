/* MIT License · Copyright (c) 2026 Elena Me · SiaMotion (SiaGlobe, SiaPLC) · Source: https://siaplc.ru · MANIFEST-CODE-MIT */
using System;
using System.IO;
using System.Text.Json;
using SiaGlobe.UI.Kit.Contracts;
using SiaMotion.Services;

namespace SiaMotion;

/// <summary>
/// Прикладная часть SiaMotion для SiaGlobe.UI.Kit: метаданные сборки, локализация,
/// счётчик команд канала и штатная команда проверки обновлений из шапки.
/// </summary>
public sealed class MotionProgramHost : ISiaProgramHost
{
    public string ApplicationId => "SiaMotion";
    public string Version => AppConfig.Version;
    public string BuildMode => AppConfig.Build;

    public string BuildTime
    {
        get
        {
            try { return File.GetLastWriteTime(Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "SiaMotion.exe")).ToString("dd.MM.yyyy HH:mm"); }
            catch { return "—"; }
        }
    }

    public string BookNumber => ReadConfigString("book_number") is { Length: > 0 } value ? value : "—";
    public string GetText(string key) => Localizer.Instance[key];
    public string FormatText(string key, params object[] args) => Localizer.Instance.Format(key, args);
    public void SetLanguage(string language) => Localizer.Instance.SetLanguage(language, persist: false);
    public string PipeName => ReadConfigString("pipe_name") is { Length: > 0 } value ? value : "sia.motion";

    public Func<int>? CommandCountProvider { get; set; }
    public int CommandCount => CommandCountProvider?.Invoke() ?? 0;
    public event Action<int>? CommandCountChanged { add { } remove { } }

    public Func<string?>? UpdateCheckHandler { get; set; }
    public string? ExecuteCommand(string command)
        => command == SiaBuiltInCommands.UpdatesCheck ? UpdateCheckHandler?.Invoke() : null;

    private static string? ReadConfigString(string name)
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "config.json");
            if (!File.Exists(path)) return null;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        }
        catch { return null; }
    }
}
