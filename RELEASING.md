# Releasing NasAmp

NasAmp uses Semantic Versioning. The single source of truth for the build and
release version is `Directory.Build.props`. Git tags and release notes must
match that version.

## Before a release

1. Start from an up-to-date `main` branch and choose the next version according
   to SemVer.
2. Update `<Version>` in `Directory.Build.props`.
3. Move completed user-visible items from `[Unreleased]` in `CHANGELOG.md` into
   a new `## [X.Y.Z] - YYYY-MM-DD` section.
4. Run:

   ```text
   dotnet restore NasAmp.sln
   dotnet build NasAmp.sln --configuration Release
   dotnet test NasAmp.sln --configuration Release
   python -m unittest discover -s tests/release_notes -p "test_*.py"
   ```

5. Submit and merge the version and changelog update through the normal pull
   request process. Do not reuse an existing version tag.

## Create the release

After the version commit is on `main`, create and push an annotated tag named
`vX.Y.Z`:

```text
git tag -a vX.Y.Z -m "NasAmp X.Y.Z"
git push origin vX.Y.Z
```

The `release` workflow validates that the tag exactly matches
`Directory.Build.props`, builds self-contained archives for `win-x64`,
`win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, and `osx-arm64`, verifies
the expected executable, and uploads the archives plus `SHA256SUMS.txt`.
Release notes are extracted from the matching `CHANGELOG.md` section.

## Release publication and recovery

GitHub Releases is created automatically by a pushed `v*` tag. Maintainers can
also start the same workflow manually for an existing immutable tag, which is
used to retry publication after a release-infrastructure failure. The workflow
has read access while building and write access only in the final release job.
It does not run from branches or ordinary pull requests.

If publication fails before a GitHub Release is created, merge the smallest
workflow fix and manually run `Release` with the same existing tag. If the
application artifacts themselves are defective, fix `main` and create a new
patch version instead. Do not force-push or move an existing release tag.
