# Build the illustrated handbook

The bilingual Markdown in [the wiki](../wiki/Home.md) is the source. From a trusted checkout, install the pinned .NET SDK and `cmark-gfm` with the table extension. Run this on Linux, choosing a fresh output directory each time.

```bash
scripts/awa handbook --out artifacts/handbook
```

Open `index.html` or `index-zh-CN.html` directly. Search, captions, numbered callouts and screenshot zoom all work offline. Without release metadata the Downloads page points to the latest GitHub release.

For publication, use the matching signed stable manifest, its adjacent `.minisig` and Minisign.

```bash
scripts/awa handbook --manifest /path/to/manifest.json --out artifacts/site
```

The generator checks the signature against the checked-in key, release version, validity window and complete download list. It copies only referenced illustrations, the verified public manifest and signature, site assets and license to the static tree. Review the result before publishing the tree to `gh-pages`. The GitHub archive of that branch is also the offline edition. Keep personal accounts, access codes and device data out of new screenshots.
