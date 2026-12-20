# AuxHop Repository Engineering Rules

## 1. Mandatory Web + GitHub Sync on Every Feature or Change
Whenever adding a feature, changing UI/CLI behavior, or cutting a release in `AuxHop`:
1. **Desktop & Packaging**: Update `src/AudioSwitch/` (Windows) and `src/AudioSwitch.Linux/` (Linux), keep versions synchronized (`AudioSwitch.csproj`, `InstallerService.cs`, `AudioSwitch.Linux.csproj`, `packaging/linux/build_packages.py`), rebuild `dist/AuxHop-<ver>.exe`, `dist-linux/auxhop_<ver>_amd64.deb`, and `dist-linux/AuxHop-linux-x64.tar.gz`, and delete superseded binaries from `dist/` and `dist-linux/`.
2. **GitHub Docs & Metadata**: Update `README.md` (feature bullets, CLI flags, SHA-256 checksums) and `docs/ARCHITECTURE.md`, update `gh repo edit` description/homepage when needed, follow the 4-stage PR workflow (`Issue -> dev -> PR -> Review -> Squash-merge into main -> sync dev`), and publish the GitHub Release on `https://github.com/deshanFdo/auxhop`.
3. **Website, Interactive Simulator & LLM Docs (`web/`)**: Update `web/src/app/page.tsx`, `web/src/components/DynamicIslandDemo.tsx` (keep the interactive simulator matched to real desktop controls), `web/src/lib/guides.ts`, `web/src/lib/releases.ts`, `web/src/lib/downloadTracker.ts`, `web/src/app/contact/page.tsx`, `web/src/middleware.ts`, `web/public/llms.txt`, and `web/public/llms-full.txt`, run `npm run build` in `web/`, redeploy Vercel project `auxhop` (`https://auxhop.vercel.app`), verify live routes/redirects, and ping IndexNow.

## 2. Legacy Upgrade Compatibility & Writing Style
- Keep internal C# namespaces (`AudioSwitch`), DPAPI seal strings, mutex/pipe names, and legacy `WaveDock` / `AudioSwitch` migration & uninstall keys intact so upgrades never fail.
- Never use Unicode em-dashes (`U+2014`) in user-facing UI, website copy, READMEs, comments, or commit/PR text (allowed only inside parser regex character classes like `[-–—]`).
