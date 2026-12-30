using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace KiyoControl;

/// <summary>How to connect an AI assistant, from the ⋯ menu.</summary>
public static class AssistantDialog
{
    public static void Show(Window owner, AssistantControl assistant)
    {
        var problem = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0xC5, 0x18)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var allow = new ToggleButton { Style = Res<Style>("Switch"), IsChecked = assistant.Allowed };
        System.Windows.Automation.AutomationProperties.SetName(allow, "Allow AI assistants to control the camera");
        void ShowProblem()
        {
            problem.Text = assistant.Problem
                ?? (File.Exists(AssistantControl.Helper) ? "" : "kiyoctl.exe is missing next to the app, so assistants can't connect. Use the installed or portable version.");
            problem.Visibility = problem.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        allow.Checked += (_, _) => { assistant.Allowed = true; ShowProblem(); };
        allow.Unchecked += (_, _) => { assistant.Allowed = false; ShowProblem(); };
        ShowProblem();

        var allowRow = new DockPanel { Margin = new Thickness(0, 16, 0, 0) };
        DockPanel.SetDock(allow, Dock.Right);
        allowRow.Children.Add(allow);
        allowRow.Children.Add(new TextBlock { Text = "Allow AI assistants to control the camera", VerticalAlignment = VerticalAlignment.Center });

        var done = new Button { Content = "Done", Style = Res<Style>("GreenButton"), IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var dialog = new Window
        {
            Title = "Connect AI Assistant",
            Owner = owner,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = Res<Brush>("SurfaceBrush"),
            Foreground = Res<Brush>("TextBrush"),
            FontFamily = owner.FontFamily,
            FontSize = owner.FontSize,
            Content = new StackPanel
            {
                Margin = new Thickness(24),
                Children =
                {
                    new TextBlock { Text = "Talk to your camera", FontSize = 18, FontWeight = FontWeights.SemiBold },
                    new TextBlock
                    {
                        Text = "Ask your AI assistant things like “Give me the best settings for recording a video”. It can look through the camera, change settings and, when you agree, save them.",
                        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0),
                    },
                    allowRow,
                    problem,
                    new TextBlock
                    {
                        Text = "While this is on, programs you run on this PC can take photos with the camera through Kiyo Control. Photos an assistant takes are sent to the company behind it.",
                        Style = Res<Style>("Caption"), Margin = new Thickness(0, 10, 0, 0),
                    },
                    new Border { Height = 1, Background = Res<Brush>("DividerBrush"), Margin = new Thickness(0, 16, 0, 16) },
                    new TextBlock { Text = "Connect once", FontWeight = FontWeights.SemiBold },
                    Row("Claude Code", "Paste the command in a terminal.", AssistantControl.CodeCommand),
                    Row("Claude Desktop", "Settings › Developer › Edit Config, then restart Claude.", AssistantControl.Config),
                    Row("Other apps", "Any assistant that can run a local MCP server, such as Cursor.", AssistantControl.Config),
                    done,
                },
            },
        };
        done.Click += (_, _) => dialog.Close();
        dialog.ShowDialog();
    }

    private static UIElement Row(string title, string help, string text)
    {
        var copy = new Button { Content = "Copy", Style = Res<Style>("GreyButton"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(copy, $"Copy for {title}");
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(text); copy.Content = "Copied"; }
            catch (ExternalException) { copy.Content = "Try again"; } // another program holds the clipboard
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (_, _) => { timer.Stop(); copy.Content = "Copy"; };
            timer.Start();
        };
        var row = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(copy, Dock.Right);
        row.Children.Add(copy);
        row.Children.Add(new StackPanel
        {
            Children = { new TextBlock { Text = title }, new TextBlock { Text = help, Style = Res<Style>("Caption"), Margin = new Thickness(0, 2, 0, 0) } },
        });
        return row;
    }

    private static T Res<T>(string key) => (T)System.Windows.Application.Current.Resources[key];
}
