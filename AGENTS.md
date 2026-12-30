# Terrabuild Validation Guide

This repository uses three primary validation commands.

## 1. Full validation: `make self`

Run from repository root:

```bash
make self
```

What it does:
- Cleans build outputs.
- Builds the UI.
- Builds/packs Terrabuild.
- Runs Terrabuild against itself.
- Executes project-level validation chain.

Use when:
- You changed core logic, build orchestration, scripting/runtime integration, or release-critical behavior.

Success criteria:
- Command exits with code `0`.

## 2. Integration validation: `make smoke-tests`

Run from repository root:

```bash
make smoke-tests
```

What it does:
- Runs integration scenarios under `tests/`.
- Validates end-to-end behavior of targets/extensions in representative projects.

Use when:
- You changed extension scripts, scripting protocol, graph behavior, or command dispatch.

Success criteria:
- All smoke test suites complete successfully.
- Command exits with code `0`.

## 3. Documentation generation check: `make try-docs`

Run from repository root:

```bash
make try-docs
```

What it does:
- Executes DocGen in dry-run style for Terrabuild extension documentation generation.
- Validates script metadata/doc parsing.

Use when:
- You changed extension script signatures, export syntax, doc comments, DocGen logic, or extension protocol docs.

Success criteria:
- Doc generation completes without exceptions.
- Command exits with code `0`.

## 4. Unit tests: `make test`

Run from repository root:

```bash
make test
```

What it does:
- Runs Terrabuild unit/integration test projects in the .NET solution.
- Validates language, configuration, expressions, scripting, and core behavior at test-project level.

Use when:
- You changed F# source code in `src/` (runtime, parser, config, graph, scripting, helpers).

Success criteria:
- All test projects pass.
- Command exits with code `0`.

## Recommended validation order

For extension and scripting changes:
1. `make try-docs`
2. `make test`
3. `make smoke-tests`
4. `make self`

For broad/core changes:
1. `make test`
2. `make self`
3. `make smoke-tests`
4. `make try-docs`

## Notes

- Run commands from the repository root (the directory containing `Makefile`).
- Some flows rely on Docker and local tooling (`dotnet`, `pnpm`, `node`), so transient environment issues can occur.
- If `make self` fails due environment/toolchain issues, still run `make smoke-tests` and `make try-docs` to isolate regressions from infrastructure noise.
- If `make smoke-tests` produces diffs, they **MUST** be investigated before accepting changes.
  The diff analysis should explain the root cause clearly (for example: file/content change, configuration change, or variable/input change).

## Release Notes (Unreleased)

- `CHANGELOG.md` must keep a top `## [Unreleased]` section.
- Each new feature/fix entry must be a short, single-line bullet.
- Write entries in user-facing terms (what changed), not implementation detail.
- Keep one-line bullet entries adjacent with no blank lines between them; use exactly one blank line around headings and compare links.
- After editing `CHANGELOG.md`, run `make format-changelog`; `make check-changelog-format` checks spacing without changing files.
- At release time, `make release-prepare` moves unreleased entries to the versioned section and resets `Unreleased`.
- Each released version section must end with its `**Full Changelog**` compare link.

## Commit Gate (Hard Requirement)

- Every commit that targets `main` must update `CHANGELOG.md`.
- Regular commits must add at least one short, single-line bullet under `## [Unreleased]`.
- Scope is strict: documentation, process, policy, chore, and dependency-only commits are included.
- Exception: release commits (`chore(release): X.Y.Z` or `chore(release): X.Y.Z-next`) may leave `## [Unreleased]` empty because release preparation consumes that section.

## Commit Title Convention

- Features must use `feat: xxxxx`.
- Fixes must use `fix: xxxxx`.
- Chores must use `chore: xxxxx`.

## Release Process (Tags and GitHub Draft)

Terrabuild uses a draft-based release flow:

1. Run `make release-prepare version=vX.Y.Z` (stable) or `make release-prepare version=vX.Y.Z-next` (preview).
   - Optional preview mode: `make release-prepare version=vX.Y.Z[-next] dryrun=true`
2. The command updates and commits `CHANGELOG.md`, generates the ignored current `What's New` documentation page, and creates a local annotated tag. Stable releases also commit the new tag in `website/stable.json`. Preview releases leave Stable unchanged.
3. Use the atomic push printed by the command to advance main, the release line and the exact tag together (include -next for previews):
   - `git push --atomic origin main HEAD:refs/heads/release/vX.Y refs/tags/vX.Y.Z`
4. Wait for CI (`on-push-tag.yml`) to create the GitHub release as draft and upload artifacts.
5. Publish that existing draft release (do not create/publish manually before CI draft creation).

Rules:

- Tag workflow sources draft release notes from `CHANGELOG.md` section `## [X.Y.Z]` (the tag’s leading `v` is removed).
- Tag workflow fails if version section is missing/empty, has no bullet, or has no compare link.
- `on-release-published.yml` publishes NuGet/Homebrew. Before draft creation, VirtualRunner verifies and signs the macOS binary in separate disposable VMs. Changes to the .github tree require review and a new VirtualRunner policy pin.
- `make release-prepare` requires `vX.Y.Z` and `vX.Y.Z-next` tags; package versions and changelog headings remain `X.Y.Z` and `X.Y.Z-next`.
- `make release-prepare` updates release metadata and generates `What's New` by aggregating same-family, same-channel release sections through the target version, with one subtitle per revision; it does not snapshot, build, or publish the website.
- Release preparation rejects existing versions under either tag spelling and resolves comparison baselines from both historical unprefixed tags and new `v` tags. Website publication tags remain `website-X.Y.Z`.
- Compare link policy:
  - stable release compares against previous stable tag.
  - preview release compares against previous `-next` tag.

## Website Publishing

Terrabuild publishes its website independently from application releases:

1. Push website, documentation, or application changes to `main`.
2. The `Publish Website` workflow automatically checks out that exact pushed commit, generates extension documentation, builds and validates the website, and deploys it to Cloudflare.
3. Manual runs publish `main`; annotated `website-X.Y.Z` tags remain supported for publishing a specific commit.

Rules:

- Every push to `main` automatically deploys the website. Optional `website-*.*.*` tags can also deploy a specific commit independently of Terrabuild application versions.
- The workflow may be run manually to publish `main` without creating a documentation version.
- Website tags do not trigger application releases.
- The website publishes only Stable and Next. `website/stable.json` pins Stable to an application tag. Stable release preparation updates this file automatically.
- Website builds regenerate the rolling `Next` page from current `Unreleased` entries followed by release sections above the Stable baseline, retaining a subtitle for each section and comparing Stable with the exact commit being built.
- Production website generation happens in the workflow runner and must not commit generated changes back to `main`.
- Local `make website` previews the current checkout and generates ignored `What's New` and extension docs. `make website-build` also generates the Stable-only version registry and snapshot. These generated outputs must not be added to Git. Historical snapshots are not retained.
- Release tags and maintenance branches do not build or publish the website.
