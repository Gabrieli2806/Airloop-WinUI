namespace DysonControl.Windows.Services;

/// <summary>
/// Settings in %LOCALAPPDATA%\DysonControl\settings.json (the data folder keeps the project's old name),
/// kept by the library's <see cref="JsonSettingsStore{T}"/>: atomic writes, a file that fails to load is kept
/// as .corrupt rather than overwritten. This class only gives the rest of the app the same three members it
/// always had: <see cref="Settings"/>, <see cref="Save"/> and <see cref="Flush"/>.
/// </summary>
public sealed class SettingsService
{
    // Declared above Instance on purpose: static fields start in order, and the constructor below reads
    // JsonOptions. Below Instance it would still be null there.
    // The file was always written with these options (PascalCase, indented); it is read with the same ones.
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// Created on first use: after <c>AppInfo.Initialize</c> and after <c>SingleInstance.TryClaim</c>, because
    /// it opens the file. <c>App.OnLaunched</c> touches it right after the claim.
    /// </summary>
    public static SettingsService Instance { get; } = new();

    private readonly JsonSettingsStore<AppSettings> _store;

    private SettingsService()
    {
        _store = new JsonSettingsStore<AppSettings>(
            Path.Combine(AppInfo.DataFolder, "settings.json"),
            new JsonSettingsOptions<AppSettings> { Json = JsonOptions });
    }

    public AppSettings Settings => _store.Value;

    public void Save() => _store.Save();

    /// <summary>Writes a change that is still pending (hide and exit).</summary>
    public void Flush() => _store.Flush();
}
