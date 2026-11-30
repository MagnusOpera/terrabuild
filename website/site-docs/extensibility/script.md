---
title: FScript extensions
---

Terrabuild custom extensions are FScript (`.fss`) programs. FScript provides the language; Terrabuild provides a small host protocol that binds target arguments to exported functions and turns their results into executable operations.

:::info FScript language documentation
If records, options, pipelines, pattern matching, or `[<export>] let` are unfamiliar, begin with the [FScript tutorial](https://fscript.magnusopera.io/manual/learn/quickstart). The [FScript manual](https://fscript.magnusopera.io/manual/) documents the language embedded by Terrabuild.
:::

Legacy compiled F# scripts such as `.fsx` are not supported.

Terrabuild registers `Protocol.*` record/union types and their constructors for every extension. Use them directly without importing a protocol script.

## Your first extension

Create a script inside the workspace:

```fsharp title="tools/extensions/npm-ci.fss"
[<export([Cache Local])>]
let install (context: {| Directory: string |}) (args: string option) : Protocol.CommandResult =
  let arguments = args |> Option.defaultValue ""
  let command =
    match arguments with
    | "" -> "ci"
    | value -> $"ci {value}"

  { PlatformSensitivity = None
    PreserveProvenance = Broken
    Batchable = false
    Operations =
      [ { Command = "npm"
          Arguments = command
          ErrorLevel = 0 } ] }


```

Register it in the workspace:

```terrabuild title="WORKSPACE"
extension npm_ci {
  script = "tools/extensions/npm-ci.fss"
}
```

Then call the exported function as an action:

```terrabuild title="PROJECT"
target install {
  npm_ci install { args = "--ignore-scripts" }
}
```

The action name `install` resolves to the exported FScript function named `install`. Terrabuild supplies `context`; the target supplies `args`.

## Handler binding

Every extension entrypoint follows the same rules:

1. Declare it with `[<export>] let`.
2. Name its first parameter `context`.
3. Name remaining parameters exactly like target arguments; matching is case-sensitive.
4. Use `option<_>` for arguments that callers may omit.
5. Return a [`CommandResult`](./types#commandresult) from command handlers.

Context records are structurally typed. Request only the fields the handler uses:

```fsharp
[<export>]
let dispatch (context: {| Command: string |}) (args: string option) =
  // ...
```

An omitted optional parameter becomes `None`. An omitted required parameter is a configuration error. Extra target arguments that are not present in the function signature are ignored.

## Exact actions and dispatch

Terrabuild first looks for an exported function whose name matches the requested action. If none exists, it uses the single function marked `Dispatch`.

```fsharp
[<export([Dispatch; Cache Never])>]
let dispatch (context: {| Command: string |}) (args: string option) : Protocol.CommandResult =
  let arguments = args |> Option.defaultValue ""
  { PlatformSensitivity = None
    PreserveProvenance = Broken
    Batchable = false
    Operations =
      [ { Command = "your-tool"
          Arguments = $"{context.Command} {arguments}"
          ErrorLevel = 0 } ] }


```

With this fallback, `my_extension lint { }` invokes `dispatch` with `context.Command = "lint"`. A script may define at most one dispatch handler.

## Export metadata

Use `[<export([Cache Remote; Idempotent])>]` to opt a command into automatic retries after a partial failure. Terrabuild reads the flag from the export it resolves. Add it to a `Dispatch` export only when every command handled by that fallback can be replayed.

Attach execution flags directly to the function's export attribute. Flags are `Protocol.ExportFlag` union cases, not strings.

```fsharp
[<export([Dispatch; Cache Never])>]
let dispatch (context: Protocol.ActionContext) (args: string option) =
    // Return the command result.
    ...
```

Only static data is permitted inside the attribute. Variables, function calls, operators, and control flow are rejected. Terrabuild reads metadata from FScript's export API and validates it when loading the extension. The script's final expression has no protocol meaning. Bare `[<export>]` supplies an empty flag list; declare a cache policy when the command needs one. Duplicate flags and multiple cache policies on one function are rejected.

`Dispatch` and `Default` select special handlers. Commands can declare one cacheability behavior:

| Flag | Artifact behavior |
|------|-------------------|
| `Cache Never` | Do not cache outputs. |
| `Cache Local` | Store outputs in the local workspace cache. |
| `Cache Remote` | Use managed caching, including Insights when connected. |
| `Cache External` | The command manages artifacts externally; Terrabuild stores its summary. |

When a target runs several commands, the cacheability of the **last command** is
the target's default artifact mode. This is intentional: the final command is
treated as the owner of the target's resulting artifacts. Reordering commands can
therefore change whether Terrabuild stores files locally, manages them remotely,
keeps only an external execution summary, or does not cache them. Set the target's
`artifacts` attribute when ownership should not be inferred from command order.

Batching is a command result field. Each invocation reports whether it supports batching through `CommandResult.Batchable`.

## Optional project defaults

A handler marked `Default` can discover project identity, outputs, and dependencies while Terrabuild constructs the project graph:

```fsharp
[<export([Default])>]
let defaults (context: {| Directory: string |}) : Protocol.ProjectInfo =
  { Id = None
    DependencyResolution = Some Path
    Outputs = ["dist/**"]
    Dependencies = [] }


```

A script may define at most one default handler. See [`ProjectInfo`](./types#projectinfo) for identity and dependency-resolution semantics.

## Batching

Set `Batchable = true` only when the handler can produce one correct operation for the supplied batch. In that case, request `Batch` from the action context and use its project paths, commands, hash, or temporary directory.

Returning `Batchable = false` keeps the action as an individual operation. Terrabuild still applies its normal graph and phase rules.

## Local and remote scripts

A local script path is resolved from the directory containing the `WORKSPACE` or `PROJECT` file that declares it and must remain inside the workspace:

```terrabuild
extension my_extension {
  script = "tools/extensions/my-extension.fss"
}
```

Remote scripts must use HTTPS:

```terrabuild
extension my_extension {
  script = "https://example.org/terrabuild/my-extension.fss"
}
```

Imports in local scripts are resolved to workspace files. Imports in remote scripts are resolved relative to the script URL. Terrabuild confines filesystem host functions to the workspace and applies `workspace.deny`, but returned shell operations execute with the run's authority. Review remote extension code as carefully as other automation code.

## Where to continue

- [Protocol Types](./types) lists every context and result shape.
- [Host Functions](./functions) lists the functions Terrabuild exposes to scripts.
- [Container](./container) explains how an extension runs its returned operations in Docker or Podman.
- The normative protocol is maintained in [`docs/architecture/fscript-extension-protocol.md`](https://github.com/MagnusOpera/terrabuild/blob/main/docs/architecture/fscript-extension-protocol.md).

## Editor configuration

For the built-in extensions, build with `dotnet build terrabuild.slnx -c Release`, then open a script under `src/Terrabuild.Extensions/Scripts`. Its `fscript.toml` selects the shared protocol provider for FScript diagnostics, completion, and hover. Use FScript CLI and VS Code extension 0.95.2 or later with FScript.Extensibility 3.0.0. The extension must bundle versioned server assemblies so providers built against the published packages can load.

For custom scripts, put a manifest beside them and point `extern-assemblies` at the built `Terrabuild.Scripting.dll`:

```toml
[runtime]
permissions = ["IO", "Threading", "Native"]
default-externs = true
extern-assemblies = ["path/to/Terrabuild.Scripting.dll"]
```

Paths resolve relative to the manifest. Select it with **FScript: Select Configuration** when the workspace contains several manifests. Trust the workspace to enable provider loading. `Native` is required to load the trusted protocol provider in authoring tools. Terrabuild itself grants extensions only `IO | Threading`, independently of this manifest. The runtime supplies standard functions under the declared permissions; the provider adds Terrabuild protocol types without running your extension handlers.
