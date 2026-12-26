using System.IO;
using System.Net.Http;
using System.Windows;
using Sysoptimizer.Services;

namespace Sysoptimizer;

/// <summary>"Update available": the new version's notes, Later or Update now. (What's new after an update is WhatsNewWindow.)</summary>
public partial class UpdateDialog : Window
{
    private readonly Updater.Release _release;
    private readonly CancellationTokenSource _cancel = new();

    public UpdateDialog(Window owner, Updater.Release release)
    {
        InitializeComponent();
        Owner = owner;
        _release = release;
        SourceInitialized += (_, _) => WindowGlass.EnableMica(this);
        WhatsNewWindow.Render(Notes, (release.Notes.Trim() == "" ? "No release notes." : release.Notes).Split('\n'));
        Heading.Text = $"Sysoptimizer {release.Version} is available";
        Sub.Text = $"You have {Updater.Current}. The installer is {CleanupService.FormatSize(release.AssetSize)}.";
        if (Updater.Waiting?.Version == release.Version)
        {
            Heading.Text = $"Sysoptimizer {release.Version} is ready to install";
            Sub.Text = $"You have {Updater.Current}. It is downloaded and checked, ready to install.";
            UpdateButton.Content = "Install and restart";
        }
        Closed += (_, _) => _cancel.Cancel();
    }

    private void Later_Click(object sender, RoutedEventArgs e) => Close();

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = LaterButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Status.Text = Updater.Waiting?.Version == _release.Version ? "Checking the file..." : "Downloading...";
        try
        {
            var progress = new Progress<double>(p => { Progress.Value = p; Status.Text = $"Downloading... {p * 100:0}%"; });
            var installer = await Updater.Download(_release, progress, _cancel.Token);
            Status.Text = "Installing — Sysoptimizer will restart.";
            Updater.InstallAndRestart(_release, installer, Owner.IsVisible);
            System.Windows.Application.Current.Shutdown(); // the installer replaces our files; nothing of ours may stay
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            Progress.Visibility = Visibility.Collapsed;
            Status.Text = ex.Message;
            UpdateButton.IsEnabled = LaterButton.IsEnabled = true;
        }
    }
}
