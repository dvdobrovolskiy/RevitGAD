using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.UI;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using RevitGAD;

namespace RevitHostSmoke;

public sealed class Smoke : IExternalApplication
{
    private App product;
    public Result OnStartup(UIControlledApplication app)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REVITGAD_SMOKE_RESULT"))) return Result.Succeeded;
        if (!DockablePane.PaneIsRegistered(App.PaneId))
        {
            product = new App();
            product.OnStartup(app);
        }
        app.ControlledApplication.ApplicationInitialized += Run;
        return Result.Succeeded;
    }
    public Result OnShutdown(UIControlledApplication app)
    {
        app.ControlledApplication.ApplicationInitialized -= Run;
        product?.OnShutdown(app);
        return Result.Succeeded;
    }
    private static void Run(object sender, ApplicationInitializedEventArgs args)
    {
        string output = Environment.GetEnvironmentVariable("REVITGAD_SMOKE_RESULT");
        if (string.IsNullOrEmpty(output)) return;
        try
        {
            var application = (Autodesk.Revit.ApplicationServices.Application)sender;
            if (!DockablePane.PaneIsRegistered(App.PaneId)) throw new Exception("Production pane registration failed.");
            var path = Path.Combine(Path.GetDirectoryName(output),"Roundtrip.rvt");
            string key, lastToken;
            var doc = application.NewProjectDocument(UnitSystem.Metric);
            try
            {
                CheckModel(doc);
                doc.SaveAs(path);
                var state = ProjectState.For(doc);
                key = state.StorageKey; lastToken = state.Token;
                new History(key,doc.Title).Append("user","Disposable reopen test");
            }
            finally { doc.Close(false); }
            for (int pass=0; pass<2; pass++)
            {
                var reopened = application.OpenDocumentFile(path);
                try
                {
                    var state = ProjectState.For(reopened);
                    if (state.StorageKey != key || state.Token == lastToken || new History(key,reopened.Title).Entries.Count != 1)
                        throw new Exception("Reopen lost project history or reused a stale edit token.");
                    lastToken = state.Token;
                }
                finally { reopened.Close(false); }
            }
            File.WriteAllText(output, "PASS registered pane, context, rejected edit, native level and walls, read-back, stale-project guard, rollback and two RVT reopens with project history.");
        }
        catch (Exception ex) { File.WriteAllText(output, "FAIL " + ex); }
    }

    private static void CheckModel(Document doc)
    {
        var state = ProjectState.For(doc);
        JsonNode Call(string name, JsonObject input, bool allow = true)
        {
            if (ToolCatalog.IsWrite(name)) input["project"] = state.Token;
            return JsonNode.Parse(RevitTools.Execute(doc,doc.ActiveView,Array.Empty<ElementId>(),name,input,state.Token,null,_ => allow))["result"];
        }
        if ((string)Call("get_context",new())["units"] != "metres") throw new Exception("Context units.");
        int Count() => new FilteredElementCollector(doc).OfClass(typeof(Level)).GetElementCount();
        int original = Count();
        var level = new JsonObject { ["name"]="GAD smoke level", ["elevation"]=10.0 };
        try { Call("create_level",level,false); throw new Exception("Decline did not stop write."); }
        catch (OperationCanceledException) { }
        if (Count()!=original) throw new Exception("Declined write changed document.");
        using var group = new TransactionGroup(doc,"RevitGAD smoke");
        group.Start();
        string id = (string)Call("create_level",level)["id"];
        if (Count()!=original+1 || ((Level)doc.GetElement(new ElementId(long.Parse(id)))).Name!="GAD smoke level") throw new Exception("Level read-back failed.");
        string wallType = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().First(t=>t.Kind==WallKind.Basic).Id.Value.ToString();
        var walls = Call("create_walls",new JsonObject { ["level"]=id, ["type"]=wallType, ["height"]=3.0, ["points"]=JsonNode.Parse("[[0,0],[4,0],[4,3]]") });
        if (walls.AsArray().Count!=2) throw new Exception("Wrong wall count.");
        var wall = (Wall)doc.GetElement(new ElementId(long.Parse((string)walls[0]["id"])));
        if (Math.Abs(UnitUtils.ConvertFromInternalUnits(((LocationCurve)wall.Location).Curve.Length,UnitTypeId.Meters)-4)>0.001) throw new Exception("Wall units.");
        try { RevitTools.Execute(doc,doc.ActiveView,Array.Empty<ElementId>(),"create_level",level,"different-project",null,_=>true); throw new Exception("Accepted stale write."); }
        catch (InvalidOperationException) { }
        group.RollBack();
        if (Count()!=original || wall.IsValidObject) throw new Exception("Rollback failed.");
    }
}
