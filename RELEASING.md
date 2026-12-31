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

GitHub Releases is created automatically only by a pushed `v*` tag. The
workflow has read access while building and write access only in the final
release job. It does not run for branches or ordinary pull requests.

If a tagged run fails, fix the underlying issue on `main` without moving the
old tag. Delete the incomplete GitHub Release or artifacts if appropriate, then
create a new patch version and tag. Do not force-push an existing release tag.
