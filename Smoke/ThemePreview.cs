using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WindowsAppsUninstaller;
using WindowsAppsUninstaller.Models;
using WindowsAppsUninstaller.Services;

internal static class ThemePreview
{
    public static int Render(string output)
    {
        var error = 0;
        var thread = new Thread(() =>
        {
            try { RenderViews(output); }
            catch (Exception ex) { Console.Error.WriteLine(ex); error = 1; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return error;
    }

    private static void RenderViews(string output)
    {
        Directory.CreateDirectory(output);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/WindowsAppsUninstaller;component/GlassTheme.xaml", UriKind.Relative)
        });
        var window = new MainWindow();
        var installed = Task.Run(() => new AppInventoryService().LoadAsync()).GetAwaiter().GetResult();
        var samples = installed.Where(entry => entry.CanUninstall && entry.Icon != AppIconLoader.FallbackIcon)
            .GroupBy(entry => entry.Kind).SelectMany(group => group.Take(6)).OrderBy(entry => entry.DisplayName).ToArray();
        for (var index = 0; index < samples.Length; index++)
        {
            samples[index].IsMarked = index < 2;
            window.Apps.Add(samples[index]);
        }
        var leftovers = new LeftoverItem[]
        {
            new() { AppName = "Sample Editor", Kind = LeftoverKind.Folder, Location = @"C:\ProgramData\Sample Editor\Cache",
                Reason = "Registered install location still exists", SizeBytes = 24_000_000, IsSelected = true },
            new() { AppName = "Sample Editor", Kind = LeftoverKind.RegistryKey, Location = @"HKCU\SOFTWARE\Sample Editor (64-bit)",
                Reason = "Registry key name matches the selected app", IsSelected = true },
            new() { AppName = "Sample Sync", Kind = LeftoverKind.File, Location = @"C:\Users\Example\AppData\Local\Sample Sync\Logs\previous.log",
                Reason = "Name matches the selected app", Confidence = MatchConfidence.Medium, SizeBytes = 128_000 }
        };
        foreach (var item in leftovers) window.Leftovers.Add(item);
        window.History.Add(new CleanupRecord
        {
            AppName = "Sample Editor", Kind = LeftoverKind.Folder, OriginalLocation = @"C:\ProgramData\Sample Editor\Cache"
        });
        SetText(window, "ScanTargetText", "2 apps");
        SetText(window, "LeftoverSummaryText", "3 items · 2 high-confidence");
        SetText(window, "StatusText", "Ready");

        var tabs = (TabControl)window.FindName("MainTabs");
        var grid = (DataGrid)window.FindName("AppsGrid");
        Save(window, output,
            ("01-installed-apps.png", 1240, 790, () =>
            {
                foreach (var entry in samples.Take(2)) grid.SelectedItems.Add(entry);
            }),
            ("02-leftover-review.png", 980, 650, () =>
            {
                tabs.SelectedIndex = 1;
                foreach (var button in new[] { "SelectHighButton", "CleanupButton", "DeleteLeftoversButton" })
                    ((Button)window.FindName(button)).IsEnabled = true;
            }),
            ("04-compact-installed-apps.png", 980, 650, () => tabs.SelectedIndex = 0),
            ("05-quarantine.png", 1240, 790, () => tabs.SelectedIndex = 2));
        var confirmation = new DirectRemovalWindow(leftovers.Take(2).ToArray(), null);
        Save(confirmation, output, ("03-confirmation.png", 820, 440, null));
        confirmation.Close();
        var about = new AboutWindow();
        Save(about, output, ("06-about.png", 510, 362, null));
        about.Close();
        window.Close();
        app.Shutdown();
        Console.WriteLine($"WPF theme previews rendered to {output}");
    }

    private static void SetText(Window window, string name, string value) =>
        ((TextBlock)window.FindName(name)).Text = value;

    private static void Save(Window window, string output, params (string Name, int Width, int Height, Action? Setup)[] views)
    {
        var content = (UIElement)window.Content;
        window.Content = null;
        var surface = new Border
        {
            Background = window.Background, Child = content, Resources = window.Resources,
            DataContext = window.DataContext, UseLayoutRounding = window.UseLayoutRounding
        };
        surface.SetValue(TextElement.FontFamilyProperty, window.FontFamily);
        surface.SetValue(TextElement.FontSizeProperty, window.FontSize);
        surface.SetValue(TextElement.ForegroundProperty, window.Foreground);
        using var host = new HwndSource(new HwndSourceParameters("Uninstaller theme preview")
        {
            Width = views[0].Width, Height = views[0].Height, WindowStyle = 0x00800000
        });
        host.RootVisual = surface;
        foreach (var (name, width, height, setup) in views)
        {
            surface.Width = width;
            surface.Height = height;
            var size = new Size(width, height);
            surface.Measure(size);
            surface.Arrange(new Rect(size));
            surface.Dispatcher.Invoke(() => surface.UpdateLayout(), DispatcherPriority.ApplicationIdle);
            setup?.Invoke();
            surface.Dispatcher.Invoke(() => surface.UpdateLayout(), DispatcherPriority.ApplicationIdle);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(surface);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, name));
            encoder.Save(file);
        }
    }
}
