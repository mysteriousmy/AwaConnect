# Build the website and illustrated handbook

The home pages use [one bilingual template](site/home.html). The illustrated chapters come from [the wiki](../wiki/Home.md). On Linux, install the pinned .NET SDK and `cmark-gfm` with the table extension. Run the generator from a trusted checkout and choose a fresh output directory each time.

```bash
scripts/awa handbook --out artifacts/handbook
```

| Page | English | Simplified Chinese |
| --- | --- | --- |
| Website | `index.html` | `zh-CN.html` |
| Handbook | `guide.html` | `index-zh-CN.html` |
| Downloads | `downloads.html` | `downloads-zh-CN.html` |

Open these files directly. Search, captions, numbered callouts and screenshot zoom work offline. Without release metadata the downloads page links to the latest GitHub release. With a verified catalog, platform links on the home page jump to the matching download section.

Edit both translations in `{{English|简体中文}}` pairs. The template uses `@page:First-connection@` for chapter links and `@get:windows@` for download sections. Keep screenshots in `docs/wiki/images` free of personal accounts, access codes and identifiable device data. The font, art and 1200 × 630 link previews are served locally from `site/`. See [the generator](../../scripts/AwaConnect.Build/HandbookSite.cs) for the asset list and public URLs.

## Publish on GitHub Pages

For publication, use the matching signed stable manifest, its adjacent `.minisig` and Minisign.

```bash
scripts/awa handbook --manifest /path/to/manifest.json --out artifacts/site
```

The generator checks the signature against the checked-in key, release version, validity window and complete download list. It also generates the pinned Docker installation files and `sitemap.xml`.

1. Review both home pages, search, downloads and the sitemap. Use the stable source and its matching manifest.
2. Copy the output including `.nojekyll` over a clean checkout of `gh-pages`. Preserve the existing Google HTML and IndexNow text verification files at the branch root. They belong to the deployed site and are independent of the release. Review any removed files individually.
3. Check that the manifest and signature match the originals byte for byte. For a website-only change, the Docker files must also stay unchanged. Push the reviewed commit to `gh-pages`. The GitHub archive of this branch is the offline edition.
4. Once Pages finishes deploying, check the [public sitemap](https://mysteriousmy.github.io/AwaConnect/sitemap.xml), verification files, downloads and both language links. The canonical English home is the project root. Keep the case-sensitive `/AwaConnect/` path in every public URL.
