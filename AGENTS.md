<!-- AI-PLUGIN-DB:START -->
## Shared AI plugin knowledge (required)

This plugin is registered as `revitgad` in the shared database at `../plugins`.
Before changing it, read [../plugins/AGENTS.md](../plugins/AGENTS.md),
[../plugins/README.md](../plugins/README.md), its [profile](../plugins/profiles/revitgad.md)
and the relevant knowledge topics. From this project root run:

```powershell
python "../plugins/tools/plugin_db.py" status revitgad
```

After a meaningful improvement, **sync reusable knowledge back before finishing**:
follow [../plugins/workflows/improve-and-sync.md](../plugins/workflows/improve-and-sync.md).
Update the lesson, source references, validation result and sibling porting opportunities;
run the database `check`, then `snapshot revitgad --summary "..." --pages ...` only after
reviewing all watched source changes. Never just refresh hashes to hide unreviewed drift.
Mention the knowledge sync in the final response. Preserve unrelated working-tree changes.

For a new plugin, follow [../plugins/workflows/new-plugin.md](../plugins/workflows/new-plugin.md),
register it and install these AI notes. If the database cannot be accessed, leave
`KNOWLEDGE_SYNC_PENDING.md` here with the lesson/source/tests and report the pending sync.
On later work, merge any pending note into the database before removing it.
<!-- AI-PLUGIN-DB:END -->

## Shared runtime

Read [../GAD/AGENTS.md](../GAD/AGENTS.md). Run `python ../GAD/tools/sync.py check` before editing providers, credentials or dispatch. Promote reviewed changes to the canonical runtime and apply them to both .NET plugins. Run the tests listed in [README.md](README.md) before updating the database.
