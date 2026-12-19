# AkiRoute Release Checklist / 发布清单 (SOP)

> One page, in order. Every step is a gate: a failed gate stops the release —
> never weaken a check to get through. Remote-facing steps (push, tag, release
> publish, repo description, artifact deletion) are **individual approval
> gates**: confirm with the maintainer before each one, never batch them
> silently.
>
> 每一步都是门禁：门失败即停，不得为过关而弱化检查。推送、打 tag、发布
> Release、更新仓库描述、删除产物为独立授权门，逐项获批后执行。
>
> This project's final release is **1.0.0** (maintenance ended); this SOP is
> kept for any future security-relevant fix release.

## 1. Pre-flight (pre-commit)

- [ ] Suites green, exact commands, no `-p:Platform=x64` on `dotnet test` and
      `LogFileName` stays a plain filename with `--results-directory artifacts`
      (a subdirectory LogFileName or the x64 platform layout makes the TRX
      gate misreport — both failure modes reproduced 2026-12-19):
  ```powershell
  dotnet restore Akiroute/Akiroute.csproj --locked-mode
  dotnet restore Akiroute.Tests/Akiroute.Tests.csproj --locked-mode
  dotnet test Akiroute.Tests/Akiroute.Tests.csproj -c Debug --results-directory artifacts --logger "trx;LogFileName=debug.trx"
  dotnet test Akiroute.Tests/Akiroute.Tests.csproj -c Release --results-directory artifacts --logger "trx;LogFileName=release.trx"
  Invoke-Pester -Path tools/tests -CI
  ./tools/Test-CiResults.ps1 -TrxPath artifacts/debug.trx
  ./tools/Test-CiResults.ps1 -TrxPath artifacts/release.trx
  ```
  The TRX gate requires **0 skipped** and **≥12 executed engine variants**.
- [ ] Engine matrix reality check: the bundled `Assets/engine/xray.exe` version
      matches the pinned `tools/assets/xray-manifest.json` entry.
- [ ] Version bump: set `<Version>` in `Akiroute/Akiroute.csproj` and commit
      (`chore: finalize version X.Y.Z ...`). Record the commit SHA — it becomes
      the release SHA.
- [ ] README/docs state the same version; `git grep -n "0\.1\.3" -- "*.csproj" "*.md" "*.html"`
      (git grep only — a plain recursive grep self-hits on local untracked
      artifacts under `docs/superpowers/`) returns nothing stale.

## 2. Merge flow (approval gate: push + merge)

- [ ] `git fetch origin`; verify `main..origin/main` is still empty.
- [ ] Push the review branch → `git checkout main` → `git pull --ff-only` →
      `git merge --ff-only <branch>` → `git push origin main`.
- [ ] If `--ff-only` fails (origin/main moved): **stop**, report the divergence,
      escalate. Never force, never rebase over remote work.
- [ ] Cloud CI must be green on the release SHA (`gh run watch <id> --exit-status`),
      including the TRX engine gate (≥12 executed variants, 0 skipped).

## 3. Package (clean tree only)

- [ ] `git status --porcelain` is **empty**. `tools/package.ps1:24-27` throws on
      a dirty tree; `-AllowDirtyForLocalVerification` is for pre-commit local
      verification ONLY and records `treeDirty=true` — such a zip is never a
      release artifact.
- [ ] ```powershell
      ./tools/package.ps1 -Version <version>
      ./tools/Test-Package.ps1 -PackagePath release/Akiroute-<version>-win-x64.zip
      ```
      Expect exit 0 and `Package OK ... (commit <release-SHA>)`. The script's
      `FileVersion.StartsWith($Version)` check (package.ps1:62-65) must pass.
- [ ] **Invariant: tag SHA == manifest commit == packaged tree SHA.** The tag
      points at the exact commit the manifest records.
- [ ] `Get-FileHash` on the zip matches the emitted `.sha256` sidecar.
- [ ] Cross-check README footprint numbers against the real package payload
      (size/count from `manifest.json`); any README fix goes into a follow-up
      commit that re-enters the full merge + CI + repackage loop before the tag
      — never package from a dirty tree.

## 4. Smoke acceptance (real machine)

- [ ] Back up `settings.json` and record its SHA-256 before the run; hash-restore
      after. All acceptance data isolated from personal data.
- [ ] Extract the zip to a **fresh empty directory**; verify `manifest.json`
      (version, commit == release SHA, `treeDirty=false`).
- [ ] Launch the exe; UI renders. Import a representative link set
      (ss / vmess / trojan / vless / hysteria2); spot-check persisted fields.
- [ ] Negative case: an h2/http transport link is **rejected at import** with
      the localized message (engine removed HTTP transport).
- [ ] E2E: start a local test server AFTER app startup (the startup orphan sweep
      kills path-matched engines — keep it on a distinct path), select a node,
      Start, `curl` through `127.0.0.1:3333` (socks) / `:3334` (http) → expected
      marker; Stop → listener closed, engine process gone, temp config deleted.
- [ ] Real exit via tray 退出 (close button hides to tray by design): process
      gone, no orphan engine, no temp config, no listener, settings SHA matches
      the pre-test backup.
- [ ] Record incidents transparently. Any smoke failure → fix forward on a
      branch → merge flow → CI green → repackage → re-smoke. **Never tag a SHA
      that failed smoke.**

## 5. Tag + Release (approval gates: tag push, release publish, description)

- [ ] `git tag -a v<version> <release-SHA> -m "AkiRoute <version> — final release"`
      → `git push origin v<version>`; verify `git rev-parse v<version>^{commit}`
      equals the manifest commit.
- [ ] Naming decision (F24, recorded here): assets keep the script's naming
      `Akiroute-<version>-win-x64.zip` (+ `.sha256`), while tags/releases keep
      the `v` prefix. The historical v-prefixed asset names (v0.1.0–v0.1.3) are
      superseded by the current release's assets.
- [ ] Create the release as a **draft first** (never needs a deletion to fix):
      ```powershell
      gh release create v<version> release/Akiroute-<version>-win-x64.zip release/Akiroute-<version>-win-x64.zip.sha256 --draft --title "v<version>" --notes-file <notes>
      gh release view v<version> --json assets   # asset digests == local Get-FileHash
      gh release edit v<version> --draft=false --latest
      ```
      Release notes must state truthfully: what changed since the previous
      release, package contents (manifest.json, THIRD-PARTY-NOTICES.md incl.
      WebView2, LICENSE), verification instructions (.sha256 +
      `tools/Verify-XrayDigest.ps1`), the verified platform claims (Windows 11
      x64 verified; Windows 10 1809+ x64 declared but unverified; engine assets
      x64-only), any behavior change (h2/http links no longer importable), and
      the maintenance-termination statement.
- [ ] Update the repo description (AkiRoute wording + final-version note); do
      **not** archive the repository.
- [ ] Post-release cleanup (separately approved): after inspection, delete
      superseded **local** artifacts in `release/` (e.g. a dirty-tree zip from
      an earlier verification run). Old published GitHub releases
      (v0.1.0–v0.1.3) are never deleted or edited.

## 6. Shelved items (intentional, per plan decision)

- `tools/tests/Package.Tests.ps1` and `tools/tests/Fetch-Assets.Tests.ps1`
  (T12 optional Pester suites from `2026-11-21-project-remediation.md:283-284`)
  are **intentionally shelved**: the packaging pipeline is verified by the
  mandatory `tools/Test-Package.ps1` structural gate plus real-machine smoke
  acceptance on every release. If either suite is added later, wire it into
  `Invoke-Pester -Path tools/tests -CI`.
