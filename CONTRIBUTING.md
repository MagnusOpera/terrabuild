# Contributing to Terrabuild

Thanks for contributing to Terrabuild and helping make it better. We appreciate the help!

## Communications

You are welcome to join the [Terrabuild Community Slack](https://terrabuild.io/community/) for questions and feature requests.
We discuss features and file bugs on GitHub via [Issues](https://github.com/magnusopera/terrabuild/issues).

### Issues

Please keep in mind Terrabuild is a young product. We are doing our best to move forward while keeping product simple.

### Feature Work

For larger features, we'd appreciate it if you open a [new issue](https://github.com/magnusopera/terrabuild/issues/new) before investing a lot of time so we can discuss the feature together.
Please also be sure to browse [current issues](https://github.com/magnusopera/terrabuild/issues) to make sure your issue is unique, to lighten the triage burden on our maintainers.
Finally, please limit your pull requests to contain only one feature at a time. Separating feature work into individual pull requests helps speed up code review and reduces the barrier to merge.

## Developing

### Setting up your Terrabuild development environment

You'll want to install the following on your machine:

- [.net SDK](https://dotnet.microsoft.com/download)
- [GNU Make](https://www.gnu.org/software/make/)
- [Node.js](https://nodejs.org/) and [pnpm](https://pnpm.io/)
- [Docker](https://www.docker.com/products/docker-desktop/) or [OrbStack](https://orbstack.dev/)

### Build and validation

We use `make` as shortcuts to run commands.

We develop mainly on macOS and Ubuntu, with limited support for doing development on Windows. Feel free to pitch in if you can help improve that.

`Makefile` contains several targets. The most useful day-to-day targets are:
1. `build`: build Terrabuild. This is the default target.
2. `smoke-test-parser-cache`: verify parser regeneration and cache reuse after a clean build.
3. `test`: build and run tests.
4. `publish`: build and publish.
5. `self`: publish and run Terrabuild against itself (`build test dist`).
6. `smoke-tests`: run integration scenarios under `tests/` and compare debug output snapshots.
7. `try-docs`: run DocGen in dry-run mode and validate extension docs metadata parsing.
8. `terrabuild`: run `build test dist` using the globally installed Terrabuild.

Edit `src/Terrabuild.Lang/Lexer.fsl` and `Parser.fsy` to change the grammar. FsLexYacc generates the F# sources under the configuration-specific `obj/` directory during the build.

You probably also want to install current Terrabuild distribution: `dotnet tool install --global terrabuild`

Use `dotnet tool install --global --prerelease terrabuild` if you want pre-release version instead.

### Recommended validation order

For extension/script protocol changes:
1. `make try-docs`
2. `make test`
3. `make smoke-tests`
4. `make self`

For broad/core runtime changes:
1. `make test`
2. `make self`
3. `make smoke-tests`
4. `make try-docs`

If `make smoke-tests` produces diffs in `tests/*/results`, investigate and explain the root cause before merging.

## Submitting a Pull Request

For contributors we use the standard GitHub workflow: fork, create a branch and when ready, open a pull request from your fork.

### Changelog messages

Changelog notes are written in the active imperative form. They should not end with a period. The simple rule is to pretend the message starts with "This change will ..."

Good examples for changelog entries are:
- add dry-run support at task level
- invalidate local cache on cache inconsistency

Here's some examples of what we're trying to avoid:
- Fixes a bug
- Adds a feature
- Feature now does something

### Magnus Opera employees

Magnus Opera employees have write access to Magnus Opera repositories and must push directly to branches rather than forking the repository. Tests can run directly without approval for PRs based on branches rather than forks.

## Release process

All workflows run on VirtualRunner. Use `virtualrunner-linux` for Linux jobs.
The ARM64 smoke test and signing run separately on `virtualrunner-macos`.
The dispatcher checks the reviewed `.github` tree for every workflow.
When changing workflows, actions, or release scripts, review and update the
pin in VirtualRunner before pushing. Version tags must point to the tip of
the corresponding release line. Publishing and website deployment require
the configured release owner.

Terrabuild uses a draft-based release flow:

1. Run `make release-prepare version=vX.Y.Z` (stable) or `make release-prepare version=vX.Y.Z-next` (preview). This updates and commits `CHANGELOG.md` and generates the current documentation's ignored `What's New` page from the release notes. Stable releases also commit the new tag in `website/stable.json`. Preview releases leave Stable unchanged.
2. Use the atomic push printed by the script (include the exact preview suffix when applicable). For a stable release use `git push --atomic origin main HEAD:refs/heads/release/vX.Y refs/tags/vX.Y.Z`.
3. Wait for CI to create a draft GitHub release and upload artifacts.
4. Publish that existing draft release.

`make release-prepare` requires `vX.Y.Z` and `vX.Y.Z-next` tags; package versions and changelog headings remain `X.Y.Z` and `X.Y.Z-next`. Use `dryrun=true` to validate release preparation without writing changes. Existing unprefixed tags remain valid comparison baselines; release preparation rejects duplicate versions under either spelling.

Run `make test-release-notes test-release-tags` after installing website dependencies (`cd website && pnpm install --frozen-lockfile`) to validate release preparation and package, artifact, and Homebrew version handling. Website publishing runs these checks before deployment.

## Website publishing

Every push to `main` automatically builds, validates, and deploys the website to Cloudflare. Next reflects that exact pushed commit; Stable remains pinned by `website/stable.json`. Manual runs publish `main`, and optional `website-X.Y.Z` tags publish a specific commit. Application release tags do not trigger website deployment.

## Getting Help

We're sure there are rough edges and we appreciate you helping out. If you want to talk with other folks in the Terrabuild community (including members of the Magnus Opera team) come hang out in the `#contribute` channel on the [Terrabuild Community Slack](https://terrabuild.io/community/).
