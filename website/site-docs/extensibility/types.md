---
title: Protocol types
---

These are the FScript shapes exchanged with Terrabuild. They are ordinary FScript records and discriminated unions; see the [FScript type-system documentation](https://fscript.magnusopera.io/manual/0.78.1/language/type-system) for the language rules.

All types below are registered by Terrabuild under `Protocol.*` names. The declarations describe their visible shapes; use the supplied types directly without redeclaring them.

## ExtensionContext

Terrabuild supplies this context to the handler marked `Default` while discovering project metadata:

```fsharp
type ExtensionContext =
  { Debug: bool
    Directory: string
    CI: bool }
```

## ActionContext

Terrabuild supplies this context to command handlers:

```fsharp
type BatchContext =
  { Hash: string
    TempDir: string
    ProjectPaths: string list
    BatchCommands: string list }

type ActionContext =
  { Debug: bool
    CI: bool
    Command: string
    Hash: string
    Directory: string
    Batch: BatchContext option }
```

- `Command` is the requested target action.
- `Hash` identifies the current execution context.
- `Directory` is the project directory.
- `Batch` is `Some` during batch resolution and `None` for an individual action.

Contexts are structurally matched, so handlers should request only the fields they use:

```fsharp
[<export>]
let dispatch (context: {| Command: string |}) (args: string option) =
  // ...
```

## ProjectInfo

The handler marked `Default` returns project metadata:

```fsharp
type DependencyResolution =
  | Path
  | Scope

type ProjectInfo =
  { Id: string option
    DependencyResolution: DependencyResolution option
    Outputs: string list
    Dependencies: string list }
```

- `Id` supplies a canonical identity inside the extension scope. When absent, Terrabuild uses the workspace-relative project path.
- `DependencyResolution = Some Path` interprets dependencies as paths relative to the current project directory.
- `DependencyResolution = Some Scope` interprets dependencies as identifiers in the current extension scope.
- `DependencyResolution = None` defaults to `Path`.
- `Outputs` contributes default artifact patterns.
- `Dependencies` contributes discovered project dependencies.

Outputs and dependencies are sets semantically; avoid returning duplicates.

## ShellOperation

Each operation describes one process Terrabuild should execute:

```fsharp
type ShellOperation =
  { Command: string
    Arguments: string
    ErrorLevel: int }
```

`ErrorLevel` is the highest accepted exit code. Operations execute in list order.

## CommandResult

Every command handler returns:

```fsharp
type PlatformSensitivity = Sensitive | Portable

type CommandResult =
  { Batchable: bool
    Operations: ShellOperation list
    PreserveProvenance: ProvenanceEffect
    PlatformSensitivity: PlatformSensitivity option }
```

- `Batchable = true` means the returned operation is valid for the supplied batch context.
- `Batchable = false` requires individual execution.
- `Operations` may contain one or more ordered shell operations.

The result also declares platform sensitivity for the returned operations:

- `Some Portable` allows reuse across execution platforms when the other cache inputs match.
- `Some Sensitive` includes the effective execution OS and architecture in the cache key.
- `None` represents unknown sensitivity and uses the conservative platform-sensitive behavior. Older handlers with inferred return types can omit the field. Handlers typed as `Protocol.CommandResult` can use `None` to select the default.

Use `None` for a dispatch handler that forwards arbitrary commands. Declare `Some Portable` when the command’s outputs and cached result are valid across execution platforms.

For host commands, Terrabuild uses the host platform. For container commands, it uses the configured container platform, or infers the default from the Docker or Podman engine and pins execution to that platform. Docker’s `DOCKER_DEFAULT_PLATFORM` override takes precedence over engine detection. If the platform is unknown, Terrabuild executes affected targets without reusing or publishing cache entries.

The effective platform contributes to the target hash for sensitive commands and
commands whose sensitivity is unknown. Equal effective container platforms can
reuse artifacts across different hosts when the remaining inputs match; changing
the effective OS or architecture changes the hash. Platform-hash changes on an
upgrade may require one cache-warming build. An unchanged successful rerun,
including `--retry`, can then reuse the result. See
[execution platform and cache hashes](../getting-started/caching#execution-platform)
for examples, platform selection, and unknown-platform behavior.

## Export flags

Attach these host-provided flags directly to an exported function:

```fsharp
[<export([Dispatch; Cache Never])>]
let dispatch (context: Protocol.ActionContext) =
    ...

```

- `Dispatch` selects the fallback command handler.
- `Default` selects the project-metadata handler.
- `Idempotent` opts a command into replay after a partial failure. On a `Dispatch` export it applies to every command the handler serves.
- `Cache Never`, `Cache Local`, `Cache External`, and `Cache Remote` specify command cacheability.

Only one function may be marked `Dispatch`, and only one may be marked `Default`. Each function can declare at most one cache policy. Metadata must contain static `Protocol.ExportFlag` values; no expected-type registration or trailing descriptor map is required.

`ProvenanceEffect = Preserved | Broken | Unaffected` is a required command result field. Set `Broken` for operations that modify managed dependencies, `Preserved` when they retain them, or `Unaffected` when they do not affect provenance.
