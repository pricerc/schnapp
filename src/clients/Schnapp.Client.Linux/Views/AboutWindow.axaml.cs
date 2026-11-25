namespace Schnapp.Client.Linux.Views;

using System;
using System.Reflection;

using Avalonia.Controls;
using Avalonia.Interactivity;

using Schnapp.Client.Core.Config;

/// <summary>Product identity for the Linux tray client.</summary>
public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        var asm = typeof(AboutWindow).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = string.IsNullOrWhiteSpace(info)
            ? asm.GetName().Version?.ToString() ?? "unknown"
            : info;
        ProductTitle.Text = "Schnapp Client for Linux";
        VersionText.Text = "Version " + version;

        string configDir;
        string dataDir;
        try { configDir = ClientPaths.GetConfigDirectory(); }
        catch { configDir = "(unavailable)"; }
        try { dataDir = ClientPaths.GetDataDirectory(); }
        catch { dataDir = "(unavailable)"; }

        DetailText.Text =
            "Desktop capture client for Schnapp."
            + Environment.NewLine + Environment.NewLine
            + "Runtime: " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription
            + Environment.NewLine
            + "OS: " + System.Runtime.InteropServices.RuntimeInformation.OSDescription
            + Environment.NewLine
            + "Config: " + configDir
            + Environment.NewLine
            + "Data: " + dataDir;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
