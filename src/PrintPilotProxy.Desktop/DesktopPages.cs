using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using PrintPilotProxy.App.Services;
using static PrintPilotProxy.Desktop.DesktopControls;

namespace PrintPilotProxy.Desktop;

internal sealed class DesktopPages : IPageViewFactory
{
    public object CreateView(string pageName)
    {
        var content = pageName switch
        {
            "Dashboard" => Dashboard(),
            "NetworkSettings" => Network(),
            "AllowedClients" => Clients(),
            "Service" => Service(),
            "Firewall" => Firewall(),
            "Logs" => Logs(),
            "Diagnostics" => Diagnostics(),
            "Security" => Security(),
            "Language" => Language(),
            "About" => About(),
            _ => throw new ArgumentOutOfRangeException(nameof(pageName), pageName, null)
        };
        var body = Stack(Label("Page." + pageName, "title"), content);
        body.Margin = new Thickness(22, 16, 22, 28);
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body
        };
    }

    public void AttachViewModel(object view, object viewModel) => ((Control)view).DataContext = viewModel;

    private static Control Dashboard() => Stack(
        Panel(new WrapPanel
        {
            ItemSpacing = 20,
            LineSpacing = 16,
            Children =
            {
                Metric("Dash.ProxyState", "ProxyState"), Metric("Dash.Uptime", "UptimeString"),
                Metric("Dash.TotalRequests", "TotalRequests"), Metric("Dash.Errors", "TotalErrors")
            }
        }),
        Panel(new WrapPanel
        {
            ItemSpacing = 20,
            LineSpacing = 16,
            Children =
            {
                Metric("Dash.ListeningAddress", "ListeningAddress"), Metric("Dash.AccessMode", "AccessMode"),
                Metric("Dash.AllowedClients", "AllowedClientsCount"), Metric("Dash.AllowedPorts", "AllowedPorts")
            }
        }),
        Section("Dash.RecentActivity", ActivityTable("RecentActivities"), Action("Action.Refresh", "RefreshCommand")));

    private static Control Network()
    {
        var adapters = Choice("DetectedAdapters", "SelectedAdapter", "DisplayName");
        adapters.Bind(Control.IsEnabledProperty, new Binding("IsAdapterSelectionEnabled"));
        var upstream = Stack(
            Columns(Field("Net.UpstreamHost", Input("UpstreamHost")), Field("Net.UpstreamPort", Input("UpstreamPort"))),
            Columns(Field("Net.UpstreamUsername", Input("UpstreamUsername")),
                Field("Net.UpstreamPassword", Input("UpstreamPassword", password: true))),
            Label("Net.UpstreamPasswordHint", "detail"));
        upstream.Bind(Control.IsEnabledProperty, new Binding("UpstreamModeManual"));

        var editor = Stack(
            Section("Net.ListenerMode",
                Actions(Radio("Net.ModeAuto", "ModeAuto", "listen"), Radio("Net.ModeAllInterfaces", "ModeAllInterfaces", "listen"),
                    Radio("Net.ModeAdapter", "ModeSpecificAdapter", "listen"),
                    Radio("Net.ModeSpecificIp", "ModeSpecificIp", "listen")),
                Columns(Field("Net.ChooseInterface", adapters),
                    Field("Net.ModeSpecificIp", Input("SpecificIpAddress", enabled: "IsSpecificIpEnabled")))),
            Section("Net.PortAndLimits",
                Columns(Field("Net.ProxyPort", Input("ProxyPort")), Field("Net.MaxConnections", Input("MaxConnections")),
                    Field("Net.TimeoutSeconds", Input("ConnectionTimeoutSeconds")))),
            Section("Net.InternetConnection",
                Actions(Radio("Net.UpstreamDirect", "UpstreamModeDirect", "upstream"),
                    Radio("Net.UpstreamManual", "UpstreamModeManual", "upstream")),
                upstream,
                Action("Net.TestConnection", "TestConnectionCommand")),
            Section("Net.SecurityAndAccess",
                Actions(Radio("Net.ClientAccessAllowList", "ClientAccessAllowList", "network-access"),
                    Radio("Net.ClientAccessAllowAll", "ClientAccessAllowAll", "network-access")),
                Check("Net.AllowAllDestinationPorts", "AllowAllDestinationPorts"),
                Field("Net.AllowedPortsWithHint", Input("AllowedDestinationPortsText", enabled: "!AllowAllDestinationPorts"))),
            Actions(Action("Action.Apply", "ApplyCommand", primary: true), Action("Action.Reload", "LoadCommand"),
                Action("Action.Reset", "ResetCommand")));
        editor.Bind(Control.IsEnabledProperty, new Binding("!IsBusy"));
        return Stack(Status(), editor);
    }

    private static Control Clients()
    {
        var clients = Table("Clients", ("Cli.ColName", "Name"), ("Cli.ColIpOrCidr", "IpOrCidr"),
            ("Cli.ColDescription", "Description"), ("Cli.ColEnabled", "IsEnabled"));
        clients.Bind(DataGrid.SelectedItemProperty, new Binding("SelectedClient", BindingMode.TwoWay));
        var editor = Stack(
            Section("Cli.ClientAccessMode",
                Radio("Cli.AllowListWithHint", "ModeAllowList", "acl"),
                Radio("Cli.AllowAllWithHint", "ModeAllowAll", "acl")),
            Section("Cli.ClientList", clients, Actions(Action("Desktop.ToggleEnabled", "ToggleClientEnabledCommand"),
                Action("Cli.RemoveSelected", "RemoveClientCommand"))),
            Section("Cli.AddClient",
                Columns(Field("Cli.Name", Input("NewClientName")), Field("Cli.IpOrCidr", Input("NewClientIpOrCidr"))),
                Field("Cli.DescriptionOptional", Input("NewClientDescription")),
                Action("Action.Add", "AddClientCommand")),
            Actions(Action("Action.Apply", "ApplyCommand", primary: true), Action("Action.Reload", "LoadCommand")));
        editor.Bind(Control.IsEnabledProperty, new Binding("!IsBusy"));
        return Stack(Status(), editor);
    }

    private static Control Service() => Stack(
        Status(),
        Section("Svc.WindowsServiceControl", Label("Svc.RequiresAdmin", "detail"),
            Metric("Svc.ServiceStatus", "WindowsServiceState"),
            Actions(Action("Svc.StartService", "StartServiceCommand"), Action("Svc.StopService", "StopServiceCommand"),
                Action("Svc.RestartService", "RestartServiceCommand"))),
        Section("Svc.ProxyEngineControl",
            Columns(Metric("Svc.ProxyState", "ProxyStateText"), Metric("Svc.Listening", "ListeningAddress"),
                Metric("Svc.Uptime", "Uptime")),
            Columns(Metric("Svc.ActiveConnections", "ActiveConnections"), Metric("Svc.TotalRequests", "TotalRequests"),
                Metric("Svc.TotalErrors", "TotalErrors")),
            Actions(Action("Svc.StartEngine", "StartProxyEngineCommand", primary: true),
                Action("Svc.StopEngine", "StopProxyEngineCommand"), Action("Svc.RestartEngine", "RestartProxyEngineCommand")),
            Check("Svc.AutoRestart", "AutoRestartOnFailure"), Action("Svc.ApplyRecovery", "UpdateAutoRestartCommand")),
        Action("Action.Refresh", "RefreshCommand"));

    private static Control Firewall()
    {
        var managed = Section("Fw.Rule",
            Columns(Metric("Fw.Rule", "RuleName"), Metric("Fw.Port", "RulePort"), Metric("Fw.Protocol", "RuleProtocol")),
            Metric("Fw.LocalScope", "RuleScope"),
            Actions(Action("Fw.Msgs.CreateUpdate", "ApplyRuleCommand", primary: true),
                Action("Fw.Msgs.RemoveRule", "RemoveRuleCommand")));
        managed.Bind(Control.IsVisibleProperty, new Binding("IsManaged"));
        managed.Bind(Control.IsEnabledProperty, new Binding("!IsBusy"));

        var examples = Text("ManualCommands");
        examples.FontFamily = FontFamily.Parse("monospace");
        var copy = Action("Fw.CopyCommands", "CopyManualCommandsCommand");
        var linux = Stack(examples, copy);
        linux.IsVisible = OperatingSystem.IsLinux();
        var manual = Section("Fw.NotManagedBadge", Text("NotManagedText"), linux);
        manual.Bind(Control.IsVisibleProperty, new Binding("IsNotManaged"));

        var status = Text("RuleStatus", "section");
        status.Bind(Control.IsVisibleProperty, new Binding("IsManaged"));
        return Stack(status, Status(), managed, manual, Action("Action.Refresh", "LoadCommand"));
    }

    private static Control Logs()
    {
        var access = ActivityTable("AccessLogs");
        access.Bind(Control.IsVisibleProperty, new Binding("ShowAccessLogs"));
        var system = Table("SystemLogs", ("Logs.ColTime", "Timestamp"), ("Desktop.LogLevel", "Level"),
            ("Desktop.LogMessage", "Message"));
        var details = Text("SelectedItem.RawText", "detail");
        details.DataContext = system;
        details.FontFamily = FontFamily.Parse("monospace");
        var systemPane = Stack(system, details);
        systemPane.Bind(Control.IsVisibleProperty, new Binding("ShowSystemLogs"));
        return Stack(Status(), Panel(Stack(
            Actions(Radio("Logs.ClientAccessLogs", "ShowAccessLogs", "log"),
                Radio("Logs.ServiceSystemLogs", "ShowSystemLogs", "log")),
            access, systemPane,
            Actions(Action("Action.Refresh", "RefreshCommand", primary: true), Action("Logs.Copy", "CopyToClipboardCommand"),
                Action("Logs.ClearView", "ClearViewCommand"), Action("Logs.OpenFolder", "OpenLogFolderCommand")))));
    }

    private static Control Diagnostics() => Stack(
        Panel(Actions(Text("OverallStatus", "section"), Action("Diag.RunAll", "RunAllCommand", primary: true))),
        Checks("Results", "StatusLabel"));

    private static Control Security()
    {
        var hosts = new ListBox { Height = 130 };
        hosts.Bind(ItemsControl.ItemsSourceProperty, new Binding("Hosts"));
        var remove = Action("Cli.RemoveSelected", "RemoveHostCommand");
        remove.Bind(Button.CommandParameterProperty, new Binding("SelectedItem") { Source = hosts });
        var emptyWarning = Label("Sec.Hosts.Msgs.EmptyList", "detail");
        emptyWarning.Bind(Control.IsVisibleProperty, new Binding("ShowEmptyWarning"));
        var apply = Action("Action.Apply", "ApplyCommand", primary: true);
        apply.Bind(Control.IsEnabledProperty, new Binding("IsLoaded"));
        var fields = Stack(Check("Sec.Hosts.Enable", "IsEnabled"), hosts,
            Field("Sec.Hosts.Entry", Input("NewHost")), emptyWarning,
            Actions(Action("Action.Add", "AddHostCommand"), remove, apply, Action("Action.Reload", "LoadCommand")));
        fields.Bind(Control.IsEnabledProperty, new Binding("!IsBusy"));
        var editor = Section("Sec.Hosts.Title", Label("Sec.Hosts.Hint", "detail"), fields, Status());
        editor.Bind(Control.DataContextProperty, new Binding("DestinationHosts"));
        return Stack(editor, Section("Sec.Title", Text("OverallStatus"),
            Action("Sec.RerunAudit", "RunAuditCommand"), Checks("Checks", "LevelLabel")));
    }

    private static Control Language() => Section("Lang.Title", Label("Lang.Description", "detail"),
        Choice("Languages", "SelectedLanguage", "DisplayName"), Action("Action.Apply", "ApplyCommand", primary: true), Status());

    private static Control About() => Stack(Panel(Label("About.Description")),
        Section("About.SystemInfo",
            Columns(Metric("About.Version", "Version"), Metric("About.Runtime", "FrameworkDescription")),
            Columns(Metric("About.Platform", "OsDescription"), Metric("About.Architecture", "Architecture")),
            Metric("About.InstallLocation", "InstallPath"),
            Actions(Action("About.CopySysInfo", "CopySystemInfoCommand"), Action("About.OpenConfig", "OpenConfigDirectoryCommand"),
                Action("About.OpenLogs", "OpenLogsDirectoryCommand")), Status()));

    private static DataGrid ActivityTable(string items) => Table(items,
        ("Dash.ColTime", "Time"), ("Dash.ColClientIp", "ClientIp"), ("Dash.ColMethod", "Method"),
        ("Dash.ColDestination", "Destination"), ("Dash.ColStatus", "Status"));

    private static ItemsControl Checks(string items, string state)
    {
        var list = new ItemsControl
        {
            ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Spacing = 8 }),
            ItemTemplate = new FuncDataTemplate<object>((_, _) =>
                Panel(Stack(Actions(Text(state), Text("Name", "section")), Text("Description", "detail"),
                    Text("Message"), Text("Remediation", "detail"))))
        };
        list.Bind(ItemsControl.ItemsSourceProperty, new Binding(items));
        return list;
    }
}
