# Release handoff: v1.0.491 (finish on the Mac)

The Windows half of v1.0.491 is done:

- `build.number` is 491 and pushed to `master`.
- GitHub Release `v1.0.491` exists as a **draft** with `Snipyard.exe` attached
  (FileVersion 1.0.491). Release notes are already written.

Windows and macOS go public together: nothing is visible to users until the
`--draft=false` step below.

What is left, on a Mac:

```bash
git pull                              # must include this file and build.number 491
./publish-mac.sh                      # builds 1.0.491, ad-hoc signs the .app, packs both tarballs
gh release upload v1.0.491 ./publish-mac/Snipyard-macos-arm64.tar.gz \
    ./publish-mac/Snipyard-macos-x64.tar.gz
```

Check before publishing:

- The integrations with Codex, Copilot, Antigravity and Grok have never been run on
  macOS. If one of these CLIs is installed there, open a session with it: Chat View should
  show the reply, and the status bar the model.
- `CFBundleVersion` in both tarballs' `Info.plist` is `1.0.491`.
- `gh release view v1.0.491` lists three assets: `Snipyard.exe`,
  `Snipyard-macos-arm64.tar.gz`, `Snipyard-macos-x64.tar.gz`.

Then publish and clean up:

```bash
gh release edit v1.0.491 --draft=false --latest
git rm RELEASE-HANDOFF.md
# remove the "Release handoff" note at the top of "Release Process" in CLAUDE.md
git commit -am "Finish the v1.0.491 release and remove the handoff note"
git push
```

Do not run `dotnet publish` for Windows again and do not commit a new
`build.number`: the version must stay 1.0.491 on all three assets.
