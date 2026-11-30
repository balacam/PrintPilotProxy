using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Input;
using PrintPilotProxy.App.Localization;

namespace PrintPilotProxy.Desktop;

internal static class DesktopControls
{
    internal static string Translate(string key) => LocalizationService.Instance[key];

    private static Binding Localized(string key) => new(nameof(LocalizationService.TranslationRevision))
    {
        Source = LocalizationService.Instance,
        Converter = new FuncValueConverter<int, string>(_ => Translate(key))
    };

    internal static TextBlock Label(string key, string? style = null)
    {
        var text = CreateText(style);
        text.Bind(TextBlock.TextProperty, Localized(key));
        return text;
    }

    internal static TextBlock Text(string binding, string? style = null)
    {
        var text = CreateText(style);
        text.Bind(TextBlock.TextProperty, new Binding(binding));
        return text;
    }

    private static TextBlock CreateText(string? style)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (style is not null)
            text.Classes.Add(style);
        return text;
    }

    internal static TextBlock Status()
    {
        var status = Text("StatusMessage", "status");
        status.Bind(TextBlock.ForegroundProperty, StatusColor("StatusIsError", "#9B293D", "#24594B"));
        status.Bind(Visual.IsVisibleProperty, new Binding("StatusMessage") { Converter = StringConverters.IsNotNullOrEmpty });
        return status;
    }

    internal static Binding StatusColor(string property, string active, string normal)
    {
        var activeBrush = Brush.Parse(active);
        var normalBrush = Brush.Parse(normal);
        return new Binding(property)
        {
            Converter = new FuncValueConverter<bool, IBrush>(value => value ? activeBrush : normalBrush)
        };
    }

    internal static Button Action(string key, string command, bool primary = false)
    {
        var button = new Button();
        if (primary)
            button.Classes.Add("primary");
        button.Bind(ContentControl.ContentProperty, Localized(key));
        button.Bind(Button.CommandProperty, new Binding(command));
        return button;
    }

    internal static Control Field(string key, Control input)
    {
        var label = Label(key, "detail");
        input.Bind(AutomationProperties.NameProperty, Localized(key));
        var field = Stack(label, input);
        field.Spacing = 5;
        return field;
    }

    internal static TextBox Input(string binding, bool password = false, string? enabled = null)
    {
        var input = new TextBox();
        if (password)
            input.PasswordChar = '●';
        if (enabled is not null)
            input.Bind(InputElement.IsEnabledProperty, new Binding(enabled));
        input.Bind(TextBox.TextProperty, new Binding(binding, BindingMode.TwoWay));
        return input;
    }

    internal static ComboBox Choice(string items, string selected, string? display = null)
    {
        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        combo.Bind(ItemsControl.ItemsSourceProperty, new Binding(items));
        combo.Bind(SelectingItemsControl.SelectedItemProperty, new Binding(selected, BindingMode.TwoWay));
        if (display is not null)
            combo.DisplayMemberBinding = new Binding(display);
        return combo;
    }

    internal static RadioButton Radio(string key, string binding, string group)
    {
        var radio = new RadioButton { GroupName = group };
        radio.Bind(ContentControl.ContentProperty, Localized(key));
        radio.Bind(ToggleButton.IsCheckedProperty, new Binding(binding, BindingMode.TwoWay));
        return radio;
    }

    internal static CheckBox Check(string key, string binding)
    {
        var checkbox = new CheckBox();
        checkbox.Bind(ContentControl.ContentProperty, Localized(key));
        checkbox.Bind(ToggleButton.IsCheckedProperty, new Binding(binding, BindingMode.TwoWay));
        return checkbox;
    }

    internal static WrapPanel Actions(params Control[] children)
    {
        var panel = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        foreach (var child in children)
            panel.Children.Add(child);
        return panel;
    }

    internal static Control Metric(string key, string binding) => new StackPanel
    {
        Spacing = 4,
        MinWidth = 140,
        Children = { Label(key, "detail"), Text(binding, "section") }
    };

    internal static StackPanel Stack(params Control[] controls)
    {
        var stack = new StackPanel { Spacing = 12 };
        foreach (var control in controls)
            stack.Children.Add(control);
        return stack;
    }

    internal static Grid Columns(params Control[] controls)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        foreach (var control in controls)
        {
            Grid.SetColumn(control, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            grid.Children.Add(control);
        }
        return grid;
    }

    internal static Border Panel(Control content)
    {
        var border = new Border { Child = content };
        border.Classes.Add("panel");
        return border;
    }

    internal static Border Section(string key, params Control[] controls) =>
        Panel(Stack([Label(key, "section"), .. controls]));

    internal static DataGrid Table(string items, params (string Key, string Binding)[] columns)
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            Height = 235,
            IsReadOnly = true,
            CanUserReorderColumns = false,
            SelectionMode = DataGridSelectionMode.Single
        };
        grid.Bind(DataGrid.ItemsSourceProperty, new Binding(items));
        foreach (var (key, binding) in columns)
        {
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = Label(key),
                Binding = new Binding(binding),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                MinWidth = 100
            });
        }
        return grid;
    }
}
