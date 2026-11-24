using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace DysonControl.Windows.Helpers;

/// <summary>An app the user can pick: a running window or an executable they browsed to.</summary>
public sealed record AppChoice(string Process, string DisplayName, string? Path, string? WindowTitle);

/// <summary>
/// App names and icons, the way GCapture reads them: the icon from the
/// executable, the name from its version info ("Visual Studio Code" rather
/// than "Code"). Icons are read once per executable.
/// </summary>
public static class AppIcons
{
    private static readonly Dictionary<string, byte[]?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names executables give themselves that say nothing about which app they are.</summary>
    private static readonly string[] Generic = ["Application", "Game", "Launcher", "Electron", "Unity Player", "UnityPlayer", "UnrealEngine"];

    /// <summary>Apps with a visible window right now, one per executable, this app left out.</summary>
    public static List<AppChoice> RunningApps()
    {
        var seen = new Dictionary<string, AppChoice>(StringComparer.OrdinalIgnoreCase);
        uint own = (uint)Environment.ProcessId;
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || IsCloaked(window) || GetWindow(window, 4 /* GW_OWNER */) != 0)
                return true;
            var title = Title(window);
            if (title.Length == 0) return true;

            GetWindowThreadProcessId(window, out uint pid);
            if (pid == own) return true;
            var path = PathOf(pid);
            if (path is null) return true;

            var process = System.IO.Path.GetFileNameWithoutExtension(path);
            if (process.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)
                || process.Equals("explorer", StringComparison.OrdinalIgnoreCase)
                || process.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase))
                return true;

            if (!seen.ContainsKey(process))
                seen[process] = new AppChoice(process, NameOf(path, process), path, title);
            return true;
        }, 0);
        return seen.Values.OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>For an executable picked from a file dialog.</summary>
    public static AppChoice FromExecutable(string path)
    {
        var process = System.IO.Path.GetFileNameWithoutExtension(path);
        return new AppChoice(process, NameOf(path, process), path, null);
    }

    /// <summary>The name the executable carries, or its file name when it has none worth showing.</summary>
    public static string NameOf(string path, string fallback)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            foreach (var candidate in new[] { info.FileDescription, info.ProductName })
            {
                var text = candidate?.Trim();
                if (!string.IsNullOrEmpty(text) && text.Length <= 60 && !Generic.Contains(text, StringComparer.OrdinalIgnoreCase))
                    return text;
            }
        }
        catch
        {
        }
        return fallback;
    }

    public static async Task<ImageSource?> ForPathAsync(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            var png = await Task.Run(() =>
            {
                lock (Cache)
                {
                    if (Cache.TryGetValue(path, out var known)) return known;
                    byte[]? bytes = null;
                    try
                    {
                        using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
                        if (icon is not null)
                        {
                            using var bitmap = icon.ToBitmap();
                            using var memory = new MemoryStream();
                            bitmap.Save(memory, System.Drawing.Imaging.ImageFormat.Png);
                            bytes = memory.ToArray();
                        }
                    }
                    catch
                    {
                    }
                    Cache[path] = bytes;
                    return bytes;
                }
            });
            if (png is null) return null;

            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync();
            }
            var image = new BitmapImage();
            await image.SetSourceAsync(stream);
            return image;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>A 20 px icon with a glyph shown until (or instead of) the app's own icon.</summary>
    public static FrameworkElement IconElement(string? path, double size = 20)
    {
        var fallback = new FontIcon
        {
            Glyph = "",
            FontSize = size * 0.7,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };
        var picture = new Image { Width = size, Height = size };
        var mark = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        mark.Children.Add(fallback);
        mark.Children.Add(picture);
        _ = Fill();
        return mark;

        async Task Fill()
        {
            if (await ForPathAsync(path) is { } icon)
            {
                picture.Source = icon;
                fallback.Visibility = Visibility.Collapsed;
            }
        }
    }

    // ---------------------------------------------------------------- Win32

    /// <summary>The image path through a limited-information handle, which works for most elevated processes too.</summary>
    public static string? PathOf(uint pid)
    {
        nint handle = OpenProcess(0x1000, false, pid);
        if (handle == 0) return null;
        try
        {
            var path = new StringBuilder(1024);
            int length = path.Capacity;
            return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString(0, length) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string Title(nint window)
    {
        var text = new StringBuilder(256);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }

    private static bool IsCloaked(nint window) => DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    private delegate bool EnumWindowsProc(nint window, nint param);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint param);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(nint process, uint flags, StringBuilder path, ref int length);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
