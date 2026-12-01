using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;
using WindowsAppsUninstaller.Models;

namespace WindowsAppsUninstaller.Services;

internal static partial class AppIconLoader
{
    internal static ImageSource FallbackIcon { get; } = MakeFallback();

    public static ImageSource Load(InstalledApp app)
    {
        try
        {
            return (app.Kind == AppKind.Store ? LoadPackageLogo(app.InstallLocation) : LoadDesktopIcon(app)) ?? FallbackIcon;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or NotSupportedException or FormatException or XmlException or ExternalException)
        {
            return FallbackIcon;
        }
    }

    private static ImageSource? LoadDesktopIcon(InstalledApp app)
    {
        var iconPath = GetRegisteredIconPath(app.DisplayIcon, out var index);
        var registeredIcon = iconPath is not null ? ExtractIcon(iconPath, index) : null;
        if (registeredIcon is not null) return registeredIcon;

        var install = LocalPath(app.InstallLocation);
        if (install is not null && app.DisplayName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
        {
            var applicationIcon = ExtractIcon(Path.Combine(install, app.DisplayName + ".exe"), 0);
            if (applicationIcon is not null) return applicationIcon;
        }

        var command = UninstallerExecutable().Match(app.UninstallCommand);
        if (!command.Success) return null;
        var executable = LocalPath(command.Groups[1].Value);
        // Maintenance binaries in the Windows directory are shared by many unrelated apps.
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + Path.DirectorySeparatorChar;
        return executable is not null && !executable.StartsWith(windows, StringComparison.OrdinalIgnoreCase)
            ? ExtractIcon(executable, 0)
            : null;
    }

    internal static string? GetRegisteredIconPath(string value, out int index)
    {
        var match = ResourceIndex().Match(value);
        index = match.Success && int.TryParse(match.Groups[1].Value, out var number) ? number : 0;
        return LocalPath(match.Success ? value[..match.Index] : value);
    }

    private static ImageSource? ExtractIcon(string value, int index)
    {
        var path = LocalPath(value);
        if (path is null || !File.Exists(path)) return null;
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".png" or ".jpg" or ".jpeg" or ".bmp") return LoadBitmap(path);
        if (extension is not (".exe" or ".dll" or ".ico")) return null;

        ExtractIconEx(path, index, out var icon, IntPtr.Zero, 1);
        if (icon == IntPtr.Zero) return null;
        try
        {
            var bitmap = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bitmap.Freeze();
            return bitmap;
        }
        finally { DestroyIcon(icon); }
    }

    private static ImageSource? LoadPackageLogo(string installLocation)
    {
        var location = LocalPath(installLocation);
        if (location is null) return null;
        var manifest = Path.Combine(location, "AppxManifest.xml");
        if (!File.Exists(manifest)) return null;
        using var reader = XmlReader.Create(manifest, new XmlReaderSettings { MaxCharactersInDocument = 1_000_000 });
        var package = XDocument.Load(reader);
        var visualElements = package.Descendants().Where(element => element.Name.LocalName == "VisualElements");
        string[] logoNames = ["Square44x44Logo", "SmallLogo", "Square150x150Logo", "Logo"];
        var logos = logoNames.SelectMany(name => visualElements.Select(element => element.Attribute(name)?.Value))
            .Concat(package.Root?.Elements().Where(element => element.Name.LocalName == "Properties")
                .SelectMany(element => element.Elements().Where(child => child.Name.LocalName == "Logo"))
                .Select(element => element.Value) ?? []);
        var packageRoot = Path.TrimEndingDirectorySeparator(location) + Path.DirectorySeparatorChar;

        foreach (var logo in logos.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Path.IsPathRooted(logo)) continue;
            var asset = Path.GetFullPath(Path.Combine(packageRoot, logo!));
            if (!asset.StartsWith(packageRoot, StringComparison.OrdinalIgnoreCase)) continue;
            var icon = FindPackageBitmap(asset);
            if (icon is not null) return icon;
        }
        return null;
    }

    private static ImageSource? FindPackageBitmap(string asset)
    {
        var extension = Path.GetExtension(asset);
        if (extension.ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg")) return null;
        var stem = asset[..^extension.Length];
        string[] qualifiers = [".targetsize-32_altform-unplated", ".targetsize-32", ".targetsize-48_altform-unplated",
            ".targetsize-48", "", ".scale-100", ".scale-125", ".scale-150", ".scale-200", ".scale-400"];
        foreach (var qualifier in qualifiers)
        {
            var path = stem + qualifier + extension;
            if (File.Exists(path)) return LoadBitmap(path);
        }
        return null;
    }

    private static BitmapImage? LoadBitmap(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > 4_000_000) return null;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 48;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static string? LocalPath(string value)
    {
        var path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || !Path.IsPathFullyQualified(path))
            return null;
        var fullPath = Path.GetFullPath(path);
        return new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType == DriveType.Fixed ? fullPath : null;
    }

    private static DrawingImage MakeFallback()
    {
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.SlateGray, null, new RectangleGeometry(new Rect(0, 0, 24, 24), 5, 5)));
        drawing.Children.Add(new GeometryDrawing(null, new Pen(Brushes.White, 1.4),
            Geometry.Parse("M 5,7 H 19 V 17 H 5 Z M 5,10 H 19")));
        var icon = new DrawingImage(drawing);
        icon.Freeze();
        return icon;
    }

    [GeneratedRegex(@",\s*(-?[0-9]+)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ResourceIndex();

    [GeneratedRegex("""^\s*"?([^"]+?\.exe)(?:"|\s|$)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UninstallerExecutable();

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr largeIcon, IntPtr smallIcons, uint count);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
