# Remote Play Enhanced website

Static Astro + SolidJS site describing the mod and desktop app. It is published
to GitHub Pages by `.github/workflows/pages.yml` and serves the latest published
GitHub release installers on the Download page.

## Local development

```bash
cd site
npm install
npm run dev      # http://127.0.0.1:4325
npm test
npm run build
npm run preview
```

## GitHub Pages and custom domain

- The site builds to `site/dist` and is deployed with
  `actions/upload-pages-artifact` and `actions/deploy-pages`.
- `site/public/CNAME` contains `cotl-rpe.webslc.com`, which is copied to the
  deployed artifact.
- Add a DNS `CNAME` record for `cotl-rpe` pointing to `l1lith.github.io`.
- In the repository's **Settings → Pages**, set the source to **GitHub Actions**
  and enforce HTTPS after the certificate is issued.
- The workflow builds with `SITE_URL=https://cotl-rpe.webslc.com`. Override it
  with the repository variable `SITE_URL` if the domain changes.
- The download picker reads
  `https://api.github.com/repos/L1lith/Cult-of-the-Lamb-Remote-Play-Enhanced/releases/latest`.
  It lists installers for the selected platform and links the standalone
  `RemotePlayEnhanced.zip` when attached to the latest release.

## Content

- `src/pages/index.astro` — overview and feature summary
- `src/pages/download.astro` — installer picker and manual install steps
- `src/pages/guide.astro` — setup, features, settings table, updates and diagnostics
- `src/components/DownloadPicker.jsx` — release asset picker
- `src/lib/releases.js` — pure platform/asset classification helpers (tested)
