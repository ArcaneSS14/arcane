# Arcane changelog

`PR Changelogs` runs daily at 03:00 Moscow time (00:00 UTC), with an optional manual run on the default branch. It appends valid, missing PR entries to `Resources/Changelog/ArcaneChangelog.yml`. It never rewrites an existing entry and does not commit when there is nothing to add. If the branch advances concurrently, a non-fast-forward push fails; rerun the job from the new branch head.

Use one visible `:cl:` or 🆑 block with `add:`, `remove:`, `tweak:` or `fix:` entries. A manual entry for a PR should carry its `prNumber` and `url` so it won't be collected again. Additions use the next journal ID even when recovering an older PR. Update existing entries by a reviewed Git change, not by editing the PR description.

Publish packages the checked-in journal and checks the local client ZIP before upload. It does not collect changelog entries or check Discord delivery history. After upload, only the public manifest is checked; public ZIPs are not downloaded again. The existing Publish With Changelog entry point sends the normal build notice after successful publication; it no longer sends individual changelog cards.

The collector is tested locally, not in PR CI. Use a block list for `Entries`. Local collector check: from `Tools/changelog`, install the declared dependencies and run `npm test`. For a read-only rehearsal call `node Tools/changelog/changelog.js --dry-run --snapshot <full SHA>` from the checkout with `GITHUB_REPOSITORY` set.
