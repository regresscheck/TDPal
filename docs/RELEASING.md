# Releasing TDPal

## Making a release

1. Set the new version in `VERSION` (for example `0.2.0`) and commit it.
2. Tag the commit and push the tag:

   ```powershell
   git tag v0.2.0
   git push origin v0.2.0
   ```

3. The **Build** workflow (`.github/workflows/build.yml`) builds the app and installer from that commit, checks the tag matches `VERSION`, and creates a **draft** release with `TDPal-<version>-setup.exe` and its `.sha256` file.
4. Check the draft, then publish it on GitHub.

Release binaries are only ever built by this workflow, never on a developer machine, so each one can be traced to the commit and build scripts it came from.

## Code signing

TDPal is applying for free code signing from [SignPath Foundation](https://signpath.org). Until that is approved, releases are unsigned, and Windows Smart App Control can block them.

Once the SignPath project exists, the workflow gets these steps (SignPath's `signpath/github-action-submit-signing-request` action, with the organization ID, project slug, signing policy and an API token stored as repository secrets):

1. Build `bin\TDPal.exe` and upload it as an artifact; submit it for signing and wait for the approved, signed file.
2. Build the installer with the signed `TDPal.exe`. The Inno Setup uninstaller (`unins000.exe`) has to be signed too, or Smart App Control can block uninstalling: Inno Setup's `SignedUninstaller` / `SignedUninstallerDir` let a signed uninstaller from a previous signing round be reused, so the uninstaller goes through the same signing request as the app.
3. Submit the finished `TDPal-<version>-setup.exe` for signing and attach the signed file to the release.

Every signing request is approved by hand in SignPath by an approver (see "Code signing policy" in the README).

SignPath's configuration must require the file metadata the build produces: product name `TDPal`, and the same product version on every signed file of a release. `build.ps1` and the installer script both take the version from `VERSION` (or the tag), so they match.
