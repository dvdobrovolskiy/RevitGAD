// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json.Nodes;
namespace RevitGAD;
internal static class ToolCatalog
{
    public static bool IsWrite(string name) => name is "create_level" or "create_walls" or "create_floor" or "place_door_or_window" or "move_element" or "set_text_parameter" or "create_text_note" or "remember";
    internal static JsonArray Schemas()
    {
        var tools = new JsonArray();
        void Add(string name, string description, params (string key, string type, string help)[] fields)
        {
            var props = new JsonObject();
            var required = new JsonArray();
            foreach (var (key, type, help) in fields)
            {
                JsonObject field = new() { ["type"] = type, ["description"] = help };
                if (type == "array") field["items"] = new JsonObject { ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = 2, ["maxItems"] = 2 };
                props[key] = field; required.Add(key);
            }
            if (IsWrite(name))
            {
                props["project"] = new JsonObject { ["type"] = "string", ["description"] = "Current revision token from get_context or the previous successful edit." };
                required.Add("project");
            }
            tools.Add(new JsonObject { ["name"] = name, ["description"] = description,
                ["input_schema"] = new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = required, ["additionalProperties"] = false } });
        }
        Add("get_context", "Read active project, view and levels. Coordinates use metres relative to the internal origin.");
        Add("get_selection", "Read up to 100 selected elements.");
        Add("query_elements", "Find elements by category. Pass an empty name filter to include all names. Returns the first 100 matches.",
            ("category","string","walls, floors, doors, windows, rooms, furniture, levels, columns, beams, text"), ("name","string","Case-insensitive substring"));
        Add("list_types", "List element types and family names for the category.", ("category","string","walls, floors, doors, windows, rooms, furniture, levels, columns, beams, text"));
        Add("get_element", "Read an element and up to 80 parameters, including their IDs and display values.", ("id","string","Element ID"));
        Add("create_level", "Create a named level at the given elevation.", ("name","string","Unique level name"), ("elevation","number","Elevation in metres"));
        Add("create_walls", "Create consecutive straight walls as one undoable batch. Repeat the first XY point at the end for a closed perimeter.",
            ("points","array","2 to 65 [x,y] pairs in metres"), ("level","string","Level ID"), ("type","string","Basic wall type ID"), ("height","number","Unconnected wall height in metres"));
        Add("create_floor", "Create a floor with one closed horizontal boundary. The last point automatically joins the first.",
            ("points","array","3 to 64 ordered [x,y] pairs in metres"), ("level","string","Level ID"), ("type","string","Floor type ID"));
        Add("place_door_or_window", "Place a wall-hosted door or window at a point on the host. Z is absolute elevation in metres.",
            ("wall","string","Wall ID"), ("type","string","Door/window symbol ID"), ("level","string","Level ID"), ("x","number","Metres"), ("y","number","Metres"), ("z","number","Metres"));
        Add("move_element", "Translate one existing element.", ("id","string","Element ID"), ("x","number","Delta X in metres"), ("y","number","Delta Y in metres"), ("z","number","Delta Z in metres"));
        Add("set_text_parameter", "Set an editable text parameter by parameter ID from get_element.", ("id","string","Element ID"), ("parameter","string","Parameter ID"), ("value","string","New text"));
        Add("create_text_note", "Place a text note in the active view at the specified internal model coordinates.",
            ("text","string","Note text"), ("x","number","Metres"), ("y","number","Metres"), ("z","number","Metres"));
        Add("remember", "Store an explicit user or project preference in local memory.", ("scope","string","user or project"), ("note","string","Preference to remember"));
        return tools;
    }

}
