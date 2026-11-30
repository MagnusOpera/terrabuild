---
title: Login
---

## Sign in with an Insights account

Run `terrabuild insights login` and approve the code in your browser. Insights
walks new accounts through artifact identity setup. Save your personal Recovery
Kit in a password manager, download it, or print it, then confirm that it is saved.
Your recovery key is generated in your browser and is never sent to Insights.

A remembered browser unlocks your identity automatically after normal sign-in.
On a new browser, enter the recovery key once to connect it. Approving the CLI
request transfers your account bundle encrypted to that request's temporary key. Terrabuild stores the identity in macOS Keychain, Windows Credential Manager,
or Linux Secret Service. On Linux, install `secret-tool` and unlock your desktop
keyring. Repeat the same sign-in flow on another machine to use the same identity.

Use **Account recovery** in Insights to create a new Recovery Kit while your
identity is unlocked. If every copy and your kit are lost, replace the identity
there. A workspace Owner or Admin who can still decrypt its root can grant your
replacement access to existing artifacts without rotating the workspace.

Use `terrabuild insights logout` to revoke your current CLI session.

## Sign in to a CI job

A workspace Owner or Admin creates a token on the Insights Security page before the job
can use it. Follow the [Insights setup guide](../getting-started/insights.md) to
issue the token and grant it access. Use Terrabuild 0.209.1 or later and configure
the resulting token as the job's
`TERRABUILD_TOKEN` secret. This is the only required Insights secret; no master
key, separate signing key, or personal recovery key belongs in CI.

Run this from the workspace root or a subdirectory to use `workspace.id` from
the nearest `WORKSPACE` file.

```bash
printf '%s\n' "$TERRABUILD_TOKEN" | terrabuild login
```

Pass `--workspace <id>` to override the configured ID or to log in from outside
a workspace. Use the explicit form on older Terrabuild versions that require it.

```bash
printf '%s\n' "$TERRABUILD_TOKEN" | terrabuild login --workspace "$WORKSPACE_ID"
```

If you omit `--workspace`, login fails before reading the token when `WORKSPACE`
is missing or `workspace.id` is unset or blank. The workspace ID must match the
token and the workspace the job builds.

The CLI reads the token from stdin, not automatically from the environment.
`--token` and `--masterkey` are not supported. Login is required in each CI job.

On GitHub Actions, Terrabuild detects `GITHUB_ACTIONS=true` and uses a private
credential directory under `RUNNER_TEMP` across job steps. On other providers,
set `TERRABUILD_CI_CREDENTIAL_DIR` to an absolute, private directory unique to the
job before login and keep that setting for subsequent commands. Run
`terrabuild logout --space "$WORKSPACE_ID"` during teardown, even after failure,
and remove the private job directory.

The default API is `https://api.magnusopera.io/terrabuild`. For another Insights
origin, set `TERRABUILD_API_URL` before login and keep the same value for every
command in the job. Tokens are bound to their Insights origin and workspace.

Logout removes the job's saved credential; it does not revoke the token. Revoke
it on the workspace Security page to block future CI use.
