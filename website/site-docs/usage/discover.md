---
title: discover
---

Export the whole workspace to a versioned JSON file. No target selection, build, cache lookup or Insights connection is required. Terrabuild evaluates workspace configuration and extensions, so use an isolated environment for unfamiliar repositories.

```bash
terrabuild discover --out ../workspace.json
terrabuild discover -w ./service -c release -e preview --out ../preview.json
```

The output path is relative to the calling directory. Keep it outside project inputs. Use `--variable name=value` for overrides and `--engine` to choose an engine.

## Reading schema version 1

- `configuration` and `environment` identify the evaluated workspace context when set.
- `projects` includes unnamed projects. Join on `id`. Each entry includes an optional name, directory, workspace-relative files, project hash and dependency project IDs.
- `nodes` contains target IDs, project IDs, target names, optional phases, output patterns and a declared hash. All three edge lists refer to node IDs.
- `dependencies` are ordinary target prerequisites. `phaseDependencies` impose ordering. `hashOnly` contributes to the fingerprint without scheduling a producer. A hash input can also have an ordering constraint.

The graph precedes platform resolution, cache decisions and batching. A declared hash cannot establish artifact identity or prove that a target ran. Output patterns describe potential files. This command does not resolve package versions across repositories.
