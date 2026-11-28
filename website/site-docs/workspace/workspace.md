---
title: Workspace block

slug: /workspace/workspace
---

The `WORKSPACE` file configures the repository at the root level.
Use it for settings that should apply across many projects.

## What goes in `WORKSPACE`

Typical responsibilities:

- workspace-wide defaults (`configuration`, `environment`, `engine`)
- project discovery/exclusion (`ignores`)
- script filesystem sandbox restrictions (`deny`)
- global targets (`build`, `test`, `dist`) and dependency policies
- optional [phase declarations](./phase) that order groups of targets
- shared extension defaults (for example `@dotnet`, `@pnpm`)
- optional shared-cache identity (`id`)

In short: if a setting should be shared, put it in `WORKSPACE`.

## Minimal example

```terrabuild
workspace {
  engine = ~docker
  configuration = "local"
  environment = "dev"
}

target build {
  depends_on = [ target.^build ]
}

target test {
  depends_on = [ target.build ]
}
```

## Example usage

```terrabuild
workspace {
    id = "af628998-bd53-4063-b054-f0b87965edd4"
    ignores = [ "src/project-1" ]
    deny = [ ".git", "**/node_modules", "**/bin", "**/obj" ]
    version = "0.174.0"
    engine = ~docker
    configuration = "local"
    environment = "dev"
}
```

## Argument reference

The following arguments are supported:

* `id` - (Optional) Workspace Id.
* `ignores` - (Optional) List of projects to ignore (globbings). Globbings are relative to workspace folder. 

  Default value includes common build and dependency directories:
  ```
  [
      ".git"
      "node_modules"
      ".pnpm-store"
      ".terrabuild"
      "bin"
      "obj"
      "dist"
  ]
  ```
  
  These defaults ensure that repository metadata, common build artifacts, and dependency directories are automatically excluded from project discovery.
* `deny` - (Optional) List of glob paths denied to FScript filesystem external functions.

  Example:
  ```
  [
      ".git"
      "**/node_modules"
      "**/bin"
      "**/obj"
  ]
  ```

  Default value:
  ```
  [
      ".git"
  ]
  ```

  Paths are evaluated from workspace root and used by extension script sandboxing.
* `version` - (Optional) Minimal Terrabuild version required by this workspace. Default is `nothing`.
* `engine` - (Optional) Execution engine to use. Allowed values are `~docker`, `~podman`, and `~host`. Default is `~docker`.
* `configuration` - (Optional) Default configuration value exposed to the workspace. Default is `nothing`.
* `environment` - (Optional) Default environment value exposed to the workspace. Default is `nothing`.

## Shared cache

For a managed shared cache, set `workspace.id` to the Insights workspace ID and
link the repository in Insights. Humans use `terrabuild insights login`.

For CI, an Owner or Admin creates and approves a token in workspace **Security**.
Store it as the single `TERRABUILD_TOKEN` secret and pass it through stdin:

```bash
printf '%s\n' "$TERRABUILD_TOKEN" | terrabuild login --workspace "<workspace-id>"
```

No master key is required. See [Connect Insights](../getting-started/insights.md)
for provisioning, permissions, and CI teardown.

Use `--local-only` when you want to ignore the shared cache for a run.
