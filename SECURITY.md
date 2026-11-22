# Security Policy

## Supported versions

| Version | Supported |
|---|---|
| 0.4.x | Yes |
| Older than 0.4 | No |

Only the latest release receives security fixes. Older releases are not patched; update to the latest release first and check whether the problem remains. Release packages exist for `linux-x64`, `linux-arm64`, `win-x64`, `win-arm64`, `osx-arm64` and `osx-x64`; each package contains `THIRD-PARTY-NOTICES.txt` listing the bundled components, and `SHA256SUMS.txt` on the release page lets you check a download.

## Reporting a vulnerability

Please do not open a public issue for a security problem.

Report it privately through GitHub: open the repository's **Security** tab and choose **Report a vulnerability**. Include:

- the `hwp-ai` release you use (for example `v0.4.0`, or the commit if you built from source) and your operating system,
- the command line or MCP tool call that triggers the problem,
- a minimal document that reproduces it, if one is needed. Remove any personal data from the document first.

If the **Report a vulnerability** button is not available, open a normal issue that says only that you have a security report, with no technical details, and a private channel will be arranged there.

You should receive a first answer within 14 days. When a fix is released, the release notes will credit the reporter unless you ask not to be named.

## Scope

In scope:

- Crashes, hangs or excessive memory use caused by a crafted `.hwpx`, `.hwp` or `.hml` file.
- Path traversal or zip-slip when reading or writing documents.
- `hwp-ai mcp` reading or writing outside the folder given with `--root` (or `HWPAI_ROOT`), including through links, or opening files with other extensions than `.hwpx`, `.hwp` and `.hml`.
- Ways around the MCP limits: `--force` or `--image` passed through `hwp_command`.

Out of scope:

- Problems that need an attacker who can already run arbitrary commands as the same user.
- Documents that open but render differently from the desktop word processor; please report these as normal issues.
