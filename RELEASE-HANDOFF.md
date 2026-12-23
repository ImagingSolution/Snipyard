# Release handoff: v1.0.493 (finish on the Mac)

The Windows half of v1.0.493 is done:

- `build.number` is 493 and pushed to `master`.
- GitHub Release `v1.0.493` exists as a **draft** with `Snipyard.exe` attached
  (FileVersion 1.0.493). Release notes are already written.

Windows and macOS go public together: nothing is visible to users until the
`--draft=false` step below.

What is left, on a Mac:

```bash
git pull                              # must include this file and build.number 493
./publish-mac.sh                      # builds 1.0.493, ad-hoc signs the .app, packs both tarballs
gh release upload v1.0.493 ./publish-mac/Snipyard-macos-arm64.tar.gz \
    ./publish-mac/Snipyard-macos-x64.tar.gz
```

Check before publishing:

- Clicking the mode badge in the status bar cycles the mode; in Claude Code,
  right-clicking it (also Control-click) shows only Plan (/plan). This has not
  been tried in the running app on either OS.
- `CFBundleVersion` in both tarballs' `Info.plist` is `1.0.493`.
- `gh release view v1.0.493` lists three assets: `Snipyard.exe`,
  `Snipyard-macos-arm64.tar.gz`, `Snipyard-macos-x64.tar.gz`.

Then publish and clean up:

```bash
gh release edit v1.0.493 --draft=false --latest
git rm RELEASE-HANDOFF.md
# remove the "Release handoff" note at the top of "Release Process" in CLAUDE.md
git commit -am "Finish the v1.0.493 release and remove the handoff note"
git push
```

Do not run `dotnet publish` for Windows again and do not commit a new
`build.number`: the version must stay 1.0.493 on all three assets.
