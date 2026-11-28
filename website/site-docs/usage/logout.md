---
title: Logout
---

`terrabuild logout` removes saved workspace token credentials from this workstation or CI job.

```text
USAGE: terrabuild logout [--help] --space <space>
```

## Example

```bash
terrabuild logout --space "<workspace-id>"
```

This removes the saved CI token locally. It does not revoke the token in
Insights or delete workspace roots. Revoke the token from workspace **Security**
to prevent future authentication.

Use `terrabuild insights logout` to revoke an Insights user session.
See [Login](./login) for account sign-in and CI credential storage.
