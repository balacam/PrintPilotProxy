using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PrintPilotProxy.App.ViewModels;
using static PrintPilotProxy.Desktop.DesktopControls;

namespace PrintPilotProxy.Desktop;

internal sealed class DesktopWindow : Window
{
    public DesktopWindow()
    {
        Title = "PrintPilotProxy";
        Width = 1120;
        Height = 760;
        MinWidth = 780;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Classes.Add("console");

        using var image = AssetLoader.Open(new Uri("avares://PrintPilotProxy.Desktop/Assets/app.png"));
        var brand = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(12, 8, 0, 18),
            Children =
            {
                new Image { Source = new Bitmap(image), Width = 32, Height = 32 },
                new TextBlock
                {
                    Text = Title, FontSize = 17, FontWeight = FontWeight.SemiBold,
                    Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center
                }
            }
        };

        var menu = new StackPanel { Spacing = 4, Children = { brand } };
        foreach (var page in MainViewModel.PageNames)
        {
            var button = Action(page == "Firewall" ? "Page.Firewall" : "Nav." + page, "NavigateCommand");
            button.Classes.Add("nav");
            button.CommandParameter = page;
            button.Bind(Button.BackgroundProperty, new Binding(nameof(MainViewModel.CurrentPageName))
            {
                Converter = new FuncValueConverter<string, IBrush>(current =>
                    current == page ? SelectedPageBrush : Brushes.Transparent)
            });
            menu.Children.Add(button);
        }

        var sidebar = new Border
        {
            Background = Brush.Parse("#172F49"),
            Padding = new Thickness(12),
            Child = new ScrollViewer { Content = menu }
        };

        var state = new WrapPanel
        {
            ItemSpacing = 24,
            Children = { Metric("MainWindow.Status", "ProxyStatus"), Metric("MainWindow.Listen", "ListenAddress") }
        };
        var header = new Border
        {
            Background = Brushes.White,
            BorderBrush = Brush.Parse("#D9E4EE"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(22, 12),
            Child = state
        };
        var health = Panel(Stack(Text("Health.Title", "section"), Text("Health.Text")));
        health.Classes.Add("health");
        health.Bind(IsVisibleProperty, new Binding("Health.HasIssue"));
        health.Bind(Border.BackgroundProperty, StatusColor("Health.IsError", "#FFF0F1", "#FFF4DB"));
        health.Bind(Border.BorderBrushProperty, StatusColor("Health.IsError", "#E9BEC5", "#E6CA8E"));
        health.Margin = new Thickness(22, 14, 22, 0);

        var pageHost = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        pageHost.Bind(ContentControl.ContentProperty, new Binding(nameof(MainViewModel.CurrentPage)));
        var loading = Label("Desktop.Connecting", "detail");
        loading.Margin = new Thickness(22);
        loading.Bind(IsVisibleProperty, new Binding(nameof(DataContext))
        {
            Source = this,
            Converter = ObjectConverters.IsNull
        });
        var body = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            Children = { header, health, pageHost, loading }
        };
        Grid.SetRow(health, 1);
        Grid.SetRow(pageHost, 2);
        Grid.SetRow(loading, 2);

        Content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("234,*"),
            Children = { sidebar, body }
        };
        Grid.SetColumn(body, 1);
    }

    private static readonly IBrush SelectedPageBrush = Brush.Parse("#315D81");
}
