---
title: Extensions

---

Terrabuild ships built-in extensions for common toolchains such as .NET, npm, pnpm, Docker, Terraform, and more.

Built-in extension identifiers start with `@`.

```terrabuild
project {
  @npm { }
}

target build {
  @npm build { }
  @docker build { }
}
```

Use extension configuration in:

- `WORKSPACE` for shared defaults
- `PROJECT` for project-specific overrides

Each command page documents its arguments and shows whether the extension declares the command idempotent. Terrabuild uses that declaration to derive [automatic retry eligibility](../usage/run.md#automatic-retries) for targets.
For custom extensions, see [Extensibility](/docs/extensibility).
