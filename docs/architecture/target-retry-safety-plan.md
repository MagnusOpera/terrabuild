# Target retry safety

Terrabuild should derive automatic retry eligibility from command exports and allow target configuration to override it. Build diagnostics and Insights should report the effective eligibility.

## In scope

- Let extension authors declare an individual command idempotent through its export attribute. Treat commands without an explicit opt-in as ineligible when deriving the target default.
- Require a named export for command-level opt-in. A command resolved through fallback dispatch is ineligible by default.
- Compute a target's default `retryable` flag by requiring all its commands to be idempotent.
- Support a `retryable` override in both `WORKSPACE` and `PROJECT` target blocks.
- Apply the existing max retries policy to retryable targets. Other targets get one attempt.
- Audit every built-in command and annotate all commands that can safely be replayed after a partial failure. Terraform `plan` is eligible by default and `apply` is ineligible by default.
- Expose the effective `retryable` flag in Terrabuild diagnostics and in the Submitted graph JSON under Insights Build Info.

## How retries work today

Terrabuild resolves an explicit command export first, then falls back to a `Dispatch` export when available. The runner can replay all operations for a failed target. It uses the same retry loop for batches, whose operations are resolved again from merged inputs. [Export resolution](../../src/Terrabuild/Helpers/Extensions.fs#L449) · [Retry loop](../../src/Terrabuild/Core/Runner.fs#L325) · [Batch resolution](../../src/Terrabuild/Core/GraphPipeline/Batch.fs#L415)

The eligibility check reads the selected named export's metadata for each configured command. By default, a target with `terraform plan` and `terraform apply` gets one attempt even if it fails during `plan`. The existing `--retry` option still controls replay of cached failures. [Run options](../../website/site-docs/usage/run.md)

## Target overrides

Use the same override pattern as cache policy. An explicit `PROJECT` value takes precedence over the matching `WORKSPACE` value. Either `true` or `false` replaces the command-derived default, including when a command uses fallback dispatch. With both settings omitted, derive eligibility from all configured commands. An explicit `true` declares the whole target safe to replay after a partial failure. [Target settings merge](../../src/Terrabuild/Core/Configuration.fs#L663) · [Cache override](../../src/Terrabuild/Core/GraphPipeline/Resolve.fs#L127)

| Target commands | `WORKSPACE` | `PROJECT` | Effective `retryable` |
| --- | --- | --- | --- |
| Terraform `plan` | Omitted | Omitted | `true` |
| Terraform `plan` and `apply` | Omitted | Omitted | `false` |
| A known-safe shell command using fallback dispatch | `true` | Omitted | `true` |
| Terraform `plan` | `true` | `false` | `false` |
| A known-safe shell command using fallback dispatch | `false` | `true` | `true` |

For a batch, require every member to be effectively retryable. The batch merges inputs under the same command definitions, so each member's override matters. A member with `retryable = false` gives the entire batch one attempt. Report the batch's eligibility separately in diagnostics. [Batch target definition](../../src/Terrabuild/Core/GraphPipeline/Batch.fs#L415)

## Insights

Add optional `retryable` to nodes in the existing graph upload contract. Build Info already renders that graph as JSON. Include the effective target value for every resolved node, including cache hits and targets that never ran. Omit it for unresolved nodes and builds submitted by older Terrabuild clients. A resolved node can have `retryable: true` even when max retries is zero. Keep the existing Retries and timing panel focused on actual attempts. [Terrabuild graph upload](../../src/Terrabuild/Core/Runner.fs#L375) · [Insights graph contract](../../../insights/packages/contracts/src/index.ts#L105) · [Build Info](../../../insights/apps/web/src/features/builds/components/BuildInfo.tsx#L84)

The Insights API already stores the submitted graph JSON per build and returns it in build details. Preserve the new field through validation, storage, and readback. [Graph storage](../../../insights/apps/api/src/features/builds/services/environment-timeline.ts#L140) · [Build details](../../../insights/apps/api/src/features/builds/routes/builds.ts#L413)

## Implementation and verification

1. Add the `Idempotent` export flag to the scripting protocol, named export metadata, and DocGen. Audit every built-in command for safe replay after partial failure, taking its supported arguments and effects into account. Verify representative safe, unannotated, and fallback cases.
2. Parse and evaluate the optional boolean in both target blocks. Resolve eligibility using the precedence above, carry it through target and batch construction, and gate the existing retry loop. Verify all-annotated and mixed targets, both override directions, zero max retries, and a batch with an ineligible member. Treat retry eligibility as execution policy when computing artifact identity. Check any fingerprint changes caused by script and protocol updates.
3. Report effective eligibility in Terrabuild diagnostics and send it through the graph upload to Insights. Verify that `true` and `false` survive the API round trip, including on resolved nodes with no attempts, and that older or unresolved graph nodes are accepted without the field.
4. Document the export flag, target override, and max retries behavior. Add the Unreleased changelog entry and run `make format-changelog`. Run `make try-docs`, `make test`, `make smoke-tests`, and `make self` in Terrabuild. Investigate any smoke test diffs. Run `pnpm test` and `pnpm check` in Insights.
