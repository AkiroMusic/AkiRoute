# AkiRoute Final Closing Plan / 收官计划

> **For agentic workers:** Execute phases **C1–C9 strictly in order**. Checkboxes track actual completion. Every phase names its verification commands and its failure/rollback handling. Remote-facing steps (push, merge to `main`, tag, GitHub Release, repo description, artifact deletion) are explicit authorization gates — run each only under Akiro's approval for that step; never batch them silently. / 严格按 C1–C9 顺序执行；勾选必须反映实际状态；每阶段写明验证命令与失败/回滚处理；推送、合并 main、打 tag、发 Release、改仓库描述、删产物均为独立授权门，逐项确认后才执行。

**Context / 背景:** The remediation plan (`2026-11-21-project-remediation.md`, T01–T12) is implemented locally and double-arbitrated, but **every change is still uncommitted**: `HEAD == main == origin/main == 88e5e9b` with 0 commits between them and 84 porcelain entries (verified this session, see Grounding). 27 findings (F01–F17 confirmed, F18–F27 low/unverified-aspect) were arbitrated with repro evidence. `release/` holds a dirty-tree `Akiroute-0.1.3-win-x64.zip` (`treeDirty=true`), GitHub still serves legacy v0.1.3 as Latest, and the project is closing: this plan takes the repo to a truthful, committed, CI-green, packaged, released **v1.0.0 final state** with a maintenance-terminated README — repo stays public, **not archived**. / 整改已实现并双重复核，但全部改动仍未提交（本会话实测 HEAD/main/origin/main 同为 88e5e9b、84 项待提交）；27 项发现已仲裁。本计划把仓库推进到真实、已提交、CI 绿、打包验收、以 v1.0.0 发布的收官状态，README 声明维护终止，仓库保持公开、**不归档**。

**Goal / 目标:** Close out findings F01–F27, make all documentation truthful, commit/merge/push once, get cloud CI green (12-variant real-engine gate), finalize version **1.0.0**, package from a clean tree, run real-machine smoke acceptance, publish GitHub Release v1.0.0 (zip + sha256, --latest), and write the final closing report. / 关闭全部发现、文档纠偏、一次性提交合并推送、云端 CI 绿、定稿 1.0.0、干净树打包、实机冒烟、发布 v1.0.0、输出收官报告。

**Order / 顺序:** C1 fix F01–F17 → C2 low items F18–F27 → C3 README EOL statement → C4 commit/push/merge → C5 cloud CI green → C6 version 1.0.0 + clean-tree package → C7 real-machine smoke → C8 tag v1.0.0 + Release → C9 final report.

**Estimate / 工作量:** ≈3–5 focused days including CI wait and GUI acceptance. GUI phases use the `computer-use` skill; plan execution follows `executing-plans` / `subagent-driven-development`.

## Grounding / 依据（本会话已核验 vs 引用材料）

Verified by running in this session (2026-12-19):
- `git rev-parse HEAD main origin/main` → all `88e5e9b295a73385cedb2a1a5129168cb09f806b`; `git log main..HEAD --oneline` → empty; `git status --porcelain | wc -l` → **84** (F03).
- `ls tools/` → `package.ps1`, `Test-Package.ps1`, `Test-CiResults.ps1`, `Verify-XrayDigest.ps1`, `fetch-assets.ps1` exist; `tools/tests/` has only `AssetManifest.Tests.ps1` + `Verify-XrayDigest.Tests.ps1`; `docs/maintenance/` does not exist (F12).
- `.github/workflows/ci.yml` (working tree) has `permissions:` (l.8), `timeout-minutes: 30` (l.18), SHA-pinned `checkout@11d5960a…` (l.21), TRX gate `Test-CiResults.ps1 -TrxPath artifacts/test-results.trx` (l.52), and its test step already uses the correct pattern `dotnet test … --results-directory artifacts --logger "trx;LogFileName=test-results.trx"` (l.47) — local `dotnet test` must mirror it (see C4); triggers `push: branches: [main]` + `pull_request` — so each main push auto-runs CI.
- `Akiroute/Akiroute.csproj:25` = `<Version>0.1.3</Version>` (F09); README `:212`/`:435` still say "365 tests" (F05); `docs/index.html` contains **no version reference at all** (grep for `0.1.3|v0.1|version` → empty, consistent with F14).
- `.gitignore:40` has only `.superpowers/`; `docs/superpowers/` is untracked and **not** ignored (`?? docs/superpowers/` in status, 40 untracked entries) (F22); `.gitignore:38-39` already ignores `artifacts/` and `release/`.
- `tools/package.ps1` produces `Akiroute-$Version-win-x64.zip` (no `v` prefix, ~l.33/l.95) and enforces exe `FileVersion.StartsWith($Version)` (~l.62-65) (F24, F09).
- Repo URL used by docs: `github.com/AkiroMusic/AkiRoute` (F10/F23).
- `git grep -n "0\.1\.3" -- "*.csproj" "*.md" "*.html"` → only `Akiroute/Akiroute.csproj:25` (a plain `grep -rn` over the tree is unusable for this: it ignores `.gitignore` and self-hits ~15+ local artifacts under `docs/superpowers/`).

Verified by running in this revision pass (2026-12-19 probes; artifacts deleted afterwards, tree back to 84 porcelain entries):
- `dotnet test Akiroute.Tests/Akiroute.Tests.csproj --no-build -c Debug --filter "FullyQualifiedName~TuicNode_IsRejectedByBuilder" --logger "trx;LogFileName=artifacts/probe.trx"` → `结果文件: …\Akiroute.Tests\TestResults\artifacts/probe.trx`, `已通过!` — a subdirectory `LogFileName` lands **inside the default results directory**, not at repo-root `artifacts/`, so `Test-CiResults.ps1 -TrxPath artifacts/…` would throw "TRX file not found".
- Same command plus `-p:Platform=x64` → `已跳过! - 失败: 0，通过: 0，已跳过: 1` — the x64 output layout (`bin/x64/Debug/net10.0-…/`) makes the engine-asset path at `XrayConfigValidationTests.cs:57` (`BaseDirectory/../../../..`) resolve inside `Akiroute.Tests/`, the engine is unreachable and engine cases skip; `Test-CiResults.ps1` (throws on any skipped, requires ≥12 executed variants, `tools/Test-CiResults.ps1:42-49`) goes red. Without the platform flag the same test passes.
- This resolves the 363-vs-374 count conflict: both numbers were real — 363 (357 passed / 6 skipped) came from a layout where the 6 engine cases skipped as unreachable; an engine-resolvable TRX parses Passed=374 / 0 skipped. The corrected C4 commands therefore expect **374 passed / 0 skipped**.

Not run in either session (deferred to the phase where they belong): full Debug/Release suites, engine matrix beyond the single filtered probe, packaging, CI runs, all `gh` remote reads/writes. Code anchors and repro evidence for F01–F27 come from the arbitration-verified findings supplied with the closing ask (each carries a `confirmNote` with independently reproduced or read-code evidence).

## Global Constraints / 全局约束

1. Pinned stack unchanged: .NET 10 / WinUI 3 / xUnit 2.9.3 / Pester 5.7.1 (CI) / Xray `26.3.27` bundle. 不升级引擎与技术栈。
2. `release/` and `artifacts/` are gitignored — package outputs never enter the commit. 产物不入库。
3. Docs/commits bilingual, EN-first; no auto protective commits; no force push; no release deletion; no direct `main` edits outside the approved merge flow. 双语 EN-first；不自动保护性提交；不 force push；不删 Release。
4. Local proxy for tooling: `http://127.0.0.1:7897` only (7890 retired). 工具代理仅 7897。
5. Tests use temp settings/config/log paths and fake feed content; the GUI smoke protocol backs up settings and hash-restores before/after (ledger protocol, `progress.md:28`). 测试与实机验收全程隔离个人数据。
6. Old releases v0.1.0–v0.1.3 remain untouched; the dirty-tree 0.1.3 zip in `release/` is deleted only after inspection + explicit approval (T12 rule). 旧 Release 不动；脏树 zip 删除前先检查并获批。
7. Repo is **not archived** at closing (Akiro's decision, overriding F23's archive suggestion); description is updated to AkiRoute wording. 收官**不归档**仓库；描述更新为 AkiRoute。

## Delivery map / 阶段与依赖

| Phase | Scope | Independent acceptance gate / 独立验收 |
|---|---|---|
| C1 | Fix confirmed F01–F17 (code + tests + docs) | Full Debug/Release suites + Pester + targeted grep audits |
| C2 | Low items F18–F25 (F26/F27 land in C6/C5) | Same suites stay green |
| C3 | README maintenance-termination statement (F13) | Docs review: EOL present, roadmap de-fanged |
| C4 | Commit all → push branch → `--ff-only` merge to main → push main | Clean status; ff-only succeeds; CI auto-triggered |
| C5 | Cloud CI green incl. 12-variant engine gate (F27) | `gh run watch` exit 0 + Test-CiResults variants=12 skipped=0 |
| C6 | Version → 1.0.0 (F09) + clean-tree package + Test-Package (F04) | `package.ps1` + `Test-Package.ps1` exit 0, `treeDirty=false` |
| C7 | Real-machine smoke acceptance on the packaged zip (F17 optional) | E2E checklist all pass; no residue |
| C8 | Tag `v1.0.0` + GitHub Release (zip + sha256, --latest) + description (F11, F23) | Asset digest matches local hash; tag SHA == manifest commit |
| C9 | Final closing report | Report written with per-finding evidence |

---

## C1 — Fix confirmed findings F01–F17 / 修复已确认问题

**Priority:** P1. Fix order within C1 is by area to avoid file contention: code-boundary fixes first, then docs, then final measurement. / 修复按区域排序：先代码边界，再文档，最后统一实测计数。

### C1.1 Settings snapshot race (F01, high)

**Files:** `Akiroute/Services/SettingsPersistenceCoordinator.cs:85`, `Akiroute/ViewModels/NodeListViewModel.cs:569-642` (mutations under `_nodesGate` at :622/:631), `Akiroute/ViewModels/MainViewModel.cs:135-156`, `Akiroute/App.xaml.cs:478` (+ sweep timer :234-238/:283), `Akiroute/ViewModels/SettingsViewModel.cs:365`, `Akiroute/Views/MainWindow.xaml.cs:709`, `Akiroute/Services/SubscriptionRefreshCoordinator.cs:95-107`; tests: extend `SettingsPersistenceCoordinatorTests.cs` / `NodeListViewModelTests.cs`.

- [ ] Establish one shared synchronization boundary for `Settings.Nodes`/`ProcessRules` mutation and snapshot capture: either route `ApplyFeedParsed`'s model commit through `_runOnUiThread` (UI-thread affinity), **or** have `Capture()` run through `IStateDispatcher` on the UI thread; pick one, apply it consistently, and document the contract in a brief comment. / 让变更与快照走同一同步边界，二选一并保持一致。
- [ ] Unify the three bypass direct-write points (`App.xaml.cs:478`, `SettingsViewModel.cs:365`, `MainWindow.xaml.cs:709`) onto the coordinator snapshot primitive — no caller may JSON-serialize live settings on its own thread. / 三个旁路直写点统一走 coordinator 快照原语。
- [ ] Add a regression test mirroring the confirmed repro shape with real production types: one thread mutates `Settings.Nodes` under `_nodesGate` (ApplyFeedParsed path), another loops `SaveNow()`; assert no exception escapes and no torn save. Suggested name: `SnapshotSave_ConcurrentNodeMutation_DoesNotThrowOrTear`. / 复刻复现形态的竞态回归测试。
- [ ] Note: `MainViewModel.cs:152`'s catch (`IOException`/`UnauthorizedAccessException` only) must not be widened to swallow logic bugs; the fix removes the race, not the visibility of failures.

**Verification:** new test red→green; full Debug+Release suites green; optional console repro (if rebuilt) runs 600 saves with 0 errors. **Rollback:** revert the single commit area; no settings-schema change; recovery path preserved.

### C1.2 h2/http transport rejection + httpupgrade passthrough (F02, high)

**Files:** `Akiroute/Services/NodeLinkProtocols.cs:139/197/228`, `Akiroute/Services/ClashNodeMapper.cs:190-213`, `Akiroute/Services/XrayConfigBuilder.cs:340-351` (vless/trojan :348-350, vmess :395-397), `Akiroute/Services/ProxyCapabilities.cs`, `Akiroute/Views/Dialogs/EditNodeDialog.xaml.cs`, `Akiroute/Tests/Services/XrayConfigValidationTests.cs:63-77`, both `.resw`; normalizer as needed.

- [ ] Reject `network=h2|http` at the import/edit boundary with a clear localized message (align with the TUIC precedent; note in the message that the bundled engine removed HTTP transport in favor of XHTTP). / 导入/编辑边界显式拒绝 h2/http。
- [ ] Remove the builder's http branches (:348-350, :395-397) and replace with a defensive throw so no h2/http config can ever be generated. / 移除 builder http 分支并加防御性抛出。
- [ ] Extend the engine validation matrix (`XrayConfigValidationTests.cs:63-77`): today it holds only ws/grpc + tcp-default variants (12 engine cases; `xhttp` and `httpupgrade` appear in **no** `Akiroute/**.cs` source — verified — so there are **no existing** httpupgrade/xhttp/tcp(header=http) positive cases). Add hand-written h2 and http configs as **negative** engine cases asserting Xray 26.3.27 rejects them ("…removed and migrated to XHTTP") — this locks the pinned-engine contract; and after the httpupgrade passthrough is implemented, **add** its positive engine case (host+path reaching `httpupgradeSettings`). Adding executed variants keeps `Test-CiResults.ps1` green (it requires ≥12 executed variants and 0 skipped — `tools/Test-CiResults.ps1:42-49`). / h2/http 以负例进矩阵；httpupgrade 实现透传后新增正例；现有矩阵仅 ws/grpc + tcp 默认，xhttp/httpupgrade 正例原本不存在。
- [ ] Implement httpupgrade `host`/`path` passthrough in both transport switches (engine accepts correct `httpupgradeSettings` — verified by arbitration); without it the config is silently degraded. / 补 httpupgrade host/path 透传。
- [ ] Update capability docs EN/ZH (README supported-transports wording + resw strings).

**Verification:** builder unit tests assert h2/http throws; import tests assert rejection message; real-engine run: `Assets/engine/xray.exe run -test -c <tmp>` — h2/http negative cases exit ≠ 0, the existing ws/grpc/tcp-default cases and the new httpupgrade positive case exit 0; CI TRX gate stays green (0 skipped, ≥12 executed variants). **Rollback:** revert commit; release notes must document that h2/http links no longer import (behavior change).

### C1.3 Restore-window commit guard (F08, medium)

**Files:** `Akiroute/ViewModels/NodeListViewModel.cs:569-641` (`ApplyFeedParsed`), tests in `NodeListViewModelTests.cs`; alternative touchpoints if option B: `App.xaml.cs:349`, `MainWindow.xaml.cs:795-820`.

- [ ] Inside `ApplyFeedParsed`'s `_nodesGate`, before mutating: verify `Settings.Subscriptions` still contains an entry with the same `Id` and consistent URL semantics; otherwise return `Stale` (zero mutation). / 提交前校验 entry 仍在 Settings.Subscriptions。
- [ ] Add `RestoreWindowLateFetch_DoesNotCommit`: a fetch tracked during the restore window (after `InvalidateAll`/`DrainAsync`) whose entry was removed by restore returns `Stale`; `_allNodes` and `Settings.Nodes` gain nothing. / 恢复窗口内新 fetch 不得提交。

**Verification:** new test red→green; full suites green (374-suite baseline; count re-measured in C1.5). **Rollback:** revert commit; alternative option B (pause the subscription timer during the restore transaction and `InvalidateAll` after) is the fallback design if option A proves invasive.

### C1.4 Documentation truth fixes (F05, F06, F07, F15, F14 wording)

**Files:** `README.md` (:5 badge, :106, :212, :325-327, :335), `docs/index.html` (:41, :54, :57, :59, :88, :111, :113, :130), `Akiroute/Helpers/AppPaths.cs:31`.

- [ ] **F06:** remove `tuic://` from `docs/index.html:57` (EN) and `:111` (ZH); the import path already rejects TUIC (`NodeLinkParser.cs` scheme switch has no tuic branch). / 官网删除 tuic://。
- [ ] **F07:** remove the `wintun.dll` claims from README `:106`/`:335` and docs `:88`/`:130`; change `AppPaths.cs:31` comment to `(xray.exe)`. **Keep** the TUN roadmap entries at README `:184`/`:407` (they are roadmap, not residue). / 删除四处 wintun 字样，保留路线图条目。
- [ ] **F14 (full sweep):** rewrite every overstatement found by `grep -in "real-time traffic\|live traffic\|实时流量" README.md docs/index.html` to the README:41/:278 access-log wording ("connection log activity chart — access-log growth, not network throughput"): `docs/index.html:54` ("watch live traffic charts"), `:59`/`:113` ("real-time traffic chart"), `:108` (ZH — two "实时流量" in one line), `README.md:10`, `README.md:251`. The **only** allowed survivor is the roadmap line `README.md:182` ("Real-time connections viewer (per-process traffic via xray stats API)"), which stays as the historical roadmap entry. Also add a final-version marker (write it as **1.0.0** now) and a one-line maintenance-termination notice to `docs/index.html`. / 六处夸述全部对齐 access-log 口径（官网 :54/:59/:108/:113、README :10/:251），仅路线图 :182 条目保留；官网加版本与收官提示。
- [ ] **F15:** unify all four platform statements to the EN requirement-table wording (README `:96-98`: Win11 x64 verified / Win10 17763+ declared-unverified / engine assets x64-only): fix ZH `:325`/`:327` (currently "同时支持 x86 / ARM64" is false), and make the README `:5` badge and docs `:41` badge claim no more than the table. / 四处口径统一为 EN 要求表，徽章不超出已验证范围。
- [ ] **F05 (do last in C1):** update README `:212` and `:435` to the freshly measured final suite count. The 363-vs-374 conflict is resolved (see Grounding): 363 (357 passed / 6 skipped) was the count under a layout where the 6 engine cases skip as unreachable; the corrected C4 commands measure **374 passed / 0 skipped**. Write the breakdown with wording that stays truthful at K=0, e.g. "374 tests (374 passed, 0 skipped: all engine verification cases executed)" — still finalize from the C4 fresh measurement. / 两处改为最终实测计数；363 与 374 之争已定位为 x64 布局跳引擎用例所致，修正跑法下应为 374 通过 / 0 跳过，措辞需兼容 K=0。

**Verification:** `grep -in "tuic\|wintun" README.md docs/index.html` may return **only** the two roadmap TUN entries (README `:184`/`:407`) **plus** the two real TUIC-not-supported declarations (README `:44`/`:281`) — never delete those declarations to satisfy the grep; `grep -in "real-time traffic\|live traffic\|实时流量" README.md docs/index.html` may return only README `:182`; platform wording identical across four spots; test count matches the C4 measurement. **Rollback:** docs-only revert.

### C1.5 Package metadata + LICENSE (F10, F16, F23-license-part)

**Files:** `Akiroute/Akiroute.csproj:3-26`, `LICENSE:1` and `:32-35`.

- [ ] **F10:** add minimal package metadata: `PackageId=AkiRoute` (or keep implicit if assembly identity matters — preserve `Akiroute` assembly name per remediation constraint #3), `Authors=Akiro`, `Product=AkiRoute`, `Description` (one line, EN), `RepositoryUrl=https://github.com/AkiroMusic/AkiRoute`, `NeutralLanguage=en-US`, `Copyright`. / 补最小包元数据。
- [ ] **F16+F23(title):** in `LICENSE`, rename the title to "AkiRoute Non-Commercial Educational License" and add one clause: forking via the GitHub fork feature and downloading via GitHub Releases is permitted for non-commercial learning purposes. / LICENSE 标题改 AkiRoute 并加 fork/下载豁免。

**Verification:** `dotnet build` succeeds; `Read LICENSE` shows title + exemption. **Rollback:** docs-only revert.

### C1.6 Local-run measurement + screenshots material (feeds F26/F17)

- [ ] Run the app once from a local build (`dotnet build -c Debug` + run, or the existing debug artifacts): capture (a) publish/install size, engine-asset size, geo sizes for F26 (`dotnet publish -c Release -r win-x64 --self-contained true -p:Platform=x64` to a temp output for exact numbers), (b) cold-start working set + startup time, (c) if F17 screenshots are chosen (see Open Choices): 3 page screenshots × EN/ZH (Nodes/Processes/Settings) saved under `docs/assets/`. / 本地跑一次应用，取 F26 实测数字与（可选）F17 截图素材。
- [ ] F17 default resolution per the finding: either add the 6 real screenshots to README `:82-88`/`:311-317` **or** delete the empty tables and keep the text description. Decision belongs to Akiro (Open Choices); do not leave the empty tables. / 二选一，不留空表。
- [ ] F26: update README `:129-134`/`:358-361` numbers with a "measured 2026-12-XX" annotation; numbers re-checked at C6 against the real package (payload size from `Test-Package` output).

**Verification:** README numbers match fresh measurements; screenshots (if any) render in preview. **Rollback:** docs-only revert.

---

## C2 — Low-severity items F18–F25 / 低级别项

**Priority:** P3. All are small, isolated edits; each keeps suites green. / 全部为小改动，逐一独立验证。

- [ ] **F18** — `Akiroute/Services/SettingsRestoreCoordinator.cs:67-70`: move the validated `TryCreateRecoveryCopy()` call to **after** `await _persistence.PauseAsync(...)` so the recovery copy matches the on-disk state inside the transaction window (aligns T08 ordering in `2026-11-21-project-remediation.md:220`). Verify `SettingsRestoreCoordinatorTests` (5 cases) stay green; add an ordering assertion only if cheap.
- [ ] **F19** — `Akiroute/Services/TrayIconService.cs`: guard the unguarded `PostMessageW(Volatile.Read(ref _hwnd), WM_QUIT, …)` at **:154** with `hwnd != 0`; the not-created path already relies on the `ThreadMain` method inside this same file (:165, `_disposed` recheck at :179-189 — there is no separate `ThreadMain.cs`). / hwnd 非零守卫（锚点 :154；无独立 ThreadMain.cs 文件）。
- [ ] **F20** — `Akiroute/ViewModels/ProxyStatusViewModel.cs:235-237`: copy `_settings.ProcessRules` before `XrayService.StartAsync` (mirror the `ApplyConfigurationAsync` `BuildSnapshot` copy) so the builder's worker-thread enumeration cannot race UI-thread `SetAction/RemoveRules`. / 启动前复制规则列表。
- [ ] **F21** — README: add a Download section (after install requirements): link `https://github.com/AkiroMusic/AkiRoute/releases/latest`, show zip + `.sha256` verification (`Get-FileHash` / `sha256sum -c` one-liners), and `tools/Verify-XrayDigest.ps1` usage. Note: v1.0.0 assets will exist by C8; write the section now, it describes the mechanism. / README 增加下载与校验章节。
- [ ] **F22** — add `docs/superpowers/` to `.gitignore`; verify `git status --porcelain` no longer lists it. This keeps this plan, review artifacts and the final report local-only (Open Choice: if Akiro wants the audit trail public, decide before C4 and commit selected files instead). / 把 docs/superpowers/ 加入 .gitignore（或按取舍提交）。
- [ ] **F24** — no script change: record in `docs/maintenance/release-checklist.md` (created in C2) that assets keep the script naming `Akiroute-<version>-win-x64.zip` (+ `.sha256`) while tags keep the `v` prefix; historical v-prefixed asset names are superseded by this release. / 命名决策写入发布清单。
- [ ] **F25** — `THIRD-PARTY-NOTICES.md`: add a WebView2 row (Microsoft.Web.WebView2.Core.dll / WebView2Loader.dll, Microsoft software license, transitively distributed via WindowsAppSDK 1.8). / notices 补 WebView2 条目。
- [ ] **F23(remote part)** — repo description update to AkiRoute wording + final-version note: execute in **C8** alongside the release (it is a remote write; batch it with the authorized release step). / 描述更新放到 C8 与 Release 一起授权执行。
- [ ] **F26** — lands in C1.6/C6 (measure + annotate). **F27** — closed by C5 (CI runs Pester 5.7.1; local install not required).

**Verification:** full Debug+Release suites + `Invoke-Pester -Path tools/tests -CI` green after C2; `git status` clean of `docs/superpowers/`. **Rollback:** each item is an independent single-file revert.

## C2a — Create `docs/maintenance/release-checklist.md` (F12, mandatory part)

- [ ] Write the release SOP covering: version-bump commit → clean-tree gate (`git status --porcelain` empty) → `package.ps1 -Version <v>` → `Test-Package.ps1` → smoke acceptance → tag at manifest SHA → draft release → verify assets → publish `--latest` → post-release cleanup approvals. Include the F24 naming decision and the "tag SHA == manifest commit == packaged tree" invariant, and the deletion rule for superseded local artifacts. / 发布 SOP 一页写全。
- [ ] The two optional Pester suites (`tools/tests/Package.Tests.ps1`, `tools/tests/Fetch-Assets.Tests.ps1`) are built **if time allows** in this phase; otherwise record them as intentionally shelved in the ledger + checklist (Open Choice). / 两套测试时间允许则补，否则在 ledger 与清单中记为有意搁置。

**Verification:** file exists; `ls docs/maintenance` succeeds (verified missing this session). **Rollback:** n/a (new file).

---

## C3 — README maintenance-termination statement (F13) / README 维护终止声明

**Files:** `README.md` EN block (near `:15-22` Important Notice), ZH block (near `:255-259`), roadmap sections `:177-186`/`:400-408` and their todo-tracking references at `:145`/`:194`/`:369`/`:417`.

- [ ] Add to **both** language blocks: maintenance terminated at v1.0.0 (final version); no further feature updates; security-relevant fixes handled case-by-case, best effort; downloads and forks explicitly welcome (cross-reference the LICENSE exemption from C1.5); the repository stays public and is **not archived**; issues/PRs are read but not guaranteed. / 双语声明：定稿 1.0.0、不再更新、安全酌情、欢迎 fork/下载、不归档。
- [ ] Rewrite the Roadmap sections from "待办，尚未实现" (active backlog with 4 future items) to an explicit **"No longer planned / 不再计划"** status (keep as a short historical note or remove — pick one and apply to both languages), and fix the four references that treat the roadmap as a todo tracker: `:145` (EN "tracked as roadmap work"), `:194` (EN AOT "see roadmap"), `:369` (ZH AOT "已列入路线图"), `:417` (ZH AOT "见路线图"). / Roadmap 改写为不再计划，并修正四处 roadmap 引用（EN :145/:194、ZH :369/:417）。

**Verification:** `grep -in "maintain\|EOL\|final\|archiv\|fork" README.md` shows the statement in both blocks; no "待办，尚未实现" active-backlog phrasing remains; `grep -in "roadmap\|路线图" README.md` shows only the rewritten status in both languages (an EN-only grep cannot see the ZH lines — this check catches them). **Rollback:** docs-only revert.

---

## C4 — Commit, push, merge, push main / 提交、推送、合并、推送

**Priority:** P1. Single authorization-gated phase. / 单次授权门阶段。

- [ ] **Pre-verification (must all pass before any commit):**
  ```powershell
  dotnet restore Akiroute/Akiroute.csproj --locked-mode
  dotnet restore Akiroute.Tests/Akiroute.Tests.csproj --locked-mode
  dotnet test Akiroute.Tests/Akiroute.Tests.csproj -c Debug --results-directory artifacts --logger "trx;LogFileName=debug.trx"
  dotnet test Akiroute.Tests/Akiroute.Tests.csproj -c Release --results-directory artifacts --logger "trx;LogFileName=release.trx"
  Invoke-Pester -Path tools/tests -CI
  ./tools/Test-CiResults.ps1 -TrxPath artifacts/debug.trx   # and release.trx
  ```
  Record exact Passed/Failed/Skipped/Total (expected **374 passed / 0 skipped** with these commands — see Grounding); finalize the README F05 count to **this** measurement.
  **These commands are exact — do not "improve" them.** Two failure modes, both reproduced this session: (a) a subdirectory `LogFileName` (e.g. `artifacts/debug.trx` without `--results-directory`) writes the TRX to `Akiroute.Tests/TestResults/artifacts/…` while `Test-CiResults.ps1` reads repo-root `artifacts/…` → "TRX file not found"; (b) `-p:Platform=x64` makes the engine asset unreachable (`XrayConfigValidationTests.cs:57` resolves inside `Akiroute.Tests/` under the x64 layout), engine cases skip, and the Test-CiResults gate (0 skipped, ≥12 executed) goes red. ci.yml:47 passes no platform flag either — **no `-p:Platform=x64` on `dotnet test`, `LogFileName` stays a pure filename**. / 两条 dotnet test 禁带 `-p:Platform=x64`、LogFileName 用纯文件名并加 `--results-directory artifacts`（对齐 ci.yml:47），两处坑均已实测复现。
- [ ] `git fetch origin` first (F03's origin/main comparison used the local remote-tracking ref; verify `main..origin/main` is still empty before merging). / 先 fetch 再确认远端 main 未移动。
- [ ] Commit-staging audit: `git status --porcelain` must list **no** `docs/superpowers/`, `release/`, or `artifacts/` entries (F22 fixed in C2; `.gitignore:38-39` covers the outputs); review the 84 + delta files once as a set. / 提交前审计暂存清单。
- [ ] Commit all changes as **one commit** (recommended; splitting into code/docs commits is allowed if preferred, but all land before the merge):
  ```
  fix: close audit findings F01–F25 for 1.0.0 — snapshot race, transport rejection, restore guard, truthful docs, packaging metadata / 修复收官审计问题：快照竞态、传输拒绝、恢复守卫、文档纠偏与打包元数据
  ```
  Body: one bullet per finding ID (EN first, ZH summary), noting F09/F11/F23(remote)/F26/F27 deferred to C6/C8/C5. / 单 commit，正文按发现 ID 逐条 EN-first 双语列明。
- [ ] Push the branch: `git push -u origin review/2026-11-20-project-audit`.
- [ ] Merge: `git checkout main && git pull --ff-only && git merge --ff-only review/2026-11-20-project-audit && git push origin main`. Since main is a strict ancestor after the commit(s), `--ff-only` must succeed. / ff-only 合并并推送。
- [ ] **Failure path (ask-mandated):** if `--ff-only` fails (origin/main moved), **stop** — do not force or rebase. Produce `git log --oneline main..origin/main` + the diverging diff summary, explain the difference, and escalate to Akiro before any further action. / ff-only 失败即停，说明差异并升级，不 force。

**Verification:** `git rev-parse HEAD` on main == branch SHA; `git status` clean; `gh run list --branch main --limit 1` shows the auto-triggered run (ci.yml pushes-to-main trigger verified this session). **Rollback:** nothing pushed can be un-published without approval; if a mistake is found post-push, fix forward with a new commit (never force).

---

## C5 — Cloud CI must be green / 云端 CI 必须绿

- [ ] `gh run watch <run-id> --exit-status` (or `gh run view <id> --log-failed` on red). Confirm in the run summary: locked restore OK; Debug + Release xUnit suites; Pester 5.7.1 pipeline tests 12/12; TRX artifacts uploaded; `Test-CiResults.ps1` reports engine variants **passed≥12, skipped=0** (gate logic `tools/Test-CiResults.ps1:42-49`; output format per ledger `progress.md:15`). / 盯完整个 run，核对引擎门（≥12 执行、0 跳过）。
- [ ] Confirm the run's head SHA == merged main HEAD. / 确认 run 对应合并后的 SHA。
- [ ] **Failure handling:** red on code → fix forward on the review branch, re-run the C4 merge flow, CI re-runs automatically (`concurrency` group may cancel superseded runs — that is fine, but the final SHA must have its own green run). Red on infra → retry once, then investigate; never disable a gate or weaken the engine check to get green. / 红了按流程修复重走，不解门。

**Verification:** exit 0 from `gh run watch` + engine-gate numbers visible in the log. **Rollback:** n/a (observation phase). This closes **F27**.

---

## C6 — Version 1.0.0 + clean-tree package / 定稿版本并干净树打包

**Priority:** P1 release blocker (F09, F04).

- [ ] Update `Akiroute/Akiroute.csproj:25` → `<Version>1.0.0</Version>`; sweep **tracked** files for stale references with `git grep -n "0\.1\.3" -- "*.csproj" "*.md" "*.html"` — a plain `grep -rn` is wrong here: it ignores `.gitignore` and self-hits ~15+ local artifacts under `docs/superpowers/` (plans/reviews mention 0.1.3 by design); the git-tracked scan currently returns only `Akiroute/Akiroute.csproj:25` (verified). README/docs got their version text from C1.4/C3, already written as 1.0.0. Fix any stragglers in the same commit. / 用 git grep 扫跟踪文件（纯 grep 会被未跟踪的 docs/superpowers 假阳性淹没），定稿 1.0.0。
- [ ] Commit on the review branch: `chore: finalize version 1.0.0 for closing release / 定稿收官版本 1.0.0`; repeat the C4 merge flow (branch → push → `--ff-only` merge → push). This commit SHA is the release SHA. / 走同一合并流程，该 SHA 即发布 SHA。
- [ ] Wait for CI green on this SHA (same as C5) — the tag must point at an engine-gate-green commit. / 该 SHA 的 CI 必须绿再打 tag。
- [ ] Clean-tree gate: `git status --porcelain` empty. Package:
  ```powershell
  ./tools/package.ps1 -Version 1.0.0
  ./tools/Test-Package.ps1 -PackagePath release/Akiroute-1.0.0-win-x64.zip
  ```
  Expect: exit 0, `manifest.json` records `version=1.0.0`, `commit=<release SHA>`, `treeDirty=false`, payload hashes; script's `FileVersion.StartsWith("1.0.0")` check passes (`package.ps1:62-65` verified). / 干净树打包并过结构门。
- [ ] Cross-check F26 numbers against the real package (payload size/count from manifest); update README if drifted — include any README fix **in the release-SHA commit** (amend before push, or a follow-up commit that becomes the new release SHA and repack). Never package from a dirty tree. / 指标以包为准，必要时并入发布 commit 重打包。

**Verification:** `Test-Package` exit 0 with `Package OK … (commit <release SHA>)`; `Get-FileHash` matches the emitted `.sha256`. **Rollback:** packaging failure → fix forward; version mismatch → correct csproj, new commit, repack. The dirty-tree 0.1.3 zip in `release/` is **left in place** until C8 cleanup (F04).

---

## C7 — Real-machine smoke acceptance (computer-use) / 打包成品实机冒烟

Use the `computer-use` skill; follow the ledger's GUI-acceptance protocol (`progress.md:28-38`), which was validated on 2026-11-28 and includes the safety lessons below.

- [ ] Back up the settings file and record its SHA before starting; hash-restore after (ledger protocol). / 验收前后设置备份与哈希还原。
- [ ] Extract `release/Akiroute-1.0.0-win-x64.zip` to a **fresh empty directory**; verify `manifest.json` (version 1.0.0, commit == release SHA, treeDirty=false). / 新目录解包并核对 manifest。
- [ ] Launch the exe; verify UI renders (zh default per Akiro's machine). / 启动。
- [ ] Import the 5-link set used in prior acceptance (ss / vmess / trojan / vless / hysteria2 official forms); verify persisted field mapping (DPAPI-decrypted spot check as in round 1). / 导入 5 条节点并抽查字段。
- [ ] **F02 negative in real UI:** import a vmess link with `net=h2` → expect clear rejection message, no node created. / h2 导入被拒实测。
- [ ] E2E: start the local ss test server **after** app startup completes (the startup orphan sweep kills path-matched engines — ledger incident `progress.md:37`; keep the test server on a distinct path); select the ss node; Start; `curl` through `127.0.0.1:3333` (socks) / `:3334` (http) → expected marker (prior rounds used `AKIROUTE-E2E-OK`); Stop → listener closed, engine process gone, temp config deleted. / 本地 E2E 连接与停止。
- [ ] Close button = hide-to-tray (by design); real exit via tray menu Exit → process gone, no orphan engine, no temp config, no listener, **no residue**. / 托盘退出与无残留。
- [ ] Settings SHA matches the pre-test backup. / 设置还原一致。
- [ ] Optional (F17 open choice): capture final EN/ZH screenshots from **this** packaged instance — if chosen, the follow-up README commit must re-enter the full loop before any tag: C4 flow (commit on branch → push → `--ff-only` merge → push main) → CI green on the new SHA → C6 repackage (that new SHA becomes the release SHA) → C6 CI green → only then tag. Never tag a SHA that CI never ran, or one the manifest does not record. / 截图回填后必须重走 C4 合并流、新 SHA CI 绿、重打包，再 tag——禁止 tag 一个 CI 从未跑过或 manifest 未记录的 SHA。
- [ ] Record incidents transparently (ledger practice). / 事故如实记录。

**Verification:** every checklist item above observed and recorded with screenshots/log lines. **Rollback:** any smoke failure → fix forward on the branch → re-run C4 merge flow → repackage (C6) → re-smoke; **never** tag a SHA that failed smoke.

---

## C8 — Tag v1.0.0 + GitHub Release + description / 打标签、发布、更新描述

**Priority:** P1, fully authorization-gated (tag push, release publish, description write, artifact deletion).

- [ ] Confirm CI green on the release SHA (C6 requirement).
- [ ] `git tag -a v1.0.0 <release-SHA> -m "AkiRoute 1.0.0 — final release"`; `git push origin v1.0.0`. Verify `git rev-parse v1.0.0^{commit}` == manifest commit. / 同 SHA 打 tag 并推送。
- [ ] Build bilingual release notes (`--notes-file`) from the ledger material (`.superpowers/sdd/2026-11-21-project-remediation/progress.md`) + this plan's findings closure; include: what changed since v0.1.3 (protocol correctness, concurrency/restore hardening, self-contained package with manifest provenance), package contents (manifest.json, THIRD-PARTY-NOTICES.md incl. WebView2, LICENSE), verification instructions (.sha256 + Verify-XrayDigest), truthful platform claims (F15 wording), h2/http no longer importable (F02 behavior change), and the EOL statement (C3 text). / 双语发布说明。
- [ ] Create as **draft first**, verify, then publish (avoids ever needing a release deletion):
  ```powershell
  gh release create v1.0.0 release/Akiroute-1.0.0-win-x64.zip release/Akiroute-1.0.0-win-x64.zip.sha256 --draft --title "v1.0.0" --notes-file <notes>
  gh release view v1.0.0 --json assets   # compare digests with Get-FileHash output
  gh release edit v1.0.0 --draft=false --latest
  ```
  Assets: zip + `.sha256` (script naming, no `v` prefix — F24 decision documented). Old releases v0.1.0–v0.1.3 stay untouched; v1.0.0 becomes Latest (F11). / 先草稿验证再发布置 Latest。
- [ ] F23(remote): update the repo description to AkiRoute wording + final-version note: `gh api -X PATCH repos/AkiroMusic/AkiRoute -f description="AkiRoute - Windows local proxy routing tool (final release 1.0.0, maintenance ended). 仅供学习交流。"`. Do **not** archive the repo. / 描述改 AkiRoute，不归档。
- [ ] Post-release cleanup (separately approved): after inspection, delete the superseded dirty-tree `release/Akiroute-0.1.3-win-x64.zip` (+ its `.sha256`) per the T12 rule; `release/` then holds the 1.0.0 package for Akiro's testing. / 检查并获批后删除脏树 0.1.3 产物。

**Verification:** `gh release view v1.0.0` shows `isLatest: true`, 2 assets, published; asset digest == local `Get-FileHash`; tag commit == manifest commit; description shows via `gh api repos/AkiroMusic/AkiRoute --jq .description`. **Rollback:** a draft can be discarded without violating the no-release-deletion rule; once published, treat as immutable — errors are fixed by a new patch release, not by editing history.

---

## C9 — Final closing report / 最终收官报告

- [ ] Write `docs/superpowers/reviews/2026-12-19-final-closing-report.md` (local artifact under the gitignored directory): per-finding closure table F01–F27 (finding → fix commit/file → evidence: test names, counts, engine matrix results), exact final test numbers (Debug/Release/Pester with skipped breakdown), CI run URLs for every green run including the release SHA, package SHA256 + manifest excerpt, release URL + asset digests, smoke-acceptance checklist results, and any deferred items (F12 optional suites if shelved) plus known residual risks (e.g. Win10 unverified, clean-no-.NET machine launch not tested unless added). / 收官报告：逐项闭环证据、精确计数、CI 链接、包哈希、发布链接、冒烟结果、遗留风险。
- [ ] Return the report path + key facts to the orchestrating script. / 返回报告路径与关键事实。

**Verification:** report exists; every F-ID appears with closure evidence; every number in it was produced by a command run during execution. **Rollback:** n/a.

---

## Final verification commands / 最终验证命令（收官口径）

```powershell
dotnet restore Akiroute/Akiroute.csproj --locked-mode
dotnet restore Akiroute.Tests/Akiroute.Tests.csproj --locked-mode
dotnet test Akiroute.Tests/Akiroute.Tests.csproj -c Debug --results-directory artifacts --logger "trx;LogFileName=debug.trx"
dotnet test Akiroute.Tests/Akiroute.Tests.csproj -c Release --results-directory artifacts --logger "trx;LogFileName=release.trx"
Invoke-Pester -Path tools/tests -CI
./tools/Test-CiResults.ps1 -TrxPath artifacts/release.trx
# C6 (clean tree only):
./tools/package.ps1 -Version 1.0.0
./tools/Test-Package.ps1 -PackagePath release/Akiroute-1.0.0-win-x64.zip
# C8:
git tag -a v1.0.0 <release-SHA> && git push origin v1.0.0
gh release create v1.0.0 <zip> <zip>.sha256 --draft --title "v1.0.0" --notes-file <file>
gh release edit v1.0.0 --draft=false --latest
```

Record actual counts, run URLs, hashes, and tag/manifest SHA identity. No skipped test counts as Passed; the engine gate (≥12 executed variants, 0 skipped) is mandatory. 记录真实数字与链接，Skip 不算 Passed，引擎门强制。

## Rollback and stopping conditions / 回滚与暂停条件

- Any gate failure (suites, CI, Test-Package, smoke) → stop, analyze the concrete failure, propose 2–3 remediation options, wait for Akiro's choice before proceeding (L0 error protocol). / 任何门失败即停并给出处置选项。
- `--ff-only` merge failure → report divergence and escalate; never force. / ff-only 失败升级，不 force。
- No auto protective commits; no force push; no release deletion; no direct `main` edits outside the approved merge flow. / 不自动提交、不 force、不删 Release、main 只走批准合并流。
- Superseded artifact deletion (dirty 0.1.3 zip) only after inspection + explicit approval. / 删旧产物先检查后批准。
- If the dirty-tree 0.1.3 zip is needed for forensic comparison at any point, keep it until that comparison is done. / 需要取证时保留。

## Approval boundary / 审批边界

This plan implements the closing directive; L0 still requires Akiro's explicit 「批准执行」 before the first command. Within execution, the remote-facing gates are enumerated per phase (C4 push/merge, C8 tag/release/description/cleanup) and each is confirmable individually. / 本计划执行落地的收官指令；启动前仍需明确「批准执行」；远程门逐项可单独确认。
