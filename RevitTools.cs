// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace RevitGAD;

internal static class RevitTools
{
    internal static readonly Dictionary<string, BuiltInCategory> Categories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["walls"] = BuiltInCategory.OST_Walls, ["floors"] = BuiltInCategory.OST_Floors,
        ["doors"] = BuiltInCategory.OST_Doors, ["windows"] = BuiltInCategory.OST_Windows,
        ["rooms"] = BuiltInCategory.OST_Rooms, ["furniture"] = BuiltInCategory.OST_Furniture,
        ["levels"] = BuiltInCategory.OST_Levels, ["columns"] = BuiltInCategory.OST_StructuralColumns,
        ["beams"] = BuiltInCategory.OST_StructuralFraming, ["text"] = BuiltInCategory.OST_TextNotes
    };
    public static string Execute(UIApplication app, string name, JsonObject input, string expected, Telemetry.Turn metrics)
    {
        var ui = app.ActiveUIDocument ?? throw new InvalidOperationException("Open a Revit project first.");
        return Execute(ui.Document, ui.ActiveView, ui.Selection.GetElementIds(), name, input, expected, metrics, Confirm);
    }

    internal static string Execute(Document doc, View view, ICollection<ElementId> selected, string name, JsonObject input,
        string expected, Telemetry.Turn metrics, Func<string, bool> confirm)
    {
        var state = ProjectState.For(doc);
        void Check()
        {
            if (!string.IsNullOrEmpty(expected) && state.Token != expected)
                throw new InvalidOperationException("The active project or its revision changed. Read the model again before editing.");
        }
        Check();
        bool write = ToolCatalog.IsWrite(name);
        if (write && (string.IsNullOrEmpty(expected) || Str(input, "project") != expected))
            throw new InvalidOperationException("This edit needs the current project revision from get_context.");
        bool? approved = null;
        bool success = false;
        long mem = Telemetry.ProcMb();
        double cpu = Telemetry.CpuMs();
        var timer = Stopwatch.StartNew();
        try
        {
            object result;
            if (write)
            {
                if (name != "remember" && (doc.IsReadOnly || doc.IsFamilyDocument || doc.IsModifiable))
                    throw new InvalidOperationException("This command needs a writable project without another transaction in progress.");
                string preview = new JsonObject(input.Where(kv => kv.Key != "project").Select(kv =>
                    new KeyValuePair<string, JsonNode>(kv.Key, kv.Value?.DeepClone()))).ToJsonString();
                if (preview.Length > 8000) throw new ArgumentException("Split this edit into a smaller batch.");
                timer.Stop();
                approved = confirm(doc.Title + "\n" + name + "\n" + preview);
                timer.Start();
                if (approved != true) throw new OperationCanceledException("User declined the proposed change.");
                Check();
                if (name == "remember")
                {
                    var memory = Str(input,"scope") switch { "user" => Memory.LoadUser(), "project" => Memory.LoadDrawing(state.StorageKey, doc.Title), _ => throw new ArgumentException("Choose user or project.") };
                    var entry = memory.Add(Str(input,"note"), "preference");
                    result = new { saved = entry.Id };
                }
                else
                {
                    using var tx = new Transaction(doc, "RevitGAD · " + name);
                    if (tx.Start() != TransactionStatus.Started) throw new InvalidOperationException("Revit could not start the transaction.");
                    tx.SetFailureHandlingOptions(tx.GetFailureHandlingOptions().SetFailuresPreprocessor(new RollbackOnError()).SetClearAfterRollback(true));
                    try
                    {
                        result = Modify(doc, view, name, input);
                        if (tx.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Revit rolled back the edit.");
                    }
                    catch { if (tx.GetStatus() == TransactionStatus.Started) tx.RollBack(); throw; }
                }
            }
            else result = Read(doc, view, selected, name, input, state);
            success = true;
            return JsonSerializer.Serialize(new { project = state.Token, result });
        }
        finally
        {
            var after = Telemetry.ProcMb();
            metrics?.Tool(name, timer.Elapsed.TotalMilliseconds, Telemetry.CpuMs() - cpu, success, approved, after - mem, after);
        }
    }

    private static bool Confirm(string preview)
    {
        if (Config.Load().AutoApprove) return true;
        var dialog = new TaskDialog("RevitGAD") { MainInstruction = "Apply this change?", MainContent = preview,
            CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No, DefaultButton = TaskDialogResult.No };
        return dialog.Show() == TaskDialogResult.Yes;
    }
    private sealed class RollbackOnError : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor) =>
            accessor.GetFailureMessages().Any(f => f.GetSeverity() >= FailureSeverity.Error)
                ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
    }
    private static string Str(JsonObject o, string key) => o[key]?.GetValue<string>() ?? throw new ArgumentException("Missing " + key);
    private static double Feet(double metres)
    {
        if (!double.IsFinite(metres) || Math.Abs(metres) > 16000) throw new ArgumentOutOfRangeException(nameof(metres));
        return UnitUtils.ConvertToInternalUnits(metres, UnitTypeId.Meters);
    }
    private static double Length(JsonObject o, string key) => Feet(o[key]?.GetValue<double>() ?? throw new ArgumentException("Missing " + key));
    private static XYZ Point(JsonObject o) => new(Length(o,"x"), Length(o,"y"), Length(o,"z"));
    private static T Get<T>(Document doc, JsonObject o, string key) where T : Element =>
        long.TryParse(Str(o,key), out long n) && doc.GetElement(new ElementId(n)) is T found ? found : throw new ArgumentException("Invalid " + key + " for " + typeof(T).Name);
    private static object Brief(Element e) => new { id = e.Id.Value.ToString(), name = e.Name, category = e.Category?.Name, type = e.GetTypeId().Value.ToString() };
    private static object Read(Document doc, View view, ICollection<ElementId> ids, string name, JsonObject args, ProjectState state)
    {
        switch (name)
        {
            case "get_context":
                return new { title = doc.Title, key = state.StorageKey, view = view?.Name, readOnly = doc.IsReadOnly,
                    family = doc.IsFamilyDocument, selected = ids.Count, units = "metres",
                    levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(x => x.Elevation).Take(100)
                        .Select(l => new { id = l.Id.Value.ToString(), l.Name, elevation = UnitUtils.ConvertFromInternalUnits(l.ProjectElevation, UnitTypeId.Meters) }).ToArray() };
            case "get_selection": return ids.Take(100).Select(doc.GetElement).Where(e => e != null).Select(Brief).ToArray();
            case "get_element":
                var el = Get<Element>(doc,args,"id");
                return new { element = Brief(el), parameters = el.GetOrderedParameters().Take(80).Select(p => new { id = p.Id.Value.ToString(),
                    name = p.Definition.Name, value = (p.AsValueString() ?? (p.StorageType == StorageType.String ? p.AsString() : null))?.Truncate(512), kind = p.StorageType.ToString(), readOnly = p.IsReadOnly }).ToArray() };
            case "list_types":
            case "query_elements":
                if (!Categories.TryGetValue(Str(args,"category"), out var cat)) throw new ArgumentException("Unknown category.");
                var collector = new FilteredElementCollector(doc).OfCategory(cat);
                if (name == "list_types") return collector.WhereElementIsElementType().Cast<ElementType>().Take(100)
                    .Select(t => new { id = t.Id.Value.ToString(), family = t.FamilyName, name = t.Name }).ToArray();
                var filter = Str(args,"name");
                return collector.WhereElementIsNotElementType().Where(e => (e.Name ?? "").Contains(filter,StringComparison.OrdinalIgnoreCase)).Take(100).Select(Brief).ToArray();
            default: throw new ArgumentException("Unknown Revit tool.");
        }
    }

    private static object Modify(Document doc, View view, string name, JsonObject args)
    {
        switch (name)
        {
            case "create_level":
                var level = Level.Create(doc, Length(args,"elevation")); level.Name = Str(args,"name"); return Brief(level);
            case "create_walls":
            case "create_floor":
                var baseLevel = Get<Level>(doc,args,"level");
                var points = args["points"] as JsonArray ?? throw new ArgumentException("Expected a sequence of XY pairs.");
                if (points.Count < 2 || points.Count > 65) throw new ArgumentException("Use 2 to 65 XY points.");
                var xyz = points.Select(p => p is JsonArray xy && xy.Count == 2 ? new XYZ(Feet((double)xy[0]), Feet((double)xy[1]), baseLevel.ProjectElevation)
                    : throw new ArgumentException("Each point needs an X and Y.")).ToList();
                if (name == "create_floor" && !xyz[0].IsAlmostEqualTo(xyz[^1])) xyz.Add(xyz[0]);
                var lines = xyz.Zip(xyz.Skip(1), (a,b) => Line.CreateBound(a,b)).ToList();
                if (name == "create_floor")
                {
                    var ft = Get<FloorType>(doc,args,"type");
                    return Brief(Floor.Create(doc, new[] { CurveLoop.Create(lines.Cast<Curve>().ToList()) }, ft.Id, baseLevel.Id));
                }
                var wt = Get<WallType>(doc,args,"type"); var height = Length(args,"height");
                if (wt.Kind != WallKind.Basic || height <= 0) throw new ArgumentException("Use a basic wall type and positive height.");
                return lines.Select(line => Brief(Wall.Create(doc,line,wt.Id,baseLevel.Id,height,0,false,false))).ToArray();
            case "move_element":
                var move = Get<Element>(doc,args,"id");
                if (move is ElementType) throw new ArgumentException("Choose an instance.");
                ElementTransformUtils.MoveElement(doc,move.Id,Point(args)); return Brief(move);
            case "place_door_or_window":
                var symbol = Get<FamilySymbol>(doc,args,"type");
                if (symbol.Category?.Id.Value != (long)BuiltInCategory.OST_Doors && symbol.Category?.Id.Value != (long)BuiltInCategory.OST_Windows)
                    throw new ArgumentException("Choose a door or window type.");
                var host = Get<Wall>(doc,args,"wall"); var placementLevel = Get<Level>(doc,args,"level");
                if (!symbol.IsActive) { symbol.Activate(); doc.Regenerate(); }
                return Brief(doc.Create.NewFamilyInstance(Point(args), symbol, host, placementLevel, StructuralType.NonStructural));
            case "set_text_parameter":
                var target = Get<Element>(doc,args,"id");
                var param = target.Parameters.Cast<Parameter>().SingleOrDefault(p => p.Id.Value.ToString() == Str(args,"parameter"));
                if (param == null || param.IsReadOnly || param.StorageType != StorageType.String || !param.Set(Str(args,"value")))
                    throw new ArgumentException("Parameter could not be set. Choose a writable text parameter.");
                return Brief(target);
            case "create_text_note":
                return Brief(TextNote.Create(doc,view.Id,Point(args),Str(args,"text"),doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType)));
            default: throw new ArgumentException("Unknown edit.");
        }
    }
    private static string Truncate(this string text, int limit) => text.Length <= limit ? text : text[..limit];
}
