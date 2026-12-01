using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Navigation;

namespace WindowsAppsUninstaller;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        var assembly = typeof(AboutWindow).Assembly;
        var publisher = assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ?? "CloudCoreSoft";
        VersionText.Text = $"Version {assembly.GetName().Version?.ToString(3)}";
        PublisherText.Text = publisher;
        SignatureText.Text = publisher;
        CopyrightText.Text = assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright;
    }

    private void PublisherLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not open publisher website", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
