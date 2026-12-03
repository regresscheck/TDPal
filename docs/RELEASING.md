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

Releases are not code-signed. Windows SmartScreen warns about the setup and Smart App Control blocks it; the README's FAQ tells users what to do.

If a signing certificate becomes available, three files have to be signed, in this order:

1. `bin\TDPal.exe`.
2. The Inno Setup uninstaller (`unins000.exe`), or Smart App Control can block uninstalling: Inno Setup's `SignedUninstaller` / `SignedUninstallerDir` let a signed uninstaller be reused when the installer is built with the signed `TDPal.exe`.
3. The finished `TDPal-<version>-setup.exe`.
