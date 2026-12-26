using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Glide.App.UI;

/// Offers a new version: update now, be reminded at the next start, or skip it.
internal sealed class UpdateWindow : Window
{
    /// The folder with the new files, when the user chose to update and the download worked.
    public string? NewFiles { get; private set; }
    public bool Skipped { get; private set; }

    public UpdateWindow(Updater.Release release)
    {
#pragma warning disable WPF0001
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        FontFamily = Theme.Font;
        FontSize = 14;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Title = Brand.T("Wlide update");
        Brand.Apply(this);

        var body = new StackPanel { Margin = new(24) };
        body.Children.Add(new TextBlock { Text = Brand.T($"Wlide {release.Version} is available"), FontSize = 20, FontWeight = FontWeights.SemiBold });
        body.Children.Add(new TextBlock { Text = $"You have {Program.Version}. Your settings, shortcuts and saved tasks stay as they are.", TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new(0, 6, 0, 0) });
        if (release.Notes.Length > 0)
        {
            body.Children.Add(new TextBlock { Text = "What's new", FontWeight = FontWeights.SemiBold, Margin = new(0, 16, 0, 4) });
            var notes = new TextBlock { Text = release.Notes.Replace("\r", "").Replace("**", "").Replace("\n- ", "\n• ").Replace("\n## ", "\n"), TextWrapping = TextWrapping.Wrap };
            if (notes.Text.StartsWith("- ")) notes.Text = "• " + notes.Text[2..];
            body.Children.Add(new ScrollViewer { Content = notes, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        }
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 14, 0, 0), Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        body.Children.Add(status);

        var cancel = new CancellationTokenSource();
        Closed += (_, _) => cancel.Cancel();
        Button Make(string text, RoutedEventHandler click)
        {
            var b = new Button { Content = text, Margin = new(8, 0, 0, 0) };
            AutomationProperties.SetName(b, text);
            b.Click += click;
            return b;
        }
        var skip = Make("Skip this version", (_, _) => { Skipped = true; Close(); });
        var remind = Make("Remind me later", (_, _) => Close());
        remind.IsCancel = true;
        Button update = null!;
        update = Make("Update and restart", async (_, _) =>
        {
            update.IsEnabled = skip.IsEnabled = false;
            status.Visibility = Visibility.Visible;
            try
            {
                NewFiles = await Updater.Download(release, t => status.Text = t, cancel.Token);
                Close();
            }
            catch (Updater.UpdateException e)
            {
                status.Text = Brand.T(e.Message);
                update.IsEnabled = skip.IsEnabled = true;
            }
            catch (OperationCanceledException) { }
        });
        update.SetResourceReference(StyleProperty, "AccentButtonStyle");
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 20, 0, 0) };
        foreach (var b in new[] { skip, remind, update }) buttons.Children.Add(b);
        body.Children.Add(buttons);
        Content = body;
    }
}
