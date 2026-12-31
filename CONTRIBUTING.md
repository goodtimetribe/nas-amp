# Contributing to NasAmp

Contributions are welcome when they remain focused on the project's purpose:
portable UPnP/DLNA discovery, media browsing, queueing, local playback, and
Chromecast playback. Small, well-scoped pull requests are easier to review and
less likely to introduce protocol or platform regressions.

## Before starting

- Search existing issues and pull requests for overlapping work.
- Use an issue for a bug, significant behavior change, or new playback
  transport before implementing a large change.
- Keep vendor-specific behavior behind an interface and out of the generic
  discovery, media, queue, and console layers.
- Do not submit credentials, LAN captures, public device addresses, tokens, or
  other sensitive environment data.

Security vulnerabilities must be reported privately under
[SECURITY.md](SECURITY.md), not through a public issue.

## Development

Install the .NET 10 SDK. Linux and macOS local playback also require `ffplay`
from FFmpeg at runtime; the release and unit-test workflows do not bundle it.

Run from the repository root:

```text
dotnet restore NasAmp.sln
dotnet build NasAmp.sln
dotnet test NasAmp.sln
python -m unittest discover -s tests/release_notes -p "test_*.py"
```

For a platform publish, use the appropriate declared RID:

```text
dotnet publish src/NasAmp/NasAmp.csproj -c Release -r win-x64 --self-contained true
dotnet publish src/NasAmp/NasAmp.csproj -c Release -r linux-x64 --self-contained true
dotnet publish src/NasAmp/NasAmp.csproj -c Release -r osx-arm64 --self-contained true
```

## Change expectations

- Add focused tests for behavior changes and retain existing protocol
  boundaries.
- Keep console, playback, discovery, Cast, and UPnP code isolated behind the
  existing abstractions.
- Preserve explicit user-visible errors; do not turn malformed network data or
  playback failures into silent success.
- Update `README.md`, `CHANGELOG.md`, and relevant architecture guidance for
  user-visible or contributor-visible changes.
- Keep dependencies, workflows, and permissions to the minimum required scope.

## Pull requests

Use the pull request template and describe the problem, implementation, and
verification performed. Documentation-only changes do not require runtime
tests, but should have a clean diff and accurate links.

By submitting a contribution, you agree that it is provided under the
repository's GPL-3.0 license. Maintainers may close or ask to revise work that
is out of scope, unverifiable, unsafe, or incompatible with the supported
platform and protocol boundaries.
