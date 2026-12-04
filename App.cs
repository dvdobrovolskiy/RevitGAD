// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.DB.Events;

namespace RevitGAD;

public sealed class App : IExternalApplication
{
    internal static readonly DockablePaneId PaneId = new(new Guid("076DE484-939C-4CBC-9CA0-F26A3C77331E"));
    internal static ChatPane Pane;
    public Result OnStartup(UIControlledApplication app)
    {
        HostQueue.Start();
        McpServer.WaitingForHost = () => HostQueue.Pending;
        McpServer.ExecuteTool = (name, args, ct) => HostQueue.Run(ui => RevitTools.Execute(ui,name,args,(string)args["project"],null),ct);
        Pane = new ChatPane();
        app.RegisterDockablePane(PaneId, "RevitGAD", Pane);
        var panel = app.CreateRibbonPanel("RevitGAD");
        panel.AddItem(new PushButtonData("RevitGAD.Chat", "RevitGAD\nChat", typeof(App).Assembly.Location, typeof(OpenChat).FullName));
        app.ControlledApplication.DocumentChanged += OnChange;
        app.ViewActivated += ViewActivated;
        Telemetry.HostRelease = app.ControlledApplication.VersionNumber;
        History.Cleanup();
        McpServer.Apply(Config.Load());
        Telemetry.StartSession();
        return Result.Succeeded;
    }
    private static void OnChange(object sender, DocumentChangedEventArgs e) => ProjectState.Changed(e.GetDocument());
    private static void ViewActivated(object sender, Autodesk.Revit.UI.Events.ViewActivatedEventArgs e) => Bind(e.CurrentActiveView?.Document);
    internal static void Bind(Document doc) => Pane.Bind(doc == null ? null : ProjectState.For(doc).StorageKey, doc?.Title);
    public Result OnShutdown(UIControlledApplication app)
    {
        app.ControlledApplication.DocumentChanged -= OnChange;
        app.ViewActivated -= ViewActivated;
        Pane?.Stop();
        McpServer.Stop();
        McpServer.ExecuteTool = null;
        McpServer.WaitingForHost = null;
        HostQueue.Close();
        Telemetry.EndSession();
        return Result.Succeeded;
    }
}

[Transaction(TransactionMode.Manual)]
public sealed class OpenChat : IExternalCommand
{
    public Result Execute(ExternalCommandData command, ref string message, ElementSet elements)
    {
        App.Bind(command.Application.ActiveUIDocument?.Document);
        command.Application.GetDockablePane(App.PaneId).Show();
        return Result.Succeeded;
    }
}
