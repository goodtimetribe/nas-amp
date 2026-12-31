# Security Policy

## Supported versions

Security fixes target the latest published release and the current `main`
branch. Older releases may not receive backports.

## Reporting a vulnerability

Do not open a public issue for a suspected vulnerability. Use a private
contact method listed on the repository owner's
[GitHub profile](https://github.com/goodtimetribe). If no private contact method
is available, open a minimal issue requesting a private security contact
without describing the vulnerability.

Include:

- the affected version or commit
- the supported operating system
- a minimal reproduction and expected impact
- relevant sanitized logs or network traces

Remove credentials, tokens, public addresses, device identifiers, and
unnecessary personal or network information before submission. Maintainers
will acknowledge and investigate reports as capacity permits; no response-time
service level is promised.

## Scope

Reports may cover NasAmp source, release archives, dependency use, discovery,
protocol parsing, Cast transport, local HTTP serving, and workflow
permissions. Reports limited to a user-controlled media server, local
misconfiguration, an unavailable audio codec, or an unsupported renderer
feature may be handled as normal issues rather than vulnerabilities.
