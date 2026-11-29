---
title: Extensibility

---

Terrabuild extensions are FScript programs that translate target actions into shell operations. They let a workspace add a tool-specific vocabulary without compiling or modifying Terrabuild.

For a guided first example, start with [Customize your tools](../getting-started/customization.md).
It builds on the two-project tutorial and explains a complete extension line by line.
This section is the reference for extending that example.

:::tip Learn more FScript
FScript is a lightweight language with F#/ML-style functions, records, unions, options, collections, and pattern matching.

- [Start the FScript tutorial](https://fscript.magnusopera.io/manual/0.78.1/learn/quickstart)
- [Read the language manual](https://fscript.magnusopera.io/manual/0.78.1/)
- [Try FScript in the browser](https://fscript.magnusopera.io/sandbox)

Terrabuild currently embeds FScript `0.78.1`; the links above open the matching version of the manual.
:::

Use extensions to:
- expose project defaults (`default` handler)
- expose runnable actions (`dispatch` or explicit command handlers)
- execute tools consistently on host or in containers

Terrabuild ships built-in extensions (identifiers like `@dotnet`, `@npm`, `@terraform`) and also supports custom extensions implemented as FScript (`.fss`).

:::info
`@...` identifiers are reserved for built-in extensions.
Use non-`@` identifiers for custom extensions.
:::

## Two layers to learn

The FScript documentation explains the language: values, functions, type annotations, modules, imports, exports, and the standard library.

The Terrabuild documentation explains the host protocol layered on top:

- extension entrypoints use `[<export>] let`
- the first parameter is always named `context`
- remaining parameters bind exact, case-sensitive target argument names
- command handlers return `{ Batchable; Operations }`
- static export metadata declares dispatch, defaults, and cacheability
- Terrabuild grants IO and Threading permissions, denies interactive input and native FFI, and confines filesystem access to the workspace

Start with [FScript Extensions](./script), then use [Protocol Types](./types) and [Host Functions](./functions) as references.

## Authoring path

1. Learn enough [FScript](https://fscript.magnusopera.io/manual/0.78.1/learn/quickstart) to read functions, records, options, and pattern matching.
2. Write a local `.fss` script with one exported command handler.
3. Attach static dispatch and cacheability flags to the export attribute.
4. Register the script in an `extension` block in `WORKSPACE` or `PROJECT`.
5. Invoke its actions from targets and add defaults, metadata discovery, or batching only when needed.

Container execution is configured independently from the script protocol; see [Container](./container).
