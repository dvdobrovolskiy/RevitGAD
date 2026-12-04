# RevitGAD — Use your AI agent to model in Autodesk Revit 2026

Open your project folder in Codex, Claude Code, or another local agent. RevitGAD lets it inspect the active Revit project, find the levels and wall types already in the model, and make changes you can review in Revit.

> Use RevitGAD. Check which Revit project is open and tell me which level you’ll use. Then lay out four walls for a 4 m by 3 m room on that level, 2.8 m high.

For the first session, open a writable project in Revit 2026, enable **Local MCP** in RevitGAD Settings, and register the server with your agent using the **MCP** button. Revit asks you to approve edits by default. [Connect your agent](#local-mcp)

Open **Add-Ins → RevitGAD Chat**, choose Anthropic or an OpenAI-compatible provider in **Settings**, then ask about the active project. Custom endpoints support local models. Provider credentials are encrypted for the Windows user. Ctrl+Enter sends the prompt. Stop cancels pending requests.

**Other plugins in the GAD family**

[AutoGAD for AutoCAD](https://github.com/dvdobrovolskiy/AutoGAD) · [FreeGAD for FreeCAD](https://github.com/dvdobrovolskiy/FreeGAD) · [ArchiGAD for Archicad](https://github.com/dvdobrovolskiy/ArchiGAD) · [KiGAD for KiCad](https://github.com/dvdobrovolskiy/KiGAD)

## Install

Download and run the [Windows installer](https://github.com/dvdobrovolskiy/RevitGAD/releases/latest/download/RevitGADSetup.exe), then restart Revit 2026. If you built the ZIP locally, extract it and run `pwsh -File install.ps1`. Reinstalling registers the new assembly and preserves settings, history and notes. To remove the add-in, close Revit and remove `RevitGAD.addin` and the `RevitGAD` assembly folder from `%APPDATA%\Autodesk\Revit\Addins\2026`. The user profile lives separately at `%APPDATA%\RevitGAD`.

## Working with a project

Ask “List the levels and basic wall types”, “What’s selected?” or “Show the parameters of this door”. To make a change, try “Create a 4 m by 3 m perimeter of basic walls, 2.8 m high, on Level 1”. The agent resolves level and type IDs against the project. Each write shows the target project and arguments. Approval is required by default. Each committed edit is a native Revit undo item. Wall segments in one call share a single transaction.

The tools read the active view, selection, categories, types, elements and parameters. They can create levels, walls, polygonal floors and text notes, place loaded wall-hosted doors and windows, move an element, set a writable text parameter and save explicit preferences. Coordinates are in metres from the internal origin. Geometry writes require a writable project. Views and family placement are subject to Revit's native constraints. A project change invalidates pending writes. After a stop or error, inspect any earlier committed edits.

Attach PNG, JPEG, Excel, Word or text files to a question. History and project notes are scoped to the saved document's identity and path. An unsaved document has its own session scope. User preferences can be shared across projects. The cost footer uses provider-reported cost or a model price when available.

### Local MCP

The MCP button shows the client registration command. By default the service uses loopback port 7716, a per-install bearer token and the same project token, approval and transaction checks as chat. A client starts with `get_context` and uses the returned revision token for writes. One chat turn or MCP call owns the model at a time.

## Family reporting

Anonymous telemetry is on by default. Clear **Collect anonymous usage data** in Settings to opt out. Reports contain a random installation ID, version, model, token counts, timings, tool outcomes and error classes. Project names, element values, prompts, attachments and keys stay outside the reports. Offline events are retried. The [RevitGAD dashboard card](https://autocad.dobrovolskiy.com/?plugin=revitgad) feeds the same family statistics as AutoGAD.

## Build and test

Run `pwsh -File build.ps1` with a .NET 8-compatible SDK and Revit 2026 installed. For a nonstandard installation, supply `-RevitDir`. With Inno Setup 6 installed, the build also produces a per-user Windows installer. The ZIP includes the runtime DLL, manifest, per-user installer and license. Revit provides its own API assemblies.

Run `python tests/run-tests.py` for the controller, provider, MCP and telemetry checks. Run `pwsh -File tests/run-host-smoke.ps1` for native checks in a disposable Revit session. The tests use local fixtures and temporary settings.

Consult the [GAD shared runtime](../GAD/README.md) and [engineering database](../plugins/profiles/revitgad.md) when changing a reusable controller.

